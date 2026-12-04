using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SMALT;
using Xunit;

namespace SMALT.Tests
{
    /// <summary>
    /// M1-03: the §5 lifecycle contract under genuine concurrency — late completions,
    /// in-flight callbacks, previously returned snapshots, and isolation versus deliberate
    /// interference. Every case is coordinated with explicit synchronisation signals
    /// (gated callbacks, <see cref="ManualResetEventSlim"/>, <see cref="TaskCompletionSource"/>)
    /// — no <c>Thread.Sleep</c> or timing races — so a failure is reproducible with xUnit
    /// parallel execution enabled. Each test uses a distinct source name (a shared name
    /// appears only in the deliberate interference test) and disposes its capture at the end.
    /// <para>
    /// The pinned-window technique follows <c>CollectorLifetimeTests</c>: a raw listener
    /// registered BEFORE the collector's listener is dispatched first — the source's
    /// listener list is copy-on-write in attachment order (ActivitySource.cs,
    /// <c>SynchronizedList.AddIfNotExist</c>/<c>EnumWithAction</c>) — so gating its
    /// <c>ActivityStopped</c> callback pauses a stop dispatch AFTER the listener-array
    /// snapshot was read (the enumeration reads the array reference once, before any
    /// callback) but BEFORE the collector's callback appends. The disposal guarantee is
    /// about that observed snapshot, not real-time ordering: the tests assert only the
    /// ordering and atomicity the contract promises (api-decision.md §5).
    /// </para>
    /// </summary>
    public class CollectorConcurrencyTests
    {
        // ---- Isolation: distinct source names, parallel collectors -------------------------

        [Fact]
        public async Task ParallelCollectors_DistinctSourceNames_DoNotInterfere()
        {
            const string nameA = "SMALT.Tests.CollectorConcurrency.Isolation.A";
            const string nameB = "SMALT.Tests.CollectorConcurrency.Isolation.B";
            const int emissionsPerWorker = 20;

            using var telemetryA = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(nameA));
            using var telemetryB = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(nameB));
            using var sourceA = new ActivitySource(nameA);
            using var sourceB = new ActivitySource(nameB);

            // Both workers start emitting on the same explicit signal, so the captures
            // genuinely overlap in time. Selection is per-listener exact-name matching,
            // so neither collector receives the other's source's stops.
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var workerA = Task.Run(async () =>
            {
                await start.Task;
                for (var i = 0; i < emissionsPerWorker; i++)
                {
                    var activity = sourceA.StartActivity($"A-{i}");
                    Assert.NotNull(activity);
                    activity!.Stop();
                }
            });
            var workerB = Task.Run(async () =>
            {
                await start.Task;
                for (var i = 0; i < emissionsPerWorker; i++)
                {
                    var activity = sourceB.StartActivity($"B-{i}");
                    Assert.NotNull(activity);
                    activity!.Stop();
                }
            });

            start.TrySetResult();
            await Task.WhenAll(workerA, workerB).WaitAsync(TimeSpan.FromSeconds(5));

            var recordsA = telemetryA.Activities;
            var recordsB = telemetryB.Activities;
            Assert.Equal(emissionsPerWorker, recordsA.Count);
            Assert.Equal(emissionsPerWorker, recordsB.Count);
            Assert.All(recordsA, r => Assert.Equal(nameA, r.SourceName));
            Assert.All(recordsB, r => Assert.Equal(nameB, r.SourceName));
            Assert.Equal(emissionsPerWorker, recordsA.Select(r => r.OperationName).Distinct().Count());
            Assert.Equal(emissionsPerWorker, recordsB.Select(r => r.OperationName).Distinct().Count());
        }

        // ---- Interference: a SHARED name is deliberate --------------------------------------

        [Fact]
        public async Task SharedSourceName_TwoCollectors_BothCaptureEveryEmission()
        {
            const string name = "SMALT.Tests.CollectorConcurrency.Interference.Shared";
            const int workerCount = 2;
            const int emissionsPerWorker = 20;
            const int total = workerCount * emissionsPerWorker;

            // Two collectors selecting the SAME name: the listeners are independent, so
            // every stop dispatch reaches both and both capture every emission. This is
            // the deliberate interference case — isolation requires distinct names.
            using var first = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var second = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var workers = Enumerable.Range(0, workerCount).Select(w => Task.Run(async () =>
            {
                await start.Task;
                for (var i = 0; i < emissionsPerWorker; i++)
                {
                    var activity = source.StartActivity($"Op-{w}-{i}");
                    Assert.NotNull(activity);
                    activity!.Stop();
                }
            })).ToArray();

            start.TrySetResult();
            await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(5));

            var recordsFirst = first.Activities;
            var recordsSecond = second.Activities;
            Assert.Equal(total, recordsFirst.Count);
            Assert.Equal(total, recordsSecond.Count);
            Assert.Equal(total, recordsFirst.Select(r => r.OperationName).Distinct().Count());
            // Both collectors saw exactly the same emissions.
            Assert.Equal(
                recordsFirst.Select(r => r.OperationName).OrderBy(n => n, StringComparer.Ordinal),
                recordsSecond.Select(r => r.OperationName).OrderBy(n => n, StringComparer.Ordinal));
        }

        // ---- §5 late completion: a stop after a read ----------------------------------------

        [Fact]
        public async Task LateStop_AfterRead_AppendsToNextRead_EarlierSnapshotUnchanged()
        {
            const string name = "SMALT.Tests.CollectorConcurrency.LateStop.AfterRead";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            try
            {
                var activity = source.StartActivity("LateOperation");
                Assert.NotNull(activity);
                activity!.SetTag("order.id", 42);

                // The read is entirely before the late stop: program order pins the
                // ordering, the stop runs on another thread, and the task await is the
                // explicit completion signal.
                var before = telemetry.Activities;
                Assert.Empty(before);

                await Task.Run(() => activity.Stop()).WaitAsync(TimeSpan.FromSeconds(5));

                // The late record is visible from the next read, complete.
                var after = telemetry.Activities;
                var record = Assert.Single(after);
                Assert.Equal("LateOperation", record.OperationName);
                Assert.Equal(name, record.SourceName);
                Assert.Equal(42, record.Tags["order.id"]);

                // The earlier array is a stable snapshot: the late append did not
                // mutate it (the shared empty array of a nothing-captured read included).
                Assert.Empty(before);
                Assert.NotSame(before, after);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- §5 late completion: a stop after disposal (pinned dispatch snapshot) -----------

        [Fact]
        public async Task LateStop_AfterDisposal_StillAppends_WhenListenerInDispatchSnapshot()
        {
            const string name = "SMALT.Tests.CollectorConcurrency.LateStop.AfterDisposal";

            var insideCallback = new ManualResetEventSlim(false);
            var releaseCallback = new ManualResetEventSlim(false);
            var gateTimedOut = 0;

            // Registered BEFORE the collector, so the source's listener list dispatches
            // this raw listener first. Gating its ActivityStopped pauses the stop dispatch
            // after the listener-array snapshot was read but before the collector's
            // callback appends — the pinned window. Other names return immediately, so
            // parallel tests are never gated.
            var rawListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = a =>
                {
                    if (a.Source.Name != name)
                    {
                        return;
                    }

                    // A wait expiry is recorded and asserted by the test body so it fails
                    // the probe explicitly rather than silently releasing the dispatch.
                    insideCallback.Set();
                    if (!releaseCallback.Wait(TimeSpan.FromSeconds(5)))
                    {
                        Interlocked.Exchange(ref gateTimedOut, 1);
                    }
                }
            };

            TestTelemetryCollector? telemetry = null;
            ActivitySource? source = null;
            var sourceHandedToWorker = false;
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = Task.CompletedTask;
            try
            {
                ActivitySource.AddActivityListener(rawListener);
                telemetry = TestTelemetryCollector.Create(options =>
                    options.ListenToActivitySource(name));
                source = new ActivitySource(name);

                Activity? incoming = Activity.Current;
                try
                {
                    var activity = source.StartActivity("LateAfterDisposal");
                    Assert.NotNull(activity);

                    worker = Task.Run(async () =>
                    {
                        try
                        {
                            activity!.Stop();
                            stopped.TrySetResult();
                        }
                        catch (Exception ex)
                        {
                            stopped.TrySetException(ex);
                        }

                        // Worker-owned cleanup (the lifetime-test pattern): the gates and
                        // the source stay alive for a worker completing after a best-effort
                        // drain expired, so no late path touches a disposed gate.
                        await cleanupSignal.Task;
                        source.Dispose();
                        insideCallback.Dispose();
                        releaseCallback.Dispose();
                    });
                    sourceHandedToWorker = true;

                    // Wait until the dispatch is paused inside the raw callback.
                    Assert.True(insideCallback.Wait(TimeSpan.FromSeconds(5)),
                        "The stop dispatch did not reach the gated raw callback.");

                    // Dispose while the dispatch is paused: the collector's listener is
                    // removed from the source's list (copy-on-write), but the in-flight
                    // enumeration holds the pre-disposal array. Dispose does not drain it
                    // and returns — the guarantee is the observed snapshot, not real-time
                    // ordering.
                    telemetry.Dispose();

                    // The gated append has not happened yet, so an empty read here
                    // independently catches an accidental append before disposal (N1) —
                    // it does not rely on the post-release Single assertion below.
                    Assert.Empty(telemetry.Activities);

                    // Release: the dispatch resumes over its pinned snapshot and the
                    // collector's callback appends AFTER Dispose returned.
                    releaseCallback.Set();
                    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(Volatile.Read(ref gateTimedOut) == 0,
                        "The gated callback wait expired; the disposal-while-paused ordering was not proven.");

                    // The late record is captured and remains readable after disposal.
                    var record = Assert.Single(telemetry.Activities);
                    Assert.Equal("LateAfterDisposal", record.OperationName);
                    Assert.Equal(name, record.SourceName);

                    // A fresh emission after disposal is NOT captured: the new dispatch
                    // reads the post-removal array (same-thread program order). The raw
                    // listener is still attached, so the activity is created but reaches
                    // no collector.
                    var fresh = source.StartActivity("FreshAfterDisposal");
                    Assert.NotNull(fresh);
                    fresh!.Stop();
                    Assert.Single(telemetry.Activities);
                }
                finally
                {
                    Activity.Current = incoming;
                }
            }
            finally
            {
                // Release the gate and detach the listeners on every path, then hand
                // cleanup to the worker and drain it best-effort. If the worker never
                // started, this path owns the source disposal.
                releaseCallback.Set();
                telemetry?.Dispose();
                rawListener.Dispose();
                if (!sourceHandedToWorker)
                {
                    source?.Dispose();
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
                    // Best-effort drain: a worker failure or timeout is already surfaced
                    // by the awaits/asserts in the test body; the worker's own cleanup
                    // path still disposes the source and the gates when it completes.
                }
            }
        }

        // ---- §5 in-flight callback at the moment of a read ----------------------------------

        [Fact]
        public async Task InFlightCallback_AtRead_ReadCompletesWithoutRecord_NextReadSeesItComplete()
        {
            const string name = "SMALT.Tests.CollectorConcurrency.InFlight.AtRead";

            var insideCallback = new ManualResetEventSlim(false);
            var releaseCallback = new ManualResetEventSlim(false);
            var gateTimedOut = 0;

            // The same pinned window as the disposal test: the raw listener is dispatched
            // first, so while its callback is paused the collector's append has not
            // happened and the gate is free.
            var rawListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = a =>
                {
                    if (a.Source.Name != name)
                    {
                        return;
                    }

                    insideCallback.Set();
                    if (!releaseCallback.Wait(TimeSpan.FromSeconds(5)))
                    {
                        Interlocked.Exchange(ref gateTimedOut, 1);
                    }
                }
            };

            TestTelemetryCollector? telemetry = null;
            ActivitySource? source = null;
            var sourceHandedToWorker = false;
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = Task.CompletedTask;
            try
            {
                ActivitySource.AddActivityListener(rawListener);
                telemetry = TestTelemetryCollector.Create(options =>
                    options.ListenToActivitySource(name));
                source = new ActivitySource(name);

                Activity? incoming = Activity.Current;
                try
                {
                    var activity = source.StartActivity("InFlightOperation");
                    Assert.NotNull(activity);
                    activity!.SetTag("order.id", 7);
                    activity.AddEvent(new ActivityEvent("checkpoint"));

                    worker = Task.Run(async () =>
                    {
                        try
                        {
                            activity!.Stop();
                            stopped.TrySetResult();
                        }
                        catch (Exception ex)
                        {
                            stopped.TrySetException(ex);
                        }

                        await cleanupSignal.Task;
                        source.Dispose();
                        insideCallback.Dispose();
                        releaseCallback.Dispose();
                    });
                    sourceHandedToWorker = true;

                    Assert.True(insideCallback.Wait(TimeSpan.FromSeconds(5)),
                        "The stop dispatch did not reach the gated raw callback.");

                    // A read with the callback in flight completes (the gate is free) and
                    // is entirely before the in-flight record — no partial record, no
                    // blocking on the dispatch.
                    var during = telemetry.Activities;
                    Assert.Empty(during);

                    releaseCallback.Set();
                    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(Volatile.Read(ref gateTimedOut) == 0,
                        "The gated callback wait expired; the read-while-paused ordering was not proven.");

                    // The next read sees the record whole: the append is atomic under the
                    // gate, so the record appears complete, never partially populated.
                    var after = telemetry.Activities;
                    var record = Assert.Single(after);
                    Assert.Equal("InFlightOperation", record.OperationName);
                    Assert.Equal(name, record.SourceName);
                    Assert.Equal(7, record.Tags["order.id"]);
                    Assert.Equal("checkpoint", Assert.Single(record.SpanEvents).Name);
                    Assert.NotEqual(default, record.TraceId);
                    Assert.NotEqual(default, record.SpanId);
                    Assert.NotNull(record.Id);

                    // The earlier read's array is unchanged by the later append.
                    Assert.Empty(during);
                    Assert.NotSame(during, after);
                }
                finally
                {
                    Activity.Current = incoming;
                }
            }
            finally
            {
                releaseCallback.Set();
                telemetry?.Dispose();
                rawListener.Dispose();
                if (!sourceHandedToWorker)
                {
                    source?.Dispose();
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
                    // Best-effort drain, as in the disposal test above.
                }
            }
        }

        // ---- §5 previously returned snapshots: stable across appends and disposal -----------

        [Fact]
        public async Task PreviouslyReturnedSnapshots_StableAcrossLaterAppendsAndDisposal()
        {
            const string name = "SMALT.Tests.CollectorConcurrency.Snapshot.Stability";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            try
            {
                var first = source.StartActivity("First");
                Assert.NotNull(first);
                first!.SetTag("phase", 1);
                first.Stop();

                var snapshot1 = telemetry.Activities;
                var firstRecord = Assert.Single(snapshot1);

                // A later append on another thread; the task await is the completion signal.
                var second = source.StartActivity("Second");
                Assert.NotNull(second);
                await Task.Run(() => second!.Stop()).WaitAsync(TimeSpan.FromSeconds(5));

                var snapshot2 = telemetry.Activities;
                Assert.Equal(2, snapshot2.Count);
                // The earlier array was not mutated by the later append: same count, same
                // record reference, same copied entries.
                Assert.Single(snapshot1);
                Assert.Same(firstRecord, snapshot1[0]);
                Assert.Same(firstRecord, snapshot2[0]);
                Assert.Equal(1, firstRecord.Tags["phase"]);
                Assert.Equal("First", snapshot1[0].OperationName);

                telemetry.Dispose();

                // Disposal mutates neither earlier array, and the records remain readable.
                Assert.Single(snapshot1);
                Assert.Equal(2, snapshot2.Count);
                Assert.Same(firstRecord, snapshot1[0]);
                Assert.Equal("First", snapshot1[0].OperationName);
                Assert.Equal("Second", snapshot2[1].OperationName);

                var snapshot3 = telemetry.Activities;
                Assert.Equal(2, snapshot3.Count);
                Assert.Same(firstRecord, snapshot3[0]);
                Assert.Same(snapshot2[1], snapshot3[1]);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- §5 read atomicity under genuine concurrent appends ------------------------------

        [Fact]
        public async Task ConcurrentReads_AreConsistentPrefixes_OfTheFinalAppendOrder()
        {
            const string name = "SMALT.Tests.CollectorConcurrency.Reads.Prefix";
            const string heldOperationName = "Op-Held";
            const int seedCount = 3;
            const int workerCount = 4;
            const int emissionsPerWorker = 25;
            // The seeds, the concurrent workers' emissions, and the one held stop.
            const int total = seedCount + workerCount * emissionsPerWorker + 1;

            var heldStopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseHeldStop = new ManualResetEventSlim(false);
            var gateTimedOut = 0;

            // The raw listener is dispatched first (attachment order). It gates exactly the
            // dedicated held stop — matched by operation name, not by a scheduling-dependent
            // counter — and passes every other stop straight through to the collector's
            // append. While the held stop is paused inside this callback its append has NOT
            // happened (the collector's callback is later in the same dispatch), which is the
            // pinned window for the guaranteed non-empty-prefix read below.
            var rawListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = a =>
                {
                    if (a.Source.Name != name || a.OperationName != heldOperationName)
                    {
                        return;
                    }

                    // A wait expiry is recorded and asserted by the test body so it fails
                    // the probe explicitly rather than silently releasing the dispatch.
                    heldStopEntered.TrySetResult();
                    if (!releaseHeldStop.Wait(TimeSpan.FromSeconds(5)))
                    {
                        Interlocked.Exchange(ref gateTimedOut, 1);
                    }
                }
            };

            TestTelemetryCollector? telemetry = null;
            ActivitySource? source = null;
            var workersStarted = false;
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Emissions-complete signal, distinct from the workers' task completion: the
            // workers also await the cleanup handshake (set only by the test's finally),
            // so the body must await this signal, not Task.WhenAll(workers).
            var allEmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var workers = Array.Empty<Task>();
            var finishedEmitters = 0;
            // The concurrent workers plus the dedicated held-stop task all signal completion.
            var emitterCount = workerCount + 1;
            var pendingCleanup = emitterCount;
            try
            {
                ActivitySource.AddActivityListener(rawListener);
                telemetry = TestTelemetryCollector.Create(options =>
                    options.ListenToActivitySource(name));
                source = new ActivitySource(name);

                Activity? incoming = Activity.Current;
                try
                {
                    // Seed phase — same-thread program order is the explicit synchronisation:
                    // each Stop dispatches synchronously and the collector's append completes
                    // before Stop returns (§5/§6), so after this loop seedCount appends have
                    // definitely completed. No worker has been released yet, so the read below
                    // confirms exactly the seeds before any concurrent emission can interleave.
                    for (var i = 0; i < seedCount; i++)
                    {
                        var seed = source.StartActivity($"Seed-{i}");
                        Assert.NotNull(seed);
                        seed!.SetTag("worker", -2);
                        seed!.SetTag("index", i);
                        seed.Stop();
                    }
                    Assert.Equal(seedCount, telemetry.Activities.Count);

                    workers = Enumerable.Range(0, workerCount).Select(w => Task.Run(async () =>
                    {
                        try
                        {
                            await start.Task;
                            for (var i = 0; i < emissionsPerWorker; i++)
                            {
                                var activity = source.StartActivity($"Op-{w}-{i}");
                                Assert.NotNull(activity);
                                activity!.SetTag("worker", w);
                                activity!.SetTag("index", i);
                                activity.Stop();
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
                            // Worker-owned cleanup: the last emitter disposes the gate and the
                            // source after the test's finally released everything, so no late
                            // path touches a disposed gate and no worker is stranded.
                            await cleanupSignal.Task;
                            if (Interlocked.Decrement(ref pendingCleanup) == 0)
                            {
                                source.Dispose();
                                releaseHeldStop.Dispose();
                            }
                        }
                    })).ToArray();

                    // The dedicated held-stop task: its stop is gated by the raw listener, so
                    // its append stays pending until the test releases the gate. It counts
                    // toward the emissions-complete signal like any other emitter.
                    var heldWorker = Task.Run(async () =>
                    {
                        try
                        {
                            await start.Task;
                            var held = source.StartActivity(heldOperationName);
                            Assert.NotNull(held);
                            held!.SetTag("worker", -1);
                            held!.SetTag("index", -1);
                            held.Stop();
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
                                source.Dispose();
                                releaseHeldStop.Dispose();
                            }
                        }
                    });
                    workers = workers.Append(heldWorker).ToArray();
                    workersStarted = true;

                    start.TrySetResult();

                    // Wait until the held stop is paused inside the raw callback. At this
                    // moment the seedCount seed appends have completed (program order above)
                    // and the held stop's append is still pending (blocked before the
                    // collector's callback) — the guaranteed window, independent of
                    // thread-scheduling luck.
                    await heldStopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                    // The GUARANTEED read: non-empty (the seeds are appended) and excluding
                    // the held record (its append is ordered after this read on the gate).
                    var pinnedRead = telemetry.Activities;
                    Assert.True(pinnedRead.Count >= seedCount,
                        "The guaranteed window must contain the completed seed appends.");
                    Assert.DoesNotContain(pinnedRead, r => r.OperationName == heldOperationName);

                    releaseHeldStop.Set();

                    // ADDITIONAL STRESS COVERAGE — not a guaranteed contention window: keep
                    // reading while the workers run. Termination is the explicit
                    // emissions-complete signal, not a sleep; the cap only bounds a
                    // pathological spin. Depending on scheduling this loop may take zero
                    // reads, and every read it takes is non-empty — the seed appends
                    // completed before this loop and nothing removes records, so it cannot
                    // see an empty snapshot; the prefix assertion still holds for each.
                    // The guaranteed non-empty proper prefix is pinnedRead above, not this
                    // loop.
                    var pollReads = new List<IReadOnlyList<ActivityRecord>>();
                    while (!allEmitted.Task.IsCompleted && pollReads.Count < 10_000)
                    {
                        pollReads.Add(telemetry.Activities);
                    }
                    await allEmitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(Volatile.Read(ref gateTimedOut) == 0,
                        "The gated callback wait expired; the guaranteed non-empty-prefix window was not proven.");

                    var final = telemetry.Activities;
                    Assert.Equal(total, final.Count);
                    Assert.Equal(total, final.Select(r => r.OperationName).Distinct().Count());
                    Assert.All(final, r =>
                    {
                        Assert.Equal(name, r.SourceName);
                        Assert.NotNull(r.OperationName);
                        Assert.True(r.Tags.ContainsKey("worker"));
                        Assert.True(r.Tags.ContainsKey("index"));
                    });

                    // The guaranteed read is a NON-EMPTY PROPER prefix of the final append
                    // order: it holds the completed seeds (and possibly some worker records)
                    // but not the held record, which appends only after release — so it is
                    // strictly shorter than the final order. This is the load-bearing B1
                    // assertion; removing the guaranteed window would let it pass vacuously.
                    Assert.True(pinnedRead.Count > 0,
                        "The guaranteed read must be a non-empty intermediate prefix.");
                    Assert.True(pinnedRead.Count < final.Count,
                        "The guaranteed read must be a proper prefix of the final append order.");

                    // Every read — the guaranteed pinned read and the stress reads — is a
                    // consistent prefix of the final append order: the gate serialises reads
                    // and appends, and with no Clear appends only add at the tail, so a read
                    // is entirely before or entirely after each record and never observes a
                    // partial one. The assertion holds for every interleaving.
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
                    Activity.Current = incoming;
                }
            }
            finally
            {
                start.TrySetResult();
                releaseHeldStop.Set();
                telemetry?.Dispose();
                rawListener.Dispose();
                if (!workersStarted)
                {
                    source?.Dispose();
                    releaseHeldStop.Dispose();
                }
                cleanupSignal.TrySetResult();
                try
                {
                    await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception)
                {
                    // Best-effort drain: a worker failure or timeout is already surfaced
                    // by the awaits/asserts in the test body; the workers' own cleanup
                    // path still disposes the source and the gate when they complete.
                }
            }
        }
    }
}
