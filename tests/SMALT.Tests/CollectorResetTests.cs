using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SMALT;
using Xunit;

namespace SMALT.Tests
{
    /// <summary>
    /// M3-07: the §5 clear contract — <c>TestTelemetryCollector.Clear()</c> resets both captured
    /// lists together while the listeners and the frozen selection stay active. Covers the
    /// two-phase consumer scenario on both signals, the two orderings of an in-flight append
    /// against the reset for each signal with explicit synchronisation (the obligation the §5
    /// clear bullet retained when M1-03 dropped <c>Clear</c>, and its M2-03 measurement mirror),
    /// existing snapshots across a reset, and the post-disposal edge.
    /// <para>
    /// Every case is coordinated with explicit synchronisation signals (gated callbacks,
    /// <see cref="ManualResetEventSlim"/>, <see cref="TaskCompletionSource"/>) — no
    /// <c>Thread.Sleep</c> or timing races — so a failure is reproducible with xUnit parallel
    /// execution enabled. The pinned-window technique follows <c>CollectorConcurrencyTests</c> and
    /// <c>MeasurementConcurrencyTests</c>: listener dispatch order is attachment (activity) or
    /// start/enable (measurement) order, so a raw listener registered BEFORE the collector pauses
    /// a dispatch after the snapshot read but BEFORE the collector's append (the append-ordered-
    /// AFTER-the-reset window), and one registered AFTER the collector runs only once the
    /// collector's append has already completed (the append-ordered-BEFORE-the-reset window while
    /// the dispatch is still in flight). Each test uses distinct source and meter names and
    /// disposes its capture at the end.
    /// </para>
    /// </summary>
    public class CollectorResetTests
    {
        // ---- Two-phase consumer scenario: setup captures dropped, capture continues -----------

        [Fact]
        public void Clear_TwoPhaseConsumer_KeepsListenersAndSelectionsActive()
        {
            const string sourceName = "SMALT.Tests.CollectorReset.TwoPhase.Source";
            const string meterName = "SMALT.Tests.CollectorReset.TwoPhase.Meter";
            const string unselectedSourceName = "SMALT.Tests.CollectorReset.TwoPhase.UnselectedSource";
            const string unselectedMeterName = "SMALT.Tests.CollectorReset.TwoPhase.UnselectedMeter";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(sourceName).ListenToMeter(meterName));
            using var source = new ActivitySource(sourceName);
            using var meter = new Meter(meterName);
            var counter = meter.CreateCounter<long>("phase.counter", "orders", "Phase orders.");

            Activity? incoming = Activity.Current;
            try
            {
                // Phase 1 — setup captures land in both buffers (same-thread program order:
                // Stop and Add dispatch synchronously, so both appends completed).
                var setup = source.StartActivity("SetupOperation");
                Assert.NotNull(setup);
                setup!.Stop();
                counter.Add(1, new KeyValuePair<string, object?>("phase", "setup"));
                Assert.Single(telemetry.Activities);
                Assert.Single(telemetry.Measurements);

                // The reset discards both buffers together; a second reset is a no-op.
                telemetry.Clear();
                Assert.Empty(telemetry.Activities);
                Assert.Empty(telemetry.Measurements);
                telemetry.Clear();
                Assert.Empty(telemetry.Activities);
                Assert.Empty(telemetry.Measurements);

                // Phase 2 — the same collector, listeners and selection still active: both
                // signals keep capturing into the fresh lists.
                var action = source.StartActivity("ActionOperation");
                Assert.NotNull(action);
                action!.Stop();
                counter.Add(2, new KeyValuePair<string, object?>("phase", "action"));

                var activity = Assert.Single(telemetry.Activities);
                Assert.Equal("ActionOperation", activity.OperationName);
                Assert.Equal(sourceName, activity.SourceName);
                var measurement = Assert.Single(telemetry.Measurements);
                Assert.Equal(meterName, measurement.MeterName);
                Assert.Equal("phase.counter", measurement.InstrumentName);
                Assert.Equal(2L, measurement.Value);
                Assert.Equal("action", measurement.Tags["phase"]);

                // The frozen selection still excludes unselected names after the reset: the
                // unselected source is sampled by a dedicated raw listener (so its stop really
                // dispatches) and the unselected meter's counter is recorded, yet neither
                // reaches the collector.
                using var rawListener = new ActivityListener
                {
                    ShouldListenTo = s => s.Name == unselectedSourceName,
                    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                };
                ActivitySource.AddActivityListener(rawListener);
                using var otherSource = new ActivitySource(unselectedSourceName);
                using var otherMeter = new Meter(unselectedMeterName);
                var otherCounter = otherMeter.CreateCounter<long>("other.counter");
                var unselected = otherSource.StartActivity("UnselectedOperation");
                Assert.NotNull(unselected);
                unselected!.Stop();
                otherCounter.Add(99);
                Assert.Single(telemetry.Activities);
                Assert.Single(telemetry.Measurements);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- Existing snapshots across a reset -------------------------------------------------

        [Fact]
        public async Task PreviouslyReturnedSnapshots_UnchangedAcrossClear()
        {
            const string sourceName = "SMALT.Tests.CollectorReset.Snapshots.Source";
            const string meterName = "SMALT.Tests.CollectorReset.Snapshots.Meter";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(sourceName).ListenToMeter(meterName));
            using var source = new ActivitySource(sourceName);
            using var meter = new Meter(meterName);
            var counter = meter.CreateCounter<long>("snapshot.counter");

            Activity? incoming = Activity.Current;
            try
            {
                // A nothing-captured read is the shared empty array of the list instantiation
                // (§4); the first post-reset read is that same array — the reset returns the
                // lists to the nothing-captured state, it does not swap the storage. Observed
                // on the installed .NET 10.0.11 and re-observed on .NET 11.0.0.
                var emptyBeforeCapture = telemetry.Activities;
                Assert.Empty(emptyBeforeCapture);

                counter.Add(1, new KeyValuePair<string, object?>("phase", "setup"));
                var setupActivity = source.StartActivity("SetupOperation");
                Assert.NotNull(setupActivity);
                setupActivity!.SetTag("phase", "setup");
                setupActivity.Stop();

                var activitiesBefore = telemetry.Activities;
                var heldActivity = Assert.Single(activitiesBefore);
                var measurementsBefore = telemetry.Measurements;
                var heldMeasurement = Assert.Single(measurementsBefore);

                telemetry.Clear();
                Assert.Same(emptyBeforeCapture, telemetry.Activities);

                // A phase-2 append on another thread; the task await is the completion signal.
                await Task.Run(() =>
                {
                    counter.Add(2, new KeyValuePair<string, object?>("phase", "action"));
                    var action = source.StartActivity("ActionOperation");
                    Assert.NotNull(action);
                    action!.Stop();
                }).WaitAsync(TimeSpan.FromSeconds(5));

                var activitiesAfter = telemetry.Activities;
                var measurementsAfter = telemetry.Measurements;
                Assert.Equal("ActionOperation", Assert.Single(activitiesAfter).OperationName);
                Assert.Equal(2L, Assert.Single(measurementsAfter).Value);

                // The arrays handed out before the reset are stable snapshots: the reset and
                // the later append mutate neither — same length, same record references, and
                // every field remains readable.
                Assert.Single(activitiesBefore);
                Assert.Same(heldActivity, activitiesBefore[0]);
                Assert.Equal("SetupOperation", activitiesBefore[0].OperationName);
                Assert.Equal("setup", heldActivity.Tags["phase"]);
                Assert.Single(measurementsBefore);
                Assert.Same(heldMeasurement, measurementsBefore[0]);
                Assert.Equal(1L, measurementsBefore[0].Value);
                Assert.NotSame(activitiesBefore, activitiesAfter);
                Assert.NotSame(measurementsBefore, measurementsAfter);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- Activity append ordered BEFORE the reset, dispatch still in flight ----------------

        [Fact]
        public async Task ActivityAppendOrderedBeforeReset_IsCleared_WhileDispatchInFlight()
        {
            const string name = "SMALT.Tests.CollectorReset.ActivityBefore";
            const string heldOperationName = "Op-BeforeReset";

            var insideCallback = new ManualResetEventSlim(false);
            var releaseCallback = new ManualResetEventSlim(false);
            var gateTimedOut = 0;

            // Registered AFTER the collector's listener, so this stop dispatch runs the
            // collector's callback — the append — FIRST and pauses here afterwards. When the
            // gate signals, the append has already won the gate and completed while the
            // dispatch is still in flight (Stop has not returned), so a reset taken now is
            // ordered after the append and must discard the record.
            // The `using var` is a safety net alongside the explicit dispose in the finally:
            // an early assertion failure must not leave the listener registered (double
            // disposal is idempotent).
            using var rawListener = new ActivityListener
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
                telemetry = TestTelemetryCollector.Create(options =>
                    options.ListenToActivitySource(name));
                ActivitySource.AddActivityListener(rawListener);
                source = new ActivitySource(name);

                Activity? incoming = Activity.Current;
                try
                {
                    var activity = source.StartActivity(heldOperationName);
                    Assert.NotNull(activity);
                    activity!.SetTag("phase", "before-reset");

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

                        // Worker-owned cleanup (the concurrency-test pattern): the gates and
                        // the source stay alive for a worker completing after a best-effort
                        // drain expired, so no late path touches a disposed gate.
                        await cleanupSignal.Task;
                        source.Dispose();
                        insideCallback.Dispose();
                        releaseCallback.Dispose();
                    });
                    sourceHandedToWorker = true;

                    Assert.True(insideCallback.Wait(TimeSpan.FromSeconds(5)),
                        "The stop dispatch did not reach the gated raw callback after the collector's append.");

                    // The append preceded this gated callback in the same dispatch, so it has
                    // won the gate and completed: the read proves it.
                    var beforeReset = telemetry.Activities;
                    var heldRecord = Assert.Single(beforeReset);
                    Assert.Equal(heldOperationName, heldRecord.OperationName);

                    // The reset wins the gate while the dispatch is paused in the raw callback:
                    // the append is ordered before the reset, so its record is discarded — even
                    // though the emitting callback is still in flight.
                    telemetry.Clear();
                    Assert.Empty(telemetry.Activities);

                    // The snapshot handed out before the reset is unchanged (§4).
                    Assert.Single(beforeReset);
                    Assert.Same(heldRecord, beforeReset[0]);

                    releaseCallback.Set();
                    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(Volatile.Read(ref gateTimedOut) == 0,
                        "The gated callback wait expired; the reset-while-paused ordering was not proven.");

                    // The record stays discarded once the emission completes: an append ordered
                    // before the reset does not reappear in the fresh list.
                    Assert.Empty(telemetry.Activities);
                    Assert.Empty(telemetry.Measurements);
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
                    // Best-effort drain: a worker failure or timeout is already surfaced
                    // by the awaits/asserts in the test body.
                }
            }
        }

        // ---- Activity append ordered AFTER the reset -------------------------------------------

        [Fact]
        public async Task ActivityAppendOrderedAfterReset_SurvivesInFreshLists()
        {
            const string name = "SMALT.Tests.CollectorReset.ActivityAfter";
            const string heldOperationName = "Op-AfterReset";

            var insideCallback = new ManualResetEventSlim(false);
            var releaseCallback = new ManualResetEventSlim(false);
            var gateTimedOut = 0;

            // Registered BEFORE the collector's listener (the established pinned window): the
            // dispatch pauses in this callback after the listener-array snapshot was read but
            // before the collector's callback appends, so the held stop's append is still
            // pending — ordered after any reset the test takes during the pause.
            // The `using var` is a safety net alongside the explicit dispose in the finally
            // (an early assertion failure must not leave the listener registered; double
            // disposal is idempotent).
            using var rawListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = a =>
                {
                    if (a.Source.Name != name || a.OperationName != heldOperationName)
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
                    // A setup record appended and completed before the reset (same-thread
                    // program order) — it must be discarded with the reset.
                    var setup = source.StartActivity("Op-Setup");
                    Assert.NotNull(setup);
                    setup!.Stop();
                    Assert.Single(telemetry.Activities);

                    var activity = source.StartActivity(heldOperationName);
                    Assert.NotNull(activity);
                    activity!.SetTag("phase", "after-reset");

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

                    // The held append has not won the gate yet, so this reset orders before
                    // it: the setup record is cleared and the read after the reset — while the
                    // dispatch is paused — shows the fresh empty list.
                    telemetry.Clear();
                    Assert.Empty(telemetry.Activities);

                    // Release: the dispatch resumes and the collector's append wins the gate
                    // after the reset, so the record survives in the fresh list — complete,
                    // never partial (the append is atomic under the gate).
                    releaseCallback.Set();
                    await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(Volatile.Read(ref gateTimedOut) == 0,
                        "The gated callback wait expired; the reset-while-paused ordering was not proven.");

                    var record = Assert.Single(telemetry.Activities);
                    Assert.Equal(heldOperationName, record.OperationName);
                    Assert.Equal(name, record.SourceName);
                    Assert.Equal("after-reset", record.Tags["phase"]);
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
                    // Best-effort drain, as in the companion test.
                }
            }
        }

        // ---- Measurement append ordered BEFORE the reset, dispatch still in flight -------------

        [Fact]
        public async Task MeasurementAppendOrderedBeforeReset_IsCleared_WhileDispatchInFlight()
        {
            const string name = "SMALT.Tests.CollectorReset.MeasurementBefore";
            const long heldValue = 9_100L;

            var insideCallback = new ManualResetEventSlim(false);
            var releaseCallback = new ManualResetEventSlim(false);
            var gateTimedOut = 0;

            // A raw listener started AFTER the collector, so its subscription node follows the
            // collector's in the instrument's subscription list (enable order = start order):
            // the record-path traversal runs the collector's callback — the append — first and
            // pauses here afterwards. When the gate signals, the append has won the gate and
            // completed while the traversal is still in flight, so a reset taken now orders
            // after the append and must discard the record.
            // The `using var` is a safety net alongside the explicit dispose in the finally
            // (an early assertion failure must not leave the listener registered; double
            // disposal is idempotent).
            using var rawListener = new MeterListener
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
                telemetry = TestTelemetryCollector.Create(options =>
                    options.ListenToMeter(name));
                rawListener.Start(); // started AFTER the collector — its node follows
                meter = new Meter(name);
                var counter = meter.CreateCounter<long>("reset.before.counter");

                worker = Task.Run(async () =>
                {
                    try
                    {
                        counter.Add(heldValue, new KeyValuePair<string, object?>("phase", "before-reset"));
                        emitted.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        emitted.TrySetException(ex);
                    }

                    // Worker-owned cleanup, as in the companion tests.
                    await cleanupSignal.Task;
                    meter.Dispose();
                    insideCallback.Dispose();
                    releaseCallback.Dispose();
                });
                meterHandedToWorker = true;

                Assert.True(insideCallback.Wait(TimeSpan.FromSeconds(5)),
                    "The record-path traversal did not reach the gated raw callback after the collector's append.");

                // The append preceded this gated callback in the same traversal: completed.
                var heldRecord = Assert.Single(telemetry.Measurements);
                Assert.Equal(heldValue, heldRecord.Value);

                // The reset wins the gate while the traversal is paused in the raw callback:
                // the append is ordered before the reset, so its record is discarded.
                telemetry.Clear();
                Assert.Empty(telemetry.Measurements);

                releaseCallback.Set();
                await emitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(Volatile.Read(ref gateTimedOut) == 0,
                    "The gated callback wait expired; the reset-while-paused ordering was not proven.");

                // The record stays discarded once the emission completes: an append ordered
                // before the reset does not reappear in the fresh list.
                Assert.Empty(telemetry.Measurements);
                Assert.Empty(telemetry.Activities);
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
                    // Best-effort drain, as in the companion tests.
                }
            }
        }

        // ---- Measurement append ordered AFTER the reset ----------------------------------------

        [Fact]
        public async Task MeasurementAppendOrderedAfterReset_SurvivesInFreshLists()
        {
            const string name = "SMALT.Tests.CollectorReset.MeasurementAfter";
            const long heldValue = 9_200L;

            var insideCallback = new ManualResetEventSlim(false);
            var releaseCallback = new ManualResetEventSlim(false);
            var gateTimedOut = 0;

            // A raw listener started BEFORE the collector (the established pinned window): its
            // subscription node precedes the collector's, so gating its callback pauses the
            // traversal after the head link was read but before the collector's append — the
            // held emission's append is ordered after any reset taken during the pause.
            // The `using var` is a safety net alongside the explicit dispose in the finally
            // (an early assertion failure must not leave the listener registered; double
            // disposal is idempotent).
            using var rawListener = new MeterListener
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
                rawListener.Start(); // started BEFORE the collector — its node precedes
                telemetry = TestTelemetryCollector.Create(options =>
                    options.ListenToMeter(name));
                meter = new Meter(name);
                var counter = meter.CreateCounter<long>("reset.after.counter");

                // A setup measurement appended and completed before the reset (same-thread
                // program order) — it must be discarded with the reset.
                counter.Add(1, new KeyValuePair<string, object?>("phase", "setup"));
                Assert.Single(telemetry.Measurements);

                worker = Task.Run(async () =>
                {
                    try
                    {
                        counter.Add(heldValue, new KeyValuePair<string, object?>("phase", "after-reset"));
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

                // The held append has not won the gate yet, so this reset orders before it:
                // the setup record is cleared and the read during the pause is empty.
                telemetry.Clear();
                Assert.Empty(telemetry.Measurements);

                // Release: the traversal resumes and the collector's append wins the gate
                // after the reset, so the record survives in the fresh list — complete.
                releaseCallback.Set();
                await emitted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(Volatile.Read(ref gateTimedOut) == 0,
                    "The gated callback wait expired; the reset-while-paused ordering was not proven.");

                var record = Assert.Single(telemetry.Measurements);
                Assert.Equal(name, record.MeterName);
                Assert.Equal("reset.after.counter", record.InstrumentName);
                Assert.Equal(heldValue, record.Value);
                Assert.Equal("after-reset", record.Tags["phase"]);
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
                    // Best-effort drain, as in the companion tests.
                }
            }
        }

        // ---- The post-disposal edge -------------------------------------------------------------

        [Fact]
        public void Clear_AfterDisposal_DiscardsCapturedRecords_WithoutThrowing()
        {
            const string sourceName = "SMALT.Tests.CollectorReset.Disposal.Source";
            const string meterName = "SMALT.Tests.CollectorReset.Disposal.Meter";

            // The `using var` is a safety net alongside the explicit mid-body dispose: an
            // assertion failure before the dispose must not leave the listeners registered
            // (the scope-end double dispose is a no-op).
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(sourceName).ListenToMeter(meterName));
            using var source = new ActivitySource(sourceName);
            using var meter = new Meter(meterName);
            var counter = meter.CreateCounter<long>("disposal.counter");

            Activity? incoming = Activity.Current;
            try
            {
                var activity = source.StartActivity("DisposalEdgeOperation");
                Assert.NotNull(activity);
                activity!.Stop();
                counter.Add(1);

                telemetry.Dispose();

                // Disposal keeps the captured records readable (§5); the reset discards them
                // and throws nothing. It does not restart capture — disposal stopped it.
                Assert.Single(telemetry.Activities);
                Assert.Single(telemetry.Measurements);
                telemetry.Clear();
                Assert.Empty(telemetry.Activities);
                Assert.Empty(telemetry.Measurements);
                telemetry.Clear(); // a second reset on the disposed collector is a no-op
                Assert.Empty(telemetry.Activities);

                // A fresh emission after the reset is not captured: the collector's listeners
                // were detached at Dispose (§5, same-thread program order) — on the activity
                // leg the source now samples no activity at all, and on the measurement leg
                // the record-path traversal never reaches the collector's subscription.
                var after = source.StartActivity("AfterEverything");
                after?.Stop();
                counter.Add(2, new KeyValuePair<string, object?>("phase", "after-disposal"));
                Assert.Empty(telemetry.Activities);
                Assert.Empty(telemetry.Measurements);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }
    }
}
