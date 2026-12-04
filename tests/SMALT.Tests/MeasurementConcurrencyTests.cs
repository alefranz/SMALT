using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SMALT;
using Xunit;

namespace SMALT.Tests
{
    /// <summary>
    /// M2-03: the §5 lifecycle contract for MEASUREMENTS under genuine concurrency — late
    /// completions, in-flight callbacks, previously returned snapshots, and isolation versus
    /// deliberate interference — mirroring <c>CollectorConcurrencyTests</c> (M1-03, activities).
    /// Every case is coordinated with explicit synchronisation signals (gated callbacks,
    /// <see cref="ManualResetEventSlim"/>, <see cref="TaskCompletionSource"/>) — no
    /// <c>Thread.Sleep</c> or timing races — so a failure is reproducible with xUnit parallel
    /// execution enabled. Each test uses a distinct meter name (a shared name appears only in
    /// the deliberate interference test) and disposes its capture at the end.
    /// <para>
    /// The measurement record path differs from the activity stop path in a way the assertions
    /// must respect. An activity stop dispatch reads the source's listener-array reference ONCE
    /// before any callback (a pinned snapshot), so a removal during a paused dispatch cannot
    /// change that dispatch's membership. The measurement record path instead walks the
    /// instrument's subscription list LIVE and lock-free: it reads the visited node's own
    /// <c>Next</c> AFTER that node's callback (Instrument.common.cs, <c>RecordMeasurement</c>),
    /// and <c>NotifyMeasurement</c> has no disposed guard. The skip rule is about the link the
    /// walker OBSERVES, not real-time ordering: a subscription is skipped when the traversal
    /// follows a link that bypasses it (the dispatch never reaches the collector's callback —
    /// the §5 delivery condition fails). The negative test pins that observed-link case with
    /// explicit signals — disposal completes before the paused walker is released, so it reads
    /// the rewired link — while a walker already holding a node still delivers through it after
    /// a removal. The observable pull walks the listener's enabled list the same live way, and
    /// <c>Dispose</c>'s <c>Clear</c> leaves the nodes' own <c>Next</c> links intact, so an
    /// in-flight pull may still append after disposal, subject to the delivery condition. The
    /// tests therefore
    /// assert only the delivery-conditional, observed-snapshot ordering the contract promises
    /// (api-decision.md §5/§6) — never unconditional delivery across a disposal race, and never
    /// real-time ordering. The pinned-runtime mechanics are cited from the source tag v10.0.11.
    /// </para>
    /// </summary>
    public class MeasurementConcurrencyTests
    {
        // ---- Isolation: distinct meter names, parallel collectors ----------------------------

        [Fact]
        public async Task ParallelCollectors_DistinctMeterNames_DoNotInterfere()
        {
            const string nameA = "SMALT.Tests.MeasurementConcurrency.Isolation.A";
            const string nameB = "SMALT.Tests.MeasurementConcurrency.Isolation.B";
            const int emissionsPerWorker = 20;

            using var telemetryA = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(nameA));
            using var telemetryB = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(nameB));
            using var meterA = new Meter(nameA);
            using var meterB = new Meter(nameB);
            var counterA = meterA.CreateCounter<long>("orders.a", "orders", "Orders A.");
            var counterB = meterB.CreateCounter<long>("orders.b", "orders", "Orders B.");

            // Both workers start emitting on the same explicit signal, so the captures genuinely
            // overlap in time. Enabling is per instrument and the collector's match is the frozen
            // meter name, so neither collector receives the other's meter's measurements.
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var workerA = Task.Run(async () =>
            {
                await start.Task;
                for (var i = 0; i < emissionsPerWorker; i++)
                {
                    counterA.Add(i + 1, new KeyValuePair<string, object?>("index", i));
                }
            });
            var workerB = Task.Run(async () =>
            {
                await start.Task;
                for (var i = 0; i < emissionsPerWorker; i++)
                {
                    counterB.Add(i + 1, new KeyValuePair<string, object?>("index", i));
                }
            });

            start.TrySetResult();
            await Task.WhenAll(workerA, workerB).WaitAsync(TimeSpan.FromSeconds(5));

            var recordsA = telemetryA.Measurements;
            var recordsB = telemetryB.Measurements;
            Assert.Equal(emissionsPerWorker, recordsA.Count);
            Assert.Equal(emissionsPerWorker, recordsB.Count);
            Assert.All(recordsA, r => Assert.Equal(nameA, r.MeterName));
            Assert.All(recordsB, r => Assert.Equal(nameB, r.MeterName));
            Assert.All(recordsA, r => Assert.Equal("orders.a", r.InstrumentName));
            Assert.All(recordsB, r => Assert.Equal("orders.b", r.InstrumentName));
            Assert.Equal(emissionsPerWorker, recordsA.Select(r => r.Tags["index"]).Distinct().Count());
            Assert.Equal(emissionsPerWorker, recordsB.Select(r => r.Tags["index"]).Distinct().Count());
        }

        // ---- Interference: a SHARED meter name is deliberate ----------------------------------

        [Fact]
        public async Task SharedMeterName_TwoCollectors_BothCaptureEveryEmission()
        {
            const string name = "SMALT.Tests.MeasurementConcurrency.Interference.Shared";
            const int workerCount = 2;
            const int emissionsPerWorker = 20;
            const int total = workerCount * emissionsPerWorker;

            // Two collectors selecting the SAME meter name: the listeners are independent, each
            // enables the instrument, and the record-path traversal reaches both subscriptions,
            // so both capture every emission. This is the deliberate interference case —
            // isolation requires distinct names. Delivery holds here because no earlier listener
            // throws: each append requires the dispatch to reach that collector's callback AND
            // the callback to complete (the §5 delivery condition), and neither callback throws.
            using var first = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var second = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);
            var counter = meter.CreateCounter<long>("shared.counter");

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var workers = Enumerable.Range(0, workerCount).Select(w => Task.Run(async () =>
            {
                await start.Task;
                for (var i = 0; i < emissionsPerWorker; i++)
                {
                    counter.Add(w * emissionsPerWorker + i + 1,
                        new KeyValuePair<string, object?>("worker", w),
                        new KeyValuePair<string, object?>("index", i));
                }
            })).ToArray();

            start.TrySetResult();
            await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(5));

            var recordsFirst = first.Measurements;
            var recordsSecond = second.Measurements;
            Assert.Equal(total, recordsFirst.Count);
            Assert.Equal(total, recordsSecond.Count);
            Assert.Equal(total, recordsFirst.Select(r => r.Value).Distinct().Count());
            // Both collectors saw exactly the same emissions (the same value multiset).
            Assert.Equal(
                recordsFirst.Select(r => r.Value).OrderBy(v => v),
                recordsSecond.Select(r => r.Value).OrderBy(v => v));
            Assert.All(recordsFirst, r => Assert.Equal(name, r.MeterName));
            Assert.All(recordsSecond, r => Assert.Equal(name, r.MeterName));
        }

        // ---- §5 late completion: an emission after a read -------------------------------------

        [Fact]
        public async Task LateEmission_AfterRead_AppendsToNextRead_EarlierSnapshotUnchanged()
        {
            const string name = "SMALT.Tests.MeasurementConcurrency.LateEmission.AfterRead";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);
            var counter = meter.CreateCounter<long>("late.counter", "orders", "Late orders.");

            // The read is entirely before the late emission: program order pins the ordering,
            // the Add runs on another thread, and the task await is the explicit completion
            // signal (the record path dispatches synchronously before Add returns).
            var before = telemetry.Measurements;
            Assert.Empty(before);

            await Task.Run(() => counter.Add(5, new KeyValuePair<string, object?>("order.id", 42)))
                .WaitAsync(TimeSpan.FromSeconds(5));

            // The late record is visible from the next read, complete.
            var after = telemetry.Measurements;
            var record = Assert.Single(after);
            Assert.Equal(name, record.MeterName);
            Assert.Equal("late.counter", record.InstrumentName);
            Assert.Equal("orders", record.Unit);
            Assert.Equal("Late orders.", record.Description);
            Assert.IsType<long>(record.Value);
            Assert.Equal(5L, record.Value);
            Assert.Equal(42, record.Tags["order.id"]);

            // The earlier array is a stable snapshot: the late append did not mutate it (the
            // shared empty array of a nothing-captured read included).
            Assert.Empty(before);
            Assert.NotSame(before, after);
        }

        // ---- §5 in-flight callback at the moment of a read (pinned window) --------------------

        [Fact]
        public async Task InFlightCallback_AtRead_ReadCompletesWithoutRecord_NextReadSeesItComplete()
        {
            const string name = "SMALT.Tests.MeasurementConcurrency.InFlight.AtRead";

            var insideCallback = new ManualResetEventSlim(false);
            var releaseCallback = new ManualResetEventSlim(false);
            var gateTimedOut = 0;

            // A raw listener started BEFORE the collector, so its subscription node precedes the
            // collector's in the instrument's subscription list (enable order = start order).
            // Gating its measurement callback pauses the record-path traversal AFTER the walker
            // read the head link but BEFORE the collector's callback appends — the pinned window.
            // The read taken now is ordered before the append on the gate (a gate-ordering fact):
            // it completes without the record and never blocks on the traversal. Other meter
            // names pass straight through, so parallel tests are never gated.
            var rawListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == name)
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                }
            };
            rawListener.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
            {
                if (instrument.Meter.Name != name)
                {
                    return;
                }

                // A wait expiry is recorded and asserted by the test body so it fails the probe
                // explicitly rather than silently releasing the traversal.
                insideCallback.Set();
                if (!releaseCallback.Wait(TimeSpan.FromSeconds(5)))
                {
                    Interlocked.Exchange(ref gateTimedOut, 1);
                }
            });

            TestTelemetryCollector? telemetry = null;
            Meter? meter = null;
            var meterHandedToWorker = false;
            var emitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = Task.CompletedTask;
            try
            {
                rawListener.Start(); // started BEFORE the collector — start order is subscription order
                telemetry = TestTelemetryCollector.Create(options =>
                    options.ListenToMeter(name));
                meter = new Meter(name);
                var counter = meter.CreateCounter<long>("inflight.counter", "items", "In-flight items.");

                worker = Task.Run(async () =>
                {
                    try
                    {
                        counter.Add(7, new KeyValuePair<string, object?>("order.id", 7));
                        emitted.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        emitted.TrySetException(ex);
                    }

                    // Worker-owned cleanup (the lifetime-test pattern): the gates and the meter
                    // stay alive for a worker completing after a best-effort drain expired, so no
                    // late path touches a disposed gate.
                    await cleanupSignal.Task;
                    meter.Dispose();
                    insideCallback.Dispose();
                    releaseCallback.Dispose();
                });
                meterHandedToWorker = true;

                // Wait until the traversal is paused inside the raw callback.
                Assert.True(insideCallback.Wait(TimeSpan.FromSeconds(5)),
                    "The record-path traversal did not reach the gated raw callback.");

                // A read with the callback in flight completes (the gate is free) and is entirely
                // before the in-flight record — no partial record, no blocking on the traversal.
                var during = telemetry.Measurements;
                Assert.Empty(during);

                releaseCallback.Set();
                await emitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(Volatile.Read(ref gateTimedOut) == 0,
                    "The gated callback wait expired; the read-while-paused ordering was not proven.");

                // The next read sees the record whole: the append is atomic under the gate, so the
                // record appears complete, never partially populated.
                var after = telemetry.Measurements;
                var record = Assert.Single(after);
                Assert.Equal(name, record.MeterName);
                Assert.Equal("inflight.counter", record.InstrumentName);
                Assert.Equal("items", record.Unit);
                Assert.Equal("In-flight items.", record.Description);
                Assert.IsType<long>(record.Value);
                Assert.Equal(7L, record.Value);
                Assert.Equal(7, record.Tags["order.id"]);

                // The earlier read's array is unchanged by the later append.
                Assert.Empty(during);
                Assert.NotSame(during, after);
            }
            finally
            {
                // Release the gate and detach the listeners on every path, then hand cleanup to
                // the worker and drain it best-effort. If the worker never started, this path owns
                // the meter disposal.
                releaseCallback.Set();
                telemetry?.Dispose();
                rawListener.Dispose();
                if (!meterHandedToWorker)
                {
                    meter?.Dispose();
                    insideCallback.Dispose();
                    releaseCallback.Dispose();
                }
                cleanupSignal.TrySetResult();
                try
                {
                    await worker.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception)
                {
                    // Best-effort drain: a worker failure or timeout is already surfaced by the
                    // awaits/asserts in the test body; the worker's own cleanup path still disposes
                    // the meter and the gates when it completes.
                }
            }
        }

        // ---- §5 previously returned snapshots: stable across appends and disposal -------------

        [Fact]
        public async Task PreviouslyReturnedSnapshots_StableAcrossLaterAppendsAndDisposal()
        {
            const string name = "SMALT.Tests.MeasurementConcurrency.Snapshot.Stability";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(name));
            using var meter = new Meter(name);
            var counter = meter.CreateCounter<long>("stability.counter");

            counter.Add(1, new KeyValuePair<string, object?>("phase", 1));

            var snapshot1 = telemetry.Measurements;
            var firstRecord = Assert.Single(snapshot1);

            // A later append on another thread; the task await is the completion signal.
            await Task.Run(() => counter.Add(2, new KeyValuePair<string, object?>("phase", 2)))
                .WaitAsync(TimeSpan.FromSeconds(5));

            var snapshot2 = telemetry.Measurements;
            Assert.Equal(2, snapshot2.Count);
            // The earlier array was not mutated by the later append: same count, same record
            // reference, same copied entries.
            Assert.Single(snapshot1);
            Assert.Same(firstRecord, snapshot1[0]);
            Assert.Same(firstRecord, snapshot2[0]);
            Assert.Equal(1, firstRecord.Tags["phase"]);
            Assert.Equal(1L, snapshot1[0].Value);

            telemetry.Dispose();

            // Disposal mutates neither earlier array, and the records remain readable.
            Assert.Single(snapshot1);
            Assert.Equal(2, snapshot2.Count);
            Assert.Same(firstRecord, snapshot1[0]);
            Assert.Equal(1L, snapshot1[0].Value);
            Assert.Equal(2L, snapshot2[1].Value);

            var snapshot3 = telemetry.Measurements;
            Assert.Equal(2, snapshot3.Count);
            Assert.Same(firstRecord, snapshot3[0]);
            Assert.Same(snapshot2[1], snapshot3[1]);
        }

        // ---- §5 read atomicity under genuine concurrent appends (consistent prefixes) ---------

        [Fact]
        public async Task ConcurrentReads_AreConsistentPrefixes_OfTheFinalAppendOrder()
        {
            const string name = "SMALT.Tests.MeasurementConcurrency.Reads.Prefix";
            const long heldValue = 9_000L;
            const int seedCount = 3;
            const int workerCount = 4;
            const int emissionsPerWorker = 25;
            // The seeds, the concurrent workers' emissions, and the one held emission.
            const int total = seedCount + workerCount * emissionsPerWorker + 1;

            var heldEmissionEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseHeldEmission = new ManualResetEventSlim(false);
            var gateTimedOut = 0;

            // The raw listener is started first, so its subscription node precedes the
            // collector's. It gates exactly the dedicated held emission — matched by its sentinel
            // value, not by a scheduling-dependent counter — and passes every other measurement
            // straight through to the collector's append. While the held emission is paused inside
            // this callback its append has NOT happened (the collector's callback is later in the
            // same traversal), which is the pinned window for the guaranteed non-empty-prefix read.
            var rawListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == name)
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                }
            };
            rawListener.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
            {
                if (instrument.Meter.Name != name || value != heldValue)
                {
                    return;
                }

                // A wait expiry is recorded and asserted by the test body so it fails the probe
                // explicitly rather than silently releasing the traversal.
                heldEmissionEntered.TrySetResult();
                if (!releaseHeldEmission.Wait(TimeSpan.FromSeconds(5)))
                {
                    Interlocked.Exchange(ref gateTimedOut, 1);
                }
            });

            TestTelemetryCollector? telemetry = null;
            Meter? meter = null;
            var workersStarted = false;
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Emissions-complete signal, distinct from the workers' task completion: the workers
            // also await the cleanup handshake (set only by the test's finally), so the body must
            // await this signal, not Task.WhenAll(workers).
            var allEmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var workers = Array.Empty<Task>();
            var finishedEmitters = 0;
            // The concurrent workers plus the dedicated held-emission task all signal completion.
            var emitterCount = workerCount + 1;
            var pendingCleanup = emitterCount;
            try
            {
                rawListener.Start();
                telemetry = TestTelemetryCollector.Create(options =>
                    options.ListenToMeter(name));
                meter = new Meter(name);
                var counter = meter.CreateCounter<long>("prefix.counter");

                // Seed phase — same-thread program order is the explicit synchronisation: each Add
                // dispatches synchronously and the collector's append completes before Add returns
                // (§5/§6), so after this loop seedCount appends have definitely completed. No worker
                // has been released yet, so the read below confirms exactly the seeds before any
                // concurrent emission can interleave.
                for (var i = 0; i < seedCount; i++)
                {
                    counter.Add(1000 + i,
                        new KeyValuePair<string, object?>("worker", -2),
                        new KeyValuePair<string, object?>("index", i));
                }
                Assert.Equal(seedCount, telemetry.Measurements.Count);

                workers = Enumerable.Range(0, workerCount).Select(w => Task.Run(async () =>
                {
                    try
                    {
                        await start.Task;
                        for (var i = 0; i < emissionsPerWorker; i++)
                        {
                            counter.Add(w * emissionsPerWorker + i + 1,
                                new KeyValuePair<string, object?>("worker", w),
                                new KeyValuePair<string, object?>("index", i));
                        }
                        if (Interlocked.Increment(ref finishedEmitters) == emitterCount)
                        {
                            allEmitted.TrySetResult();
                        }
                    }
                    catch (Exception ex)
                    {
                        // Surface a worker failure through the signal the body awaits.
                        allEmitted.TrySetException(ex);
                        throw;
                    }
                    finally
                    {
                        // Worker-owned cleanup: the last emitter disposes the gate and the meter
                        // after the test's finally released everything, so no late path touches a
                        // disposed gate and no worker is stranded.
                        await cleanupSignal.Task;
                        if (Interlocked.Decrement(ref pendingCleanup) == 0)
                        {
                            meter.Dispose();
                            releaseHeldEmission.Dispose();
                        }
                    }
                })).ToArray();

                // The dedicated held-emission task: its measurement is gated by the raw listener,
                // so its append stays pending until the test releases the gate. It counts toward
                // the emissions-complete signal like any other emitter.
                var heldWorker = Task.Run(async () =>
                {
                    try
                    {
                        await start.Task;
                        counter.Add(heldValue,
                            new KeyValuePair<string, object?>("worker", -1),
                            new KeyValuePair<string, object?>("index", -1));
                        if (Interlocked.Increment(ref finishedEmitters) == emitterCount)
                        {
                            allEmitted.TrySetResult();
                        }
                    }
                    catch (Exception ex)
                    {
                        allEmitted.TrySetException(ex);
                        throw;
                    }
                    finally
                    {
                        await cleanupSignal.Task;
                        if (Interlocked.Decrement(ref pendingCleanup) == 0)
                        {
                            meter.Dispose();
                            releaseHeldEmission.Dispose();
                        }
                    }
                });
                workers = workers.Append(heldWorker).ToArray();
                workersStarted = true;

                start.TrySetResult();

                // Wait until the held emission is paused inside the raw callback. At this moment
                // the seedCount seed appends have completed (program order above) and the held
                // emission's append is still pending (blocked before the collector's callback) —
                // the guaranteed window, independent of thread-scheduling luck.
                await heldEmissionEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // The GUARANTEED read: non-empty (the seeds are appended) and excluding the held
                // record (its append is ordered after this read on the gate).
                var pinnedRead = telemetry.Measurements;
                Assert.True(pinnedRead.Count >= seedCount,
                    "The guaranteed window must contain the completed seed appends.");
                Assert.DoesNotContain(pinnedRead, r => Equals(r.Value, heldValue));

                releaseHeldEmission.Set();

                // ADDITIONAL STRESS COVERAGE — not a guaranteed contention window: keep reading
                // while the workers run. Termination is the explicit emissions-complete signal, not
                // a sleep; the cap only bounds a pathological spin. Depending on scheduling this
                // loop may take zero reads, and every read it takes is non-empty — the seed appends
                // completed before this loop and nothing removes records, so it cannot see an empty
                // snapshot; the prefix assertion still holds for each. The guaranteed non-empty
                // proper prefix is pinnedRead above, not this loop.
                var pollReads = new List<IReadOnlyList<MeasurementRecord>>();
                while (!allEmitted.Task.IsCompleted && pollReads.Count < 10_000)
                {
                    pollReads.Add(telemetry.Measurements);
                }
                await allEmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(Volatile.Read(ref gateTimedOut) == 0,
                    "The gated callback wait expired; the guaranteed non-empty-prefix window was not proven.");

                var final = telemetry.Measurements;
                Assert.Equal(total, final.Count);
                Assert.Equal(total, final.Select(r => r.Value).Distinct().Count());
                Assert.All(final, r =>
                {
                    Assert.Equal(name, r.MeterName);
                    Assert.Equal("prefix.counter", r.InstrumentName);
                    Assert.True(r.Tags.ContainsKey("worker"));
                    Assert.True(r.Tags.ContainsKey("index"));
                });

                // The guaranteed read is a NON-EMPTY PROPER prefix of the final append order: it
                // holds the completed seeds (and possibly some worker records) but not the held
                // record, which appends only after release — so it is strictly shorter than the
                // final order. This is the load-bearing assertion; removing the guaranteed window
                // would let it pass vacuously.
                Assert.True(pinnedRead.Count > 0,
                    "The guaranteed read must be a non-empty intermediate prefix.");
                Assert.True(pinnedRead.Count < final.Count,
                    "The guaranteed read must be a proper prefix of the final append order.");

                // Every read — the guaranteed pinned read and the stress reads — is a consistent
                // prefix of the final append order: the gate serialises reads and appends, and with
                // no Clear appends only add at the tail, so a read is entirely before or entirely
                // after each record and never observes a partial one. The assertion holds for every
                // interleaving.
                foreach (var read in new[] { pinnedRead }.Concat(pollReads))
                {
                    Assert.True(read.Count <= final.Count);
                    for (var i = 0; i < read.Count; i++)
                    {
                        Assert.Same(final[i], read[i]);
                    }
                }
            }
            finally
            {
                start.TrySetResult();
                releaseHeldEmission.Set();
                telemetry?.Dispose();
                rawListener.Dispose();
                if (!workersStarted)
                {
                    meter?.Dispose();
                    releaseHeldEmission.Dispose();
                }
                cleanupSignal.TrySetResult();
                try
                {
                    await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception)
                {
                    // Best-effort drain: a worker failure or timeout is already surfaced by the
                    // awaits/asserts in the test body; the workers' own cleanup path still disposes
                    // the meter and the gate when they complete.
                }
            }
        }

        // ---- §5 late completion after disposal: the in-flight pull still appends --------------
        // The measurement-side pin for a late append after Dispose. The basic record path cannot
        // pin this window deterministically (its live traversal skips a subscription when the
        // traversal follows a link that bypasses it — the negative-boundary test below). The
        // observable pull CAN: the walk holds the enabled-list node while the gateable MeasureFunc
        // runs, and the notify is that same Observe call's continuation (NotifyMeasurement has no
        // disposed guard), so the collector's callback runs after Dispose returns. Dispose's Clear
        // leaves the node's own Next link intact, so the walk is unaffected by the removal.

        [Fact]
        public async Task LatePull_AfterDisposal_StillAppends_WhenWalkHoldsEnabledNode()
        {
            const string name = "SMALT.Tests.MeasurementConcurrency.LatePull.AfterDisposal";

            var insideMeasureFunc = new ManualResetEventSlim(false);
            var releaseMeasureFunc = new ManualResetEventSlim(false);
            var gateTimedOut = 0;

            TestTelemetryCollector? telemetry = null;
            Meter? meter = null;
            var meterHandedToWorker = false;
            var pulled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = Task.CompletedTask;
            try
            {
                telemetry = TestTelemetryCollector.Create(options =>
                    options.ListenToMeter(name));
                meter = new Meter(name);

                // The MeasureFunc is the gateable user code on the pull path: it runs inside
                // Observe, BEFORE the value is notified to the collector's callback. Gating it
                // pauses the pull with the walk holding this instrument's enabled-list node.
                Func<long> observeHeld = () =>
                {
                    insideMeasureFunc.Set();
                    if (!releaseMeasureFunc.Wait(TimeSpan.FromSeconds(5)))
                    {
                        Interlocked.Exchange(ref gateTimedOut, 1);
                    }
                    return 5L;
                };
                meter.CreateObservableCounter<long>("held.observable", observeHeld,
                    unit: "orders", description: "Held observable orders.");

                worker = Task.Run(async () =>
                {
                    try
                    {
                        telemetry!.PullObservableInstruments();
                        pulled.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        pulled.TrySetException(ex);
                    }

                    await cleanupSignal.Task;
                    meter.Dispose();
                    insideMeasureFunc.Dispose();
                    releaseMeasureFunc.Dispose();
                });
                meterHandedToWorker = true;

                // Wait until the pull is paused inside the MeasureFunc.
                Assert.True(insideMeasureFunc.Wait(TimeSpan.FromSeconds(5)),
                    "The pull did not reach the gated MeasureFunc.");

                // Dispose while the pull is paused: the collector's listener is removed and its
                // enabled list cleared, but the in-flight walk holds the node and Dispose does not
                // drain it — it returns. The guarantee is the observed snapshot, not real-time
                // ordering. The append has not happened yet, so an empty read here independently
                // catches an accidental append before disposal.
                telemetry.Dispose();
                Assert.Empty(telemetry.Measurements);

                // Release: the MeasureFunc returns, the notify (the Observe call's continuation)
                // reaches the collector's callback, and it appends AFTER Dispose returned.
                releaseMeasureFunc.Set();
                await pulled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(Volatile.Read(ref gateTimedOut) == 0,
                    "The gated MeasureFunc wait expired; the disposal-while-paused ordering was not proven.");

                // The late record is captured and remains readable after disposal.
                var record = Assert.Single(telemetry.Measurements);
                Assert.Equal(name, record.MeterName);
                Assert.Equal("held.observable", record.InstrumentName);
                Assert.Equal("orders", record.Unit);
                Assert.Equal("Held observable orders.", record.Description);
                Assert.IsType<long>(record.Value);
                Assert.Equal(5L, record.Value);

                // A fresh pull after disposal is a no-op: the collector nulled its listener and the
                // enabled list is cleared, so no new record arrives and the MeasureFunc is not
                // re-invoked (the gate would otherwise be re-entered).
                telemetry.PullObservableInstruments();
                Assert.Single(telemetry.Measurements);
            }
            finally
            {
                releaseMeasureFunc.Set();
                telemetry?.Dispose();
                if (!meterHandedToWorker)
                {
                    meter?.Dispose();
                    insideMeasureFunc.Dispose();
                    releaseMeasureFunc.Dispose();
                }
                cleanupSignal.TrySetResult();
                try
                {
                    await worker.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception)
                {
                    // Best-effort drain, as in the in-flight test above.
                }
            }
        }

        // ---- §5 delivery-conditional boundary: a removal before the walker reaches the node ---
        // The measurement-specific contrast to the activity pinned snapshot. On the live record
        // path, unlinking the collector's subscription while the walker is paused in an EARLIER
        // node's callback rewires that node's Next before the walker reads it, so the traversal
        // never reaches the collector's callback: the §5 delivery condition fails and the record
        // is not captured. This asserts the condition's failure (a permanent absence), not a
        // real-time ordering guarantee — and it is the deliberate contrast to the pull test above,
        // where the walk already holds the node and delivery continues.

        [Fact]
        public async Task EmissionRacingDisposal_DispatchDoesNotReachCollector_WhenUnlinkedBeforeTraversal()
        {
            const string name = "SMALT.Tests.MeasurementConcurrency.Race.UnlinkedBeforeTraversal";
            const long racingValue = 9_001L;

            var insideCallback = new ManualResetEventSlim(false);
            var releaseCallback = new ManualResetEventSlim(false);
            var gateTimedOut = 0;

            // Raw listener started first: its subscription node precedes the collector's. It gates
            // only the racing emission (sentinel value); the seed passes straight through.
            var rawListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == name)
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                }
            };
            rawListener.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
            {
                if (instrument.Meter.Name != name || value != racingValue)
                {
                    return;
                }

                insideCallback.Set();
                if (!releaseCallback.Wait(TimeSpan.FromSeconds(5)))
                {
                    Interlocked.Exchange(ref gateTimedOut, 1);
                }
            });

            TestTelemetryCollector? telemetry = null;
            Meter? meter = null;
            var meterHandedToWorker = false;
            var emitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = Task.CompletedTask;
            try
            {
                rawListener.Start();
                telemetry = TestTelemetryCollector.Create(options =>
                    options.ListenToMeter(name));
                meter = new Meter(name);
                var counter = meter.CreateCounter<long>("racing.counter");

                // Seed: a normal emission captured before any race, proving the collector's path is
                // intact so the racing emission's absence below is not vacuous.
                counter.Add(1, new KeyValuePair<string, object?>("phase", "seed"));
                Assert.Single(telemetry.Measurements);

                worker = Task.Run(async () =>
                {
                    try
                    {
                        counter.Add(racingValue, new KeyValuePair<string, object?>("phase", "racing"));
                        emitted.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        emitted.TrySetException(ex);
                    }

                    await cleanupSignal.Task;
                    meter.Dispose();
                    insideCallback.Dispose();
                    releaseCallback.Dispose();
                });
                meterHandedToWorker = true;

                Assert.True(insideCallback.Wait(TimeSpan.FromSeconds(5)),
                    "The record-path traversal did not reach the gated raw callback.");

                // The walker is paused in the raw (earlier) node; the collector's node is still
                // linked but not yet reached. Dispose unlinks the collector's subscription, rewiring
                // the raw node's Next past it. The read is empty of the racing record (its append
                // has not happened — and now never will).
                telemetry.Dispose();
                Assert.Single(telemetry.Measurements); // the seed only

                // Release: the raw callback returns and the walker reads the rewired Next, which no
                // longer reaches the collector's subscription. The dispatch never reaches the
                // collector's callback, so the racing measurement is not captured.
                releaseCallback.Set();
                await emitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(Volatile.Read(ref gateTimedOut) == 0,
                    "The gated callback wait expired; the unlink-before-traversal ordering was not proven.");

                // The racing record is permanently absent (the delivery condition failed); the seed
                // remains readable after disposal. This is the condition's failure, not a mere
                // gate-ordering "not yet" — the callback never runs.
                var final = telemetry.Measurements;
                var seed = Assert.Single(final);
                Assert.Equal("seed", seed.Tags["phase"]);
                Assert.DoesNotContain(final, r => Equals(r.Value, racingValue));
            }
            finally
            {
                releaseCallback.Set();
                telemetry?.Dispose();
                rawListener.Dispose();
                if (!meterHandedToWorker)
                {
                    meter?.Dispose();
                    insideCallback.Dispose();
                    releaseCallback.Dispose();
                }
                cleanupSignal.TrySetResult();
                try
                {
                    await worker.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception)
                {
                    // Best-effort drain, as in the in-flight test above.
                }
            }
        }
    }
}
