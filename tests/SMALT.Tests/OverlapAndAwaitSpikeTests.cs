using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Xunit;

namespace SMALT.Tests
{
    /// <summary>
    /// Spike: overlapping <see cref="ActivityListener"/> registrations and awaited-operation
    /// behaviour on .NET 10 — what two listeners see when their source names overlap or
    /// differ, and what an awaited operation guarantees about activity lifetime, ambient
    /// state and callback timing. Each test is a self-contained probe using raw
    /// <see cref="ActivitySource"/>/<see cref="ActivityListener"/> (no SMALT types) and a
    /// distinct source name, because the listener list is process-wide and other tests in
    /// this assembly register listeners in parallel; the shared name used by the two
    /// overlapping listeners is unique to this file and is shared deliberately, within the
    /// overlap probes only.
    /// </summary>
    public class OverlapAndAwaitSpikeTests
    {
        [Fact]
        public void TwoListenersOnSameSource_BothReceiveFullSequence_InRegistrationOrder_WithSameActivityInstance()
        {
            const string sourceName = "SMALT.Tests.OverlapAndAwait.SharedSource";
            var sequence = new List<string>();
            var startedFirst = new List<Activity>();
            var startedSecond = new List<Activity>();
            var stoppedFirst = new List<Activity>();
            var stoppedSecond = new List<Activity>();
            using var first = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample(A)");
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStarted = a =>
                {
                    sequence.Add("ActivityStarted(A)");
                    startedFirst.Add(a);
                },
                ActivityStopped = a =>
                {
                    sequence.Add("ActivityStopped(A)");
                    stoppedFirst.Add(a);
                }
            };
            using var second = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample(B)");
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStarted = a =>
                {
                    sequence.Add("ActivityStarted(B)");
                    startedSecond.Add(a);
                },
                ActivityStopped = a =>
                {
                    sequence.Add("ActivityStopped(B)");
                    stoppedSecond.Add(a);
                }
            };

            ActivitySource.AddActivityListener(first); // registered first
            ActivitySource.AddActivityListener(second); // registered second
            using var source = new ActivitySource(sourceName);

            var activity = source.StartActivity("SharedSourceOperation");
            activity?.Stop();

            Assert.NotNull(activity);
            // Both listeners received the full callback sequence, dispatched in registration
            // order (A was registered before B), synchronously on the emitting thread.
            Assert.Equal(
                new[]
                {
                    "Sample(A)",
                    "Sample(B)",
                    "ActivityStarted(A)",
                    "ActivityStarted(B)",
                    "ActivityStopped(A)",
                    "ActivityStopped(B)"
                },
                sequence);
            // The same live Activity instance reached every callback of both listeners.
            Assert.Same(activity, Assert.Single(startedFirst));
            Assert.Same(activity, Assert.Single(startedSecond));
            Assert.Same(activity, Assert.Single(stoppedFirst));
            Assert.Same(activity, Assert.Single(stoppedSecond));

            // The references both listeners hold are the same mutable object: a mutation after
            // stop is visible through the second listener's held reference (nothing is copied
            // at stop — see the copy-at-stop spike).
            activity.SetTag("late.tag", "late");
            Assert.Contains(
                Assert.Single(stoppedSecond).TagObjects,
                t => t.Key == "late.tag" && t.Value is string s && s == "late");
        }

        [Fact]
        public void TwoListenersOnSameSource_SampleResultsCombined_ByHighestValue()
        {
            const string sourceName = "SMALT.Tests.OverlapAndAwait.SharedSourceSampling";
            var sequence = new List<string>();
            var recordedAtStop = new List<bool>();
            using var first = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample(A)");
                    return ActivitySamplingResult.AllData;
                },
                ActivityStopped = a =>
                {
                    sequence.Add("ActivityStopped(A)");
                    recordedAtStop.Add(a.Recorded);
                }
            };
            using var second = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample(B)");
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStopped = _ => sequence.Add("ActivityStopped(B)")
            };

            ActivitySource.AddActivityListener(first);
            ActivitySource.AddActivityListener(second);
            using var source = new ActivitySource(sourceName);

            var activity = source.StartActivity("CombinedSamplingOperation");
            Assert.NotNull(activity);
            activity.Stop();

            // Both sample callbacks ran (registration order); the combined result is the
            // highest value returned, so the activity was created and recorded.
            Assert.Equal(
                new[] { "Sample(A)", "Sample(B)", "ActivityStopped(A)", "ActivityStopped(B)" },
                sequence);
            Assert.Equal(new[] { true }, recordedAtStop);
        }

        [Fact]
        public void ListenerOnDistinctSource_ReceivesNoCallbacksForOtherSourceEmissions()
        {
            const string sharedSourceName = "SMALT.Tests.OverlapAndAwait.DistinctProbes.Shared";
            const string distinctSourceName = "SMALT.Tests.OverlapAndAwait.DistinctProbes.Distinct";
            var sharedSequence = new List<string>();
            var distinctSequence = new List<string>();
            var sharedStopped = new List<Activity>();
            var distinctStopped = new List<Activity>();
            using var sharedListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sharedSourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sharedSequence.Add("Sample(" + options.Name + ")");
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStarted = _ => sharedSequence.Add("ActivityStarted"),
                ActivityStopped = a =>
                {
                    sharedSequence.Add("ActivityStopped");
                    sharedStopped.Add(a);
                }
            };
            using var distinctListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == distinctSourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    distinctSequence.Add("Sample(" + options.Name + ")");
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStarted = _ => distinctSequence.Add("ActivityStarted"),
                ActivityStopped = a =>
                {
                    distinctSequence.Add("ActivityStopped");
                    distinctStopped.Add(a);
                }
            };

            ActivitySource.AddActivityListener(sharedListener);
            ActivitySource.AddActivityListener(distinctListener);
            using var sharedSource = new ActivitySource(sharedSourceName);
            using var distinctSource = new ActivitySource(distinctSourceName);

            // An emission from the shared source reaches only the listener that opted into it.
            var sharedActivity = sharedSource.StartActivity("SharedOperation");
            sharedActivity?.Stop();

            Assert.NotNull(sharedActivity);
            Assert.Equal(new[] { "Sample(SharedOperation)", "ActivityStarted", "ActivityStopped" }, sharedSequence);
            Assert.Same(sharedActivity, Assert.Single(sharedStopped));
            // The distinct-name listener received nothing for the other source's emission.
            Assert.Empty(distinctSequence);
            Assert.Empty(distinctStopped);

            // Control: the same distinct-name listener captures its own source's emissions,
            // so the isolation is by name, not by a broken registration.
            var distinctActivity = distinctSource.StartActivity("DistinctOperation");
            distinctActivity?.Stop();

            Assert.NotNull(distinctActivity);
            Assert.Equal(new[] { "Sample(DistinctOperation)", "ActivityStarted", "ActivityStopped" }, distinctSequence);
            Assert.Same(distinctActivity, Assert.Single(distinctStopped));
            // The shared listener was not reached by the distinct source's emission.
            Assert.Equal(new[] { "Sample(SharedOperation)", "ActivityStarted", "ActivityStopped" }, sharedSequence);
        }

        [Fact]
        public async Task AmbientActivity_FlowsAcrossAwait_AndChildStartedAfterAwaitIsParentedToIt()
        {
            const string sourceName = "SMALT.Tests.OverlapAndAwait.AmbientAcrossAwait";
            var sequence = new List<string>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample(" + options.Name + ")");
                    return ActivitySamplingResult.AllData;
                },
                ActivityStarted = _ => sequence.Add("ActivityStarted"),
                ActivityStopped = _ => sequence.Add("ActivityStopped")
            };

            ActivitySource.AddActivityListener(listener);
            using var source = new ActivitySource(sourceName);

            var parent = source.StartActivity("ParentOperation");
            Assert.NotNull(parent);

            // The ambient activity flows across the await (Activity.Current is AsyncLocal-based).
            await Task.Yield();
            Assert.Same(parent, Activity.Current);

            // The ambient activity is also visible inside the awaited work.
            Activity? seenInTask = null;
            await Task.Run(() => seenInTask = Activity.Current);
            Assert.Same(parent, seenInTask);

            // A child started after the await is parented to the ambient activity.
            var child = source.StartActivity("ChildOperation");
            Assert.NotNull(child);
            Assert.Same(parent, child.Parent);

            child.Stop();
            parent.Stop();

            Assert.Equal(
                new[]
                {
                    "Sample(ParentOperation)",
                    "ActivityStarted",
                    "Sample(ChildOperation)",
                    "ActivityStarted",
                    "ActivityStopped",
                    "ActivityStopped"
                },
                sequence);
        }

        [Fact]
        public async Task AwaitedTaskCompletion_DoesNotStopCurrentActivity_AndStopCallbackDoesNotFire()
        {
            const string sourceName = "SMALT.Tests.OverlapAndAwait.TaskCompletion";
            var sequence = new List<string>();
            var stopped = new List<Activity>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample(" + options.Name + ")");
                    return ActivitySamplingResult.AllData;
                },
                ActivityStarted = _ => sequence.Add("ActivityStarted"),
                ActivityStopped = a =>
                {
                    sequence.Add("ActivityStopped");
                    stopped.Add(a);
                }
            };

            ActivitySource.AddActivityListener(listener);
            using var source = new ActivitySource(sourceName);

            var activity = source.StartActivity("AwaitedCompletionOperation");
            Assert.NotNull(activity);

            // Awaiting an unrelated task completes without touching the activity.
            await Task.Run(() => { /* no-op: the awaited work does not stop the activity */ });

            // Task completion is not activity completion: the activity is still current,
            // still running, and no stop callback has fired (only Stop fires ActivityStopped,
            // as the unfinished-activity probe of the copy-at-stop spike shows).
            Assert.Same(activity, Activity.Current);
            Assert.False(activity.IsStopped);
            Assert.Equal(new[] { "Sample(AwaitedCompletionOperation)", "ActivityStarted" }, sequence);
            Assert.Empty(stopped);

            activity.Stop();

            Assert.Equal(
                new[] { "Sample(AwaitedCompletionOperation)", "ActivityStarted", "ActivityStopped" },
                sequence);
            Assert.Same(activity, Assert.Single(stopped));
        }

        [Fact]
        public async Task StopInsideAwaitedWork_AvailableToAwaiterWithoutExtraSynchronisation_AndAmbientCurrentUnchanged()
        {
            const string sourceName = "SMALT.Tests.OverlapAndAwait.StopInsideAwaitedWork";
            var sequence = new List<string>();
            var stopped = new List<Activity>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample(" + options.Name + ")");
                    return ActivitySamplingResult.AllData;
                },
                ActivityStarted = _ => sequence.Add("ActivityStarted"),
                ActivityStopped = a =>
                {
                    sequence.Add("ActivityStopped");
                    stopped.Add(a);
                }
            };

            ActivitySource.AddActivityListener(listener);
            using var source = new ActivitySource(sourceName);

            // The probe child is stopped by the awaited work, on another thread, so the
            // ambient activity on this thread cannot be restored by stopping it here: save
            // and restore it in finally (as the unfinished-activity probe does).
            Activity? incomingCurrent = Activity.Current;
            try
            {
                var parent = source.StartActivity("ParentOperation");
                Assert.NotNull(parent);
                var child = source.StartActivity("ChildOperation");
                Assert.NotNull(child);
                Assert.Same(parent, child.Parent);

                // The awaited work stops the child on its own thread. Stop() notifies the
                // source synchronously on the calling thread before the task completes.
                var work = Task.Run(() => child.Stop());
                await work;

                // After the await, without any extra synchronisation, the test can observe
                // the callback effect: ActivityStopped has completed (it ran inside Stop,
                // before the task finished), and the shared object's state is visible.
                Assert.Same(child, Assert.Single(stopped));
                Assert.True(child.IsStopped);

                // What the test cannot rely on: the ambient activity on the awaiting thread
                // is unchanged by the stop on another thread (Activity.Current flows into
                // the task, it does not flow back).
                Assert.Same(child, Activity.Current);

                parent.Stop();

                Assert.Equal(
                    new[]
                    {
                        "Sample(ParentOperation)",
                        "ActivityStarted",
                        "Sample(ChildOperation)",
                        "ActivityStarted",
                        "ActivityStopped",
                        "ActivityStopped"
                    },
                    sequence);
            }
            finally
            {
                Activity.Current = incomingCurrent;
            }
        }
    }
}
