using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using SMALT;
using Xunit;

namespace SMALT.Tests
{
    /// <summary>
    /// M1-01: source selection and activity-listener lifetime for the combined collector.
    /// Each test is a self-contained consumer scenario using a distinct source name, because
    /// the listener list is process-wide and other tests in this assembly register listeners
    /// in parallel. The decisions these tests exercise are recorded in
    /// docs/design/api-decision.md (§1 selection/lazy creation, §3 sampling and parent-id
    /// handoff, §5 reads/disposal, §6 completed-activity visibility). Concurrent cases are
    /// coordinated with explicit signals so a failure is reproducible under parallel execution.
    /// </summary>
    public class CollectorLifetimeTests
    {
        // ---- §1 / acceptance 1: exact-name union matching ----------------------------------

        [Fact]
        public void TwoSelectedSourcesAreCaptured_AndUnrelatedThirdIsExcluded()
        {
            const string nameA = "SMALT.Tests.CollectorLifetime.Union.A";
            const string nameB = "SMALT.Tests.CollectorLifetime.Union.B";
            // A case-only mismatch of nameA: excluded by ordinal matching, so a regression to
            // case-insensitive matching would also be caught here (it would create "FromC").
            const string nameC = "SMALT.Tests.CollectorLifetime.Union.a";

            using var telemetry = TestTelemetryCollector.Create(options => options
                .ListenToActivitySource(nameA)
                .ListenToActivitySource(nameB));

            using var sourceA = new ActivitySource(nameA);
            using var sourceB = new ActivitySource(nameB);
            using var sourceC = new ActivitySource(nameC); // not selected

            var a = sourceA.StartActivity("FromA");
            var b = sourceB.StartActivity("FromB");
            var c = sourceC.StartActivity("FromC");

            Assert.NotNull(a);
            Assert.NotNull(b);
            // No listener opts into the unselected third name, so no activity is created.
            Assert.Null(c);

            // Stop in reverse start order (b is nested under a) to restore Activity.Current.
            b!.Stop();
            a!.Stop();

            var records = telemetry.Activities;
            Assert.Equal(2, records.Count);
            Assert.Contains(records, r => r.SourceName == nameA && r.OperationName == "FromA");
            Assert.Contains(records, r => r.SourceName == nameB && r.OperationName == "FromB");
            Assert.DoesNotContain(records, r => r.SourceName == nameC);
        }

        // ---- §1 / acceptance 2: lazy listener creation -------------------------------------

        [Fact]
        public void NoActivitySourcesSelected_CapturesNoActivities()
        {
            // Consumer-visible consequence of lazy creation: with no activity source selected
            // there is no activity listener, so nothing is captured and emissions are unobserved.
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter("SMALT.Tests.CollectorLifetime.Lazy.MeterOnly"));

            using var source = new ActivitySource("SMALT.Tests.CollectorLifetime.Lazy.Unselected");

            var activity = source.StartActivity("Unobserved");
            Assert.Null(activity);
            Assert.Empty(telemetry.Activities);
        }

        [Fact]
        public void ActivityListener_IsCreatedOnlyWhenAtLeastOneSourceSelected()
        {
            // White-box check: lazy creation has no consumer-visible signature beyond
            // non-capture (a never-matching eager listener would also capture nothing), so the
            // "created only if >= 1 source is selected" guarantee is asserted on the listener
            // field directly. The consumer-visible consequence is the test above.
            using var meterOnly = TestTelemetryCollector.Create(options =>
                options.ListenToMeter("SMALT.Tests.CollectorLifetime.Lazy.Field.MeterOnly"));
            Assert.Null(GetActivityListener(meterOnly));

            using var empty = TestTelemetryCollector.Create(_ => { });
            Assert.Null(GetActivityListener(empty));

            using var withSource = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource("SMALT.Tests.CollectorLifetime.Lazy.Field.WithSource"));
            Assert.NotNull(GetActivityListener(withSource));
        }

        private static ActivityListener? GetActivityListener(TestTelemetryCollector collector)
        {
            var field = typeof(TestTelemetryCollector)
                .GetField("_listener", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(field);
            return (ActivityListener?)field!.GetValue(collector);
        }

        // ---- §3 / §5 / acceptance 3: registration timing and the registration race ---------

        [Fact]
        public void CollectorCreatedBeforeSource_CapturesFirstEmission()
        {
            const string name = "SMALT.Tests.CollectorLifetime.Timing.EarlyCollector";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));

            // The listener is registered before the source exists; the source discovers it at
            // construction, so the first emission is captured.
            using var source = new ActivitySource(name);
            var activity = source.StartActivity("FirstOperation");
            Assert.NotNull(activity);
            activity!.Stop();

            Assert.Single(telemetry.Activities);
        }

        [Fact]
        public void CollectorCreatedAfterSource_CapturesLaterEmission_AndDoesNotReplayEarlierEmission()
        {
            const string name = "SMALT.Tests.CollectorLifetime.Timing.LateCollector";

            using var source = new ActivitySource(name); // created BEFORE the collector

            // An emission before any matching listener exists returns null and is not buffered.
            var before = source.StartActivity("BeforeCollector");
            Assert.Null(before);

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));

            var after = source.StartActivity("AfterCollector");
            Assert.NotNull(after);
            after!.Stop();

            // Only the later emission is captured; registration does not replay the earlier one.
            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("AfterCollector", record.OperationName);
        }

        [Trait("RuntimeScope", "VersionPinned")]
        [Fact]
        public async Task RegistrationRace_SourceConstructedDuringDisposal_DisposedListenerAttachmentIsVersionPinned()
        {
            // Deterministic pin of the RAW runtime registration-race mechanism (api-decision.md
            // §5): the ActivitySource constructor seeds its own listener list from the
            // process-wide list, so a source constructed racing DetachListener can attach a raw
            // ActivityListener AFTER the global removal. What then happens for a RAW listener is
            // version-pinned: .NET 10 leaves the raced attachment in place and it still receives
            // that source's callbacks; .NET 11's constructor sweeps the disposed listener back off
            // the racing source's own list after seeding — the sweep removes the disposed listener
            // only, so a source with another matching listener is not left unsampled (this test's
            // distinct name has no other matching listener, which is why StartActivity is null in
            // the v11 branch). SMALT's TestTelemetryCollector guards its own callbacks against
            // disposal so it stops sampling and capturing on BOTH runtimes (see the collector-level
            // race tests below). This test pins the underlying raw-runtime MID-CONSTRUCTION race
            // window — the constructor is paused inside the listener-seeding enumeration. The
            // sequential case (construction ordered AFTER disposal completes) is not
            // version-pinned: the constructor reads a process-wide list that no longer contains
            // the disposed listener, so the disposed listener never attaches and captures nothing
            // on either runtime. A raw listener is used so its ShouldListenTo can be gated with
            // explicit signals to pin the window.
            const string name = "SMALT.Tests.CollectorLifetime.Race.Mechanism";

            // The gates are disposed by the worker's cleanup path, not at test-method end: a
            // worker completing after the drains expired must still be able to Set/Wait them
            // (a disposed gate throws inside the constructor, leaking the already-registered source).
            var insideShouldListenTo = new ManualResetEventSlim(false);
            var releaseConstruction = new ManualResetEventSlim(false);
            var gateTimedOut = 0;
            var stopped = new List<Activity>();

            var listener = new ActivityListener
            {
                ShouldListenTo = s =>
                {
                    if (s.Name != name)
                    {
                        return false;
                    }

                    // The constructor is inside the listener-seeding enumeration. Pause here,
                    // with the listener still globally present, until disposal has run. The
                    // wait is bounded and the gate is released in finally, so a failed test
                    // never strands the worker. A wait expiry is recorded and asserted by the
                    // test body: it must fail the probe explicitly, not silently release
                    // construction. It is not thrown here — a throw would escape the
                    // constructor after the source joined the global active-source list
                    // (ActivitySource.cs:60), leaking a source no one holds a reference to.
                    insideShouldListenTo.Set();
                    if (!releaseConstruction.Wait(TimeSpan.FromSeconds(5)))
                    {
                        Interlocked.Exchange(ref gateTimedOut, 1);
                    }
                    return true;
                },
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = a =>
                {
                    lock (stopped)
                    {
                        stopped.Add(a);
                    }
                }
            };

            var constructed = new TaskCompletionSource<ActivitySource>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = Task.CompletedTask;
            try
            {
                ActivitySource.AddActivityListener(listener);
                worker = Task.Run(async () =>
                {
                    ActivitySource? created = null;
                    try
                    {
                        var racingSource = new ActivitySource(name);
                        created = racingSource;
                        constructed.TrySetResult(racingSource);
                    }
                    catch (Exception ex)
                    {
                        constructed.TrySetException(ex);
                    }

                    // Worker-owned cleanup: the test's finally always sets the cleanup signal,
                    // so this handshake cannot strand the worker and never fires before the test
                    // body is finished with the source. The worker disposes the source it created
                    // even if it completes after both drain waits expired — the test's finally
                    // alone could miss a late assignment, leaving a globally registered source
                    // holding the disposed listener. The gates are disposed here too, keeping
                    // them alive for this late path.
                    await cleanupSignal.Task;
                    created?.Dispose();
                    insideShouldListenTo.Dispose();
                    releaseConstruction.Dispose();
                });

                // Wait until the constructor is paused inside ShouldListenTo.
                Assert.True(insideShouldListenTo.Wait(TimeSpan.FromSeconds(5)),
                    "The racing source's constructor did not reach the gated ShouldListenTo.");

                // Dispose while the constructor is paused: DetachListener removes the listener from
                // the process-wide list and sweeps existing sources; this source has not attached yet.
                listener.Dispose();
                releaseConstruction.Set();

                // The constructor resumes over its pinned listener-array snapshot; the raced
                // attachment's fate is version-pinned: .NET 10 leaves the disposed listener
                // attached (v10.0.11 ActivitySource.cs:62-73 — no post-seed sweep), while
                // .NET 11's constructor sweeps disposed listeners back off its own list after
                // seeding (v11.0.0 ActivitySource.cs:83-93, IsDisposed pre-published at
                // v11.0.0 ActivityListener.cs:97-100), sealing the race.
                var source = await constructed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(Volatile.Read(ref gateTimedOut) == 0,
                    "The gated ShouldListenTo wait expired, so construction was released without proving the disposal-while-paused ordering.");
                if (RuntimeBehaviorProbe.SealsDisposalRegistrationRace)
                {
                    Assert.False(source.HasListeners()); // the disposed listener was swept off the source's list
                    var sealedActivity = source.StartActivity("RacingOperation");
                    Assert.Null(sealedActivity); // no matching listener remains for this test's distinct name
                    sealedActivity?.Stop();
                    Assert.Empty(stopped); // the disposed listener captured nothing
                }
                else
                {
                    Assert.True(source.HasListeners());

                    // The disposed listener is still attached to this source, so an emission reaches it.
                    var activity = source.StartActivity("RacingOperation");
                    Assert.NotNull(activity);
                    activity!.Stop();

                    Assert.Single(stopped);
                }
            }
            finally
            {
                // Release the gate and detach the listener on every path, then hand cleanup to the
                // worker and drain it best-effort: no stranded worker, no gate listener left
                // registered on a failure, and the worker disposes the source even if it completes
                // after this drain expires.
                releaseConstruction.Set();
                listener.Dispose();
                cleanupSignal.TrySetResult();
                try
                {
                    await worker.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception)
                {
                    // Best-effort drain: the body only awaited the worker's creation phase, so a
                    // cleanup-only fault or a drain timeout can occur after the body has passed
                    // and is swallowed here rather than re-thrown. The worker's own cleanup path
                    // still disposes the source and the gates when it completes, even if that is
                    // after this drain has expired.
                }
            }
        }

        [Fact]
        public async Task CollectorRace_SourceConstructedDuringDisposal_DisposedCollectorStopsSamplingAndCapturing()
        {
            // Deterministic collector-level registration race (api-decision.md §5), using the
            // same pinned-window technique as the mechanism test above: an EARLIER listener's
            // ShouldListenTo pauses the racing source's constructor inside the listener-seeding
            // enumeration, before the constructor reaches the collector's listener. The
            // constructor pins the global listener array it read at the start (copy-on-write,
            // ActivitySource.cs:502-508) and the source is already in the active-source list
            // (ActivitySource.cs:60), so disposing the collector during the pause publishes the
            // disposed flag, removes its listener globally and sweeps existing sources. When the
            // constructor resumes over its pinned snapshot, the collector's ShouldListenTo sees
            // the disposed flag and returns false, so the disposed listener never attaches and the
            // collector stops sampling and capturing new activities on BOTH .NET 10 and .NET 11.
            const string name = "SMALT.Tests.CollectorLifetime.Race.Collector";

            // The gates are disposed by the worker's cleanup path, not at test-method end: a
            // worker completing after the drains expired must still be able to Set/Wait them
            // (a disposed gate throws inside the constructor, leaking the already-registered source).
            var insideShouldListenTo = new ManualResetEventSlim(false);
            var releaseConstruction = new ManualResetEventSlim(false);
            var gateTimedOut = 0;

            // Registered BEFORE the collector so the constructor reaches this gate before the
            // collector's listener. Every other name returns false immediately, so parallel
            // tests' source constructions are never gated; the gate listener never attaches.
            var earlierListener = new ActivityListener
            {
                ShouldListenTo = s =>
                {
                    if (s.Name != name)
                    {
                        return false;
                    }

                    // A wait expiry is recorded and asserted by the test body so it fails the
                    // probe explicitly rather than silently releasing construction. It is not
                    // thrown here — a throw would escape the constructor after the source joined
                    // the global active-source list (ActivitySource.cs:60), leaking a source no
                    // one holds a reference to.
                    insideShouldListenTo.Set();
                    if (!releaseConstruction.Wait(TimeSpan.FromSeconds(5)))
                    {
                        Interlocked.Exchange(ref gateTimedOut, 1);
                    }
                    return false;
                }
            };

            TestTelemetryCollector? telemetry = null;
            var constructed = new TaskCompletionSource<ActivitySource>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = Task.CompletedTask;
            try
            {
                ActivitySource.AddActivityListener(earlierListener);
                telemetry = TestTelemetryCollector.Create(options =>
                    options.ListenToActivitySource(name));

                worker = Task.Run(async () =>
                {
                    ActivitySource? created = null;
                    try
                    {
                        var racingSource = new ActivitySource(name);
                        created = racingSource;
                        constructed.TrySetResult(racingSource);
                    }
                    catch (Exception ex)
                    {
                        constructed.TrySetException(ex);
                    }

                    // Worker-owned cleanup: the test's finally always sets the cleanup signal,
                    // so this handshake cannot strand the worker and never fires before the test
                    // body is finished with the source. The worker disposes the source it created
                    // even if it completes after both drain waits expired — the test's finally
                    // alone could miss a late assignment, leaving a globally registered source
                    // holding the disposed collector listener. The gates are disposed here too,
                    // keeping them alive for this late path.
                    await cleanupSignal.Task;
                    created?.Dispose();
                    insideShouldListenTo.Dispose();
                    releaseConstruction.Dispose();
                });

                // Wait until the constructor is paused inside the earlier listener's ShouldListenTo.
                Assert.True(insideShouldListenTo.Wait(TimeSpan.FromSeconds(5)),
                    "The racing source's constructor did not reach the gated ShouldListenTo.");

                // Dispose while construction is paused: the collector publishes its disposed flag,
                // removes its listener globally and sweeps existing sources; the constructor's
                // pinned snapshot still contains the collector's listener.
                telemetry.Dispose();

                // Release the gate: the constructor resumes over its pinned snapshot, invokes the
                // collector's ShouldListenTo (which returns false once disposed), and never
                // attaches the disposed listener on either runtime.
                releaseConstruction.Set();
                var source = await constructed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(Volatile.Read(ref gateTimedOut) == 0,
                    "The gated ShouldListenTo wait expired, so construction was released without proving the disposal-while-paused ordering.");

                Assert.False(source.HasListeners());

                var w3cParentId = $"00-{ActivityTraceId.CreateRandom()}-{ActivitySpanId.CreateRandom()}-00";
                for (var i = 0; i < 100; i++)
                {
                    var activity = source.StartActivity($"RacingOperation-{i}");
                    Assert.Null(activity);
                }

                Assert.Null(source.StartActivity("RacingW3CParent", ActivityKind.Internal, w3cParentId));
                Assert.Null(source.StartActivity("RacingHierarchicalParent", ActivityKind.Internal, "1.2"));
                Assert.Empty(telemetry.Activities);
            }
            finally
            {
                // Release the gate and detach both listeners on every path, then hand cleanup to
                // the worker and drain it best-effort: no stranded worker, no gate listener left
                // registered, and the worker disposes the source even if it completes after this
                // drain expires.
                releaseConstruction.Set();
                telemetry?.Dispose();
                earlierListener.Dispose();
                cleanupSignal.TrySetResult();
                try
                {
                    await worker.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception)
                {
                    // Best-effort drain: the body only awaited the worker's creation phase, so a
                    // cleanup-only fault or a drain timeout can occur after the body has passed
                    // and is swallowed here rather than re-thrown. The worker's own cleanup path
                    // still disposes the source and the gates when it completes, even if that is
                    // after this drain has expired.
                }
            }
        }

        [Trait("RuntimeScope", "VersionPinned")]
        [Fact]
        public async Task CollectorRace_StaleDisposedListenerAttachedOnSource_StopsSamplingAndCapturingAfterDisposal()
        {
            // Deterministic pin of the narrower mid-construction window (api-decision.md §5):
            // SMALT's ShouldListenTo ALREADY returned true while the collector was active, and
            // Dispose() ran before ActivitySource.AddListener(listener) executed. On .NET 10 the
            // runtime has no post-seed sweep, so the racing source genuinely retains a stale
            // reference to the disposed ActivityListener (HasListeners() is true on .NET 10 and
            // false on .NET 11 — the version-pinned observation that proves the stale attachment
            // was actually produced on .NET 10). Even with that stale attachment present, SMALT's
            // disposed collector returns ActivitySamplingResult.None from Sample and
            // SampleUsingParentId and captures zero of 100 post-disposal emissions on BOTH
            // runtimes.
            const string name = "SMALT.Tests.CollectorLifetime.Race.StaleAttachment";

            var afterShouldListenToTrue = new ManualResetEventSlim(false);
            var releaseAddListener = new ManualResetEventSlim(false);
            var gateTimedOut = 0;

            TestTelemetryCollector? telemetry = null;
            var constructed = new TaskCompletionSource<ActivitySource>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = Task.CompletedTask;
            try
            {
                telemetry = TestTelemetryCollector.Create(options =>
                    options.ListenToActivitySource(name));

                var listener = GetActivityListener(telemetry);
                Assert.NotNull(listener);
                var originalShouldListenTo = listener!.ShouldListenTo;
                Assert.NotNull(originalShouldListenTo);

                // Wrap the listener's public ShouldListenTo delegate to pause AFTER SMALT's
                // ShouldListenTo has already returned true (while active) and BEFORE
                // ActivitySource invokes AddListener(listener).
                listener.ShouldListenTo = s =>
                {
                    var match = originalShouldListenTo!(s);
                    if (match && s.Name == name)
                    {
                        afterShouldListenToTrue.Set();
                        if (!releaseAddListener.Wait(TimeSpan.FromSeconds(5)))
                        {
                            Interlocked.Exchange(ref gateTimedOut, 1);
                        }
                    }

                    return match;
                };

                worker = Task.Run(async () =>
                {
                    ActivitySource? created = null;
                    try
                    {
                        var racingSource = new ActivitySource(name);
                        created = racingSource;
                        constructed.TrySetResult(racingSource);
                    }
                    catch (Exception ex)
                    {
                        constructed.TrySetException(ex);
                    }

                    await cleanupSignal.Task;
                    created?.Dispose();
                    afterShouldListenToTrue.Dispose();
                    releaseAddListener.Dispose();
                });

                Assert.True(afterShouldListenToTrue.Wait(TimeSpan.FromSeconds(5)),
                    "The racing source's constructor did not reach the post-ShouldListenTo window.");

                // Dispose after ShouldListenTo already returned true, before AddListener runs.
                telemetry.Dispose();
                releaseAddListener.Set();

                var source = await constructed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(Volatile.Read(ref gateTimedOut) == 0,
                    "The post-ShouldListenTo wait expired, so the stale-attachment window was not proven.");

                // Version-pinned proof that .NET 10 genuinely left the stale disposed listener
                // attached on the source, while .NET 11 swept it off.
                Assert.Equal(!RuntimeBehaviorProbe.SealsDisposalRegistrationRace, source.HasListeners());

                // Portable SMALT guarantee: even with the stale listener attached on .NET 10,
                // sampling and capture have stopped across all start shapes.
                var w3cParentId = $"00-{ActivityTraceId.CreateRandom()}-{ActivitySpanId.CreateRandom()}-00";
                for (var i = 0; i < 100; i++)
                {
                    var activity = source.StartActivity($"AfterDisposal-{i}");
                    Assert.Null(activity);
                }

                Assert.Null(source.StartActivity("AfterDisposalW3C", ActivityKind.Internal, w3cParentId));
                Assert.Null(source.StartActivity("AfterDisposalHierarchical", ActivityKind.Internal, "1.2"));
                Assert.Null(source.CreateActivity("AfterDisposalCreate", ActivityKind.Internal));
                Assert.Empty(telemetry.Activities);
            }
            finally
            {
                releaseAddListener.Set();
                telemetry?.Dispose();
                cleanupSignal.TrySetResult();
                try
                {
                    await worker.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception)
                {
                    // Best-effort drain; worker-owned cleanup disposes the source and gates.
                }
            }
        }

        [Fact]
        public async Task CollectorRace_StaleDisposedListenerWithAnotherActiveListener_DoesNotUpgradeSamplingOrCaptureAfterDisposal()
        {
            // Deterministic pin of the stale-attachment window when ANOTHER active listener also
            // listens to the same racing ActivitySource (api-decision.md §5). On .NET 10, the
            // racing source retains BOTH the stale disposed collector listener and the live other
            // listener; when the other listener samples PropagationData, every post-disposal
            // StartActivity creates an activity and its Stop dispatches ActivityStopped to the
            // stale disposed collector listener as well. Proves on BOTH .NET 10 and .NET 11 that:
            //  1. The disposed collector returns None (never upgrades PropagationData to AllData,
            //     so IsAllDataRequested stays false);
            //  2. The disposed collector captures zero of the post-disposal activities (its buffer
            //     does not grow); and
            //  3. Records captured before disposal remain intact and readable.
            const string racingName = "SMALT.Tests.CollectorLifetime.Race.StaleWithOtherListener";
            const string preDisposalName = "SMALT.Tests.CollectorLifetime.Race.StaleWithOtherListener.PreDisposal";

            var afterShouldListenToTrue = new ManualResetEventSlim(false);
            var releaseAddListener = new ManualResetEventSlim(false);
            var gateTimedOut = 0;
            var otherStoppedCount = 0;

            var otherListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == racingName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.PropagationData,
                SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.PropagationData,
                ActivityStopped = a =>
                {
                    if (a.Source.Name == racingName)
                    {
                        Interlocked.Increment(ref otherStoppedCount);
                    }
                }
            };

            TestTelemetryCollector? telemetry = null;
            var constructed = new TaskCompletionSource<ActivitySource>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cleanupSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = Task.CompletedTask;
            Activity? incoming = Activity.Current;
            try
            {
                ActivitySource.AddActivityListener(otherListener);
                telemetry = TestTelemetryCollector.Create(options => options
                    .ListenToActivitySource(preDisposalName)
                    .ListenToActivitySource(racingName));

                // Capture one pre-disposal record so we also prove disposal keeps existing records
                // while rejecting all post-disposal emissions.
                using (var preDisposalSource = new ActivitySource(preDisposalName))
                {
                    var pre = preDisposalSource.StartActivity("BeforeDisposal");
                    Assert.NotNull(pre);
                    pre!.Stop();
                }

                Assert.Single(telemetry.Activities);

                var listener = GetActivityListener(telemetry);
                Assert.NotNull(listener);
                var originalShouldListenTo = listener!.ShouldListenTo;
                Assert.NotNull(originalShouldListenTo);

                listener.ShouldListenTo = s =>
                {
                    var match = originalShouldListenTo!(s);
                    if (match && s.Name == racingName)
                    {
                        afterShouldListenToTrue.Set();
                        if (!releaseAddListener.Wait(TimeSpan.FromSeconds(5)))
                        {
                            Interlocked.Exchange(ref gateTimedOut, 1);
                        }
                    }

                    return match;
                };

                worker = Task.Run(async () =>
                {
                    ActivitySource? created = null;
                    try
                    {
                        var racingSource = new ActivitySource(racingName);
                        created = racingSource;
                        constructed.TrySetResult(racingSource);
                    }
                    catch (Exception ex)
                    {
                        constructed.TrySetException(ex);
                    }

                    await cleanupSignal.Task;
                    created?.Dispose();
                    afterShouldListenToTrue.Dispose();
                    releaseAddListener.Dispose();
                });

                Assert.True(afterShouldListenToTrue.Wait(TimeSpan.FromSeconds(5)),
                    "The racing source's constructor did not reach the post-ShouldListenTo window.");

                telemetry.Dispose();
                releaseAddListener.Set();

                var source = await constructed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(Volatile.Read(ref gateTimedOut) == 0,
                    "The post-ShouldListenTo wait expired, so the stale-attachment window was not proven.");

                Assert.True(source.HasListeners());

                for (var i = 0; i < 100; i++)
                {
                    var activity = source.StartActivity($"AfterDisposal-{i}");
                    Assert.NotNull(activity);
                    // PropagationData from otherListener must not be upgraded to AllData by the
                    // disposed collector.
                    Assert.False(activity!.IsAllDataRequested);
                    activity.Stop();
                }

                var w3cParentId = $"00-{ActivityTraceId.CreateRandom()}-{ActivitySpanId.CreateRandom()}-00";
                var w3cActivity = source.StartActivity("AfterDisposalW3C", ActivityKind.Internal, w3cParentId);
                Assert.NotNull(w3cActivity);
                Assert.False(w3cActivity!.IsAllDataRequested);
                w3cActivity.Stop();

                var hierarchicalActivity = source.StartActivity("AfterDisposalHierarchical", ActivityKind.Internal, "1.2");
                Assert.NotNull(hierarchicalActivity);
                Assert.False(hierarchicalActivity!.IsAllDataRequested);
                hierarchicalActivity.Stop();

                Assert.Equal(102, Volatile.Read(ref otherStoppedCount));

                // Only the pre-disposal record is present; zero of the 102 post-disposal
                // activities were captured by the disposed collector.
                var kept = Assert.Single(telemetry.Activities);
                Assert.Equal("BeforeDisposal", kept.OperationName);
                Assert.Equal(preDisposalName, kept.SourceName);
            }
            finally
            {
                Activity.Current = incoming;
                releaseAddListener.Set();
                telemetry?.Dispose();
                otherListener.Dispose();
                cleanupSignal.TrySetResult();
                try
                {
                    await worker.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (Exception)
                {
                    // Best-effort drain; worker-owned cleanup disposes the source and gates.
                }
            }
        }

        // ---- §4 / §5 / acceptance 4: unfinished activities and disposal --------------------

        [Fact]
        public void UnfinishedActivity_AtDisposal_IsNotCaptured()
        {
            const string name = "SMALT.Tests.CollectorLifetime.Unfinished";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var activity = source.StartActivity("NeverStopped");
            Assert.NotNull(activity);
            Assert.Empty(telemetry.Activities); // unfinished: no stop-driven snapshot

            telemetry.Dispose();

            // Disposal does not force completion; the unfinished activity is still not captured.
            Assert.Empty(telemetry.Activities);
            Assert.False(activity!.IsStopped);
        }

        [Fact]
        public void Disposal_StopsNewCapture_ButKeepsCapturedRecords()
        {
            const string name = "SMALT.Tests.CollectorLifetime.Disposal";

            var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var first = source.StartActivity("BeforeDisposal");
            Assert.NotNull(first);
            first!.Stop();
            Assert.Single(telemetry.Activities);

            telemetry.Dispose();

            // After disposal the listener is removed from the source, so a new emission is
            // unobserved and returns null.
            var second = source.StartActivity("AfterDisposal");
            Assert.Null(second);

            // Records already captured remain readable; disposal does not clear them.
            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("BeforeDisposal", record.OperationName);
        }

        [Fact]
        public void DoubleDispose_IsNoOp_AndRecordsRemainReadable()
        {
            const string name = "SMALT.Tests.CollectorLifetime.DoubleDispose";

            var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var activity = source.StartActivity("Captured");
            Assert.NotNull(activity);
            activity!.Stop();

            telemetry.Dispose();
            telemetry.Dispose(); // second disposal is a no-op

            Assert.Single(telemetry.Activities);
        }

        // ---- §3 / acceptance 5: AllData with a controlled parent ---------------------------

        [Trait("RuntimeScope", "VersionPinned")]
        [Fact]
        public void AllData_NoAmbientParent_RecordedFalse_AndFlagsUnchanged()
        {
            const string name = "SMALT.Tests.CollectorLifetime.AllData.NoAmbient";

            Activity? incoming = Activity.Current;
            Activity.Current = null; // control the parent: no ambient current activity
            try
            {
                using var telemetry = TestTelemetryCollector.Create(options =>
                    options.ListenToActivitySource(name));
                using var source = new ActivitySource(name);

                var activity = source.StartActivity("Root");
                Assert.NotNull(activity);
                Assert.Equal(default, activity!.ParentSpanId); // root
                Assert.True(activity.IsAllDataRequested);      // AllData requests full data
                Assert.False(activity.Recorded);               // AllData does not set Recorded
                // The collector's AllData contributes no Recorded bit — the portable guarantee,
                // asserted independently of the other trace flags. The full flag byte is a
                // runtime observation: .NET 10 leaves it None, while .NET 11's own root-ID
                // generation stamps RandomTraceId on the runtime-generated trace id
                // (v11.0.0 Activity.cs:1299-1304) — the collector never sets that bit either.
                Assert.Equal(ActivityTraceFlags.None, activity.ActivityTraceFlags & ActivityTraceFlags.Recorded);
                var expectedRootFlags = RuntimeBehaviorProbe.SetsRandomTraceIdFlag
                    ? RuntimeBehaviorProbe.RandomTraceIdFlag
                    : ActivityTraceFlags.None;
                Assert.Equal(expectedRootFlags, activity.ActivityTraceFlags);

                activity.Stop();
                Assert.Single(telemetry.Activities);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        [Fact]
        public void AllData_ExplicitParentContextWithRecordedUnset_RecordedFalse_AndFlagsUnchanged()
        {
            const string name = "SMALT.Tests.CollectorLifetime.AllData ExplicitContext";

            Activity? incoming = Activity.Current;
            Activity.Current = null;
            try
            {
                using var telemetry = TestTelemetryCollector.Create(options =>
                    options.ListenToActivitySource(name));
                using var source = new ActivitySource(name);

                // Explicit parent context with the Recorded bit unset.
                var parentContext = new ActivityContext(
                    ActivityTraceId.CreateRandom(),
                    ActivitySpanId.CreateRandom(),
                    ActivityTraceFlags.None);

                var activity = source.StartActivity("Child", ActivityKind.Internal, parentContext);
                Assert.NotNull(activity);
                Assert.True(activity!.IsAllDataRequested);
                Assert.False(activity.Recorded);
                Assert.Equal(ActivityTraceFlags.None, activity.ActivityTraceFlags);
                Assert.Equal(parentContext.SpanId, activity.ParentSpanId);

                activity.Stop();
                Assert.Single(telemetry.Activities);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        [Fact]
        public void AllData_ChildOfLiveAmbientParentCarryingRecorded_InheritsBit_NotAssertedFalse()
        {
            const string name = "SMALT.Tests.CollectorLifetime.AllData.AmbientRecorded";

            Activity? incoming = Activity.Current;
            try
            {
                using var telemetry = TestTelemetryCollector.Create(options =>
                    options.ListenToActivitySource(name));
                using var source = new ActivitySource(name);

                // The collector alone listens to this source and returns AllData (no Recorded).
                // The caller sets the Recorded bit on the parent before Start; the child of that
                // live ambient parent inherits the bit, so Recorded must NOT be asserted false.
                var parent = source.CreateActivity("Parent", ActivityKind.Internal);
                Assert.NotNull(parent);
                parent!.ActivityTraceFlags = ActivityTraceFlags.Recorded;
                parent.Start();
                Assert.True(parent.Recorded);
                Assert.Same(parent, Activity.Current);

                var child = source.StartActivity("Child"); // parentless -> live ambient parent
                Assert.NotNull(child);
                Assert.Same(parent, child!.Parent);
                Assert.True(child.IsAllDataRequested);
                Assert.True(child.Recorded); // inherited from the parent, not set by the collector

                child.Stop();
                parent.Stop();
                Assert.Equal(2, telemetry.Activities.Count);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- §3 / acceptance 6: parent-ID handoff ------------------------------------------

        [Fact]
        public void W3CParentIdStart_IsCaptured_WithParentSpanId_AndRecordedFalse()
        {
            const string name = "SMALT.Tests.CollectorLifetime.ParentId.W3C";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var traceId = ActivityTraceId.CreateRandom();
            var spanId = ActivitySpanId.CreateRandom();
            var parentId = "00-" + traceId + "-" + spanId + "-00"; // flags 00: Recorded unset

            var activity = source.StartActivity("W3CParentIdChild", ActivityKind.Internal, parentId);
            Assert.NotNull(activity);
            Assert.Equal(spanId, activity!.ParentSpanId);
            Assert.False(activity.HasRemoteParent); // a parent-id start is not treated as remote
            Assert.False(activity.Recorded);        // parent flags 00 + collector AllData
            Assert.True(activity.IsAllDataRequested);

            activity.Stop();
            Assert.Single(telemetry.Activities);
        }

        [Fact]
        public void W3CParentIdStart_WithRecordedFlagInParentId_AllDataClearsBit_RecordedFalse()
        {
            const string name = "SMALT.Tests.CollectorLifetime.ParentId.W3CRecordedFlag";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var traceId = ActivityTraceId.CreateRandom();
            var spanId = ActivitySpanId.CreateRandom();
            var parentId = "00-" + traceId + "-" + spanId + "-01"; // flags 01: Recorded set in the string

            var activity = source.StartActivity("W3CRecordedFlagChild", ActivityKind.Internal, parentId);
            Assert.NotNull(activity);
            Assert.Equal(spanId, activity!.ParentSpanId);
            Assert.False(activity.HasRemoteParent);
            // The runtime parses the W3C string into a parent context and Activity.Create clears
            // the Recorded bit for an AllData result (Activity.cs:1233-1244), so the bit in the
            // string does NOT propagate — unlike a child of a live ambient parent carrying the
            // bit, which copies the parent's flags at Start (the ambient case is covered above).
            Assert.False(activity.Recorded);
            Assert.Equal(ActivityTraceFlags.None, activity.ActivityTraceFlags);
            Assert.True(activity.IsAllDataRequested);

            activity.Stop();
            Assert.Single(telemetry.Activities);
        }

        [Fact]
        public void HierarchicalParentIdStart_IsCaptured_WithSampleUsingParentId()
        {
            const string name = "SMALT.Tests.CollectorLifetime.ParentId.Hierarchical";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            // "1.2" is a hierarchical (non-W3C) parent id. With SampleUsingParentId set to
            // AllData (the M1-01 decision), the collector captures it instead of returning null.
            var activity = source.StartActivity("HierarchicalChild", ActivityKind.Internal, "1.2");
            Assert.NotNull(activity);
            Assert.Equal("1.2", activity!.ParentId);
            Assert.False(activity.HasRemoteParent);
            Assert.True(activity.IsAllDataRequested);

            activity.Stop();
            Assert.Single(telemetry.Activities);
        }

        [Fact]
        public void HierarchicalParentIdStart_WithCollectorSampleOnlyConfig_ReturnsNull()
        {
            // Baseline for the parent-ID decision: with the collector's pre-decision sampling
            // configuration (Sample = AllData, SampleUsingParentId left null), a hierarchical
            // parent-id start has no applicable sampling path and returns null. This mirrors the
            // collector's exact AllData choice on a raw listener so the baseline is self-contained.
            const string name = "SMALT.Tests.CollectorLifetime.ParentId.SampleOnlyBaseline";

            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                // SampleUsingParentId deliberately left null.
            };
            ActivitySource.AddActivityListener(listener);

            using var source = new ActivitySource(name);
            var activity = source.StartActivity("HierarchicalChild", ActivityKind.Internal, "1.2");
            Assert.Null(activity);
        }

        [Fact]
        public void W3CParentIdStart_WithCollectorSampleOnlyConfig_CapturedViaSampleFallback()
        {
            // The other half of the parent-ID baseline: with the collector's pre-decision
            // sampling configuration (Sample = AllData, SampleUsingParentId left null), a W3C
            // parent-id start IS covered, because the runtime falls back to Sample for a W3C
            // resolved id format. Together with the hierarchical null baseline above, this is
            // the evidence for the decision to also set SampleUsingParentId.
            const string name = "SMALT.Tests.CollectorLifetime.ParentId.SampleOnlyW3CFallback";

            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                // SampleUsingParentId deliberately left null.
            };
            ActivitySource.AddActivityListener(listener);

            using var source = new ActivitySource(name);
            var traceId = ActivityTraceId.CreateRandom();
            var spanId = ActivitySpanId.CreateRandom();
            var parentId = "00-" + traceId + "-" + spanId + "-00";

            var activity = source.StartActivity("W3CFallbackChild", ActivityKind.Internal, parentId);
            Assert.NotNull(activity);
            Assert.Equal(spanId, activity!.ParentSpanId);
            Assert.False(activity.Recorded);
            activity.Stop();
        }

        // ---- §6 / acceptance 7: first visibility of a completed activity -------------------

        [Fact]
        public void CompletedActivity_FirstVisibleAtStop_Synchronously()
        {
            const string name = "SMALT.Tests.CollectorLifetime.Visibility";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var activity = source.StartActivity("ProcessOrder");
            Assert.NotNull(activity);

            // While the activity is running it is not yet visible to the consumer.
            Assert.Empty(telemetry.Activities);
            activity!.SetTag("order.id", 42);
            activity.AddEvent(new ActivityEvent("order.validated"));
            Assert.Empty(telemetry.Activities);

            // Stop dispatches ActivityStopped synchronously before it returns, so the record is
            // visible immediately after Stop, on the same thread, with no extra synchronisation.
            activity.Stop();

            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("ProcessOrder", record.OperationName);
            Assert.Equal(42, record.Tags["order.id"]);
        }

        [Fact]
        public async Task AwaitedWorkThatStopsActivity_VisibleAfterAwait()
        {
            const string name = "SMALT.Tests.CollectorLifetime.Visibility.Await";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            try
            {
                var activity = source.StartActivity("AwaitedOperation");
                Assert.NotNull(activity);
                Assert.Empty(telemetry.Activities);

                // The awaited work stops the activity on its own thread. Stop notifies the source
                // synchronously before the task completes, and task completion makes the body's
                // effects visible to the awaiter.
                await Task.Run(() => activity!.Stop());

                // Visible after the await with no extra synchronisation.
                Assert.Single(telemetry.Activities);
                Assert.True(activity!.IsStopped);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }
    }
}