using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Xunit;

namespace SMALT.Tests
{
    /// <summary>
    /// Spike: copy-at-stop behaviour on .NET 10 — which captured objects remain
    /// references after an activity is stopped, which tag storage is shared or
    /// independent between activities, and what an unfinished activity exposes.
    /// Each test is a self-contained probe using raw <see cref="ActivitySource"/>/
    /// <see cref="ActivityListener"/> (no SMALT types) and a distinct source name,
    /// because the listener list is process-wide and other tests in this assembly
    /// register listeners in parallel.
    /// </summary>
    public class CopyAtStopSpikeTests
    {
        [Fact]
        public void MutableTagValue_SetTagStoresCallerReference_AndMutationIsVisibleOnStoppedActivity()
        {
            const string sourceName = "SMALT.Tests.CopyAtStop.MutableTagValue";
            var stoppedTagValues = new List<object?>();
            var stoppedLinks = new List<ActivityLink>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    _ = options;
                    return ActivitySamplingResult.AllData;
                },
                ActivityStopped = a =>
                {
                    foreach (var tag in a.TagObjects)
                    {
                        if (tag.Key == "mutable.list")
                        {
                            stoppedTagValues.Add(tag.Value);
                        }
                    }

                    foreach (var link in a.Links)
                    {
                        stoppedLinks.Add(link);
                    }
                }
            };

            ActivitySource.AddActivityListener(listener);
            using var source = new ActivitySource(sourceName);

            var mutableValue = new List<string> { "initial" };
            var activity = source.StartActivity("MutableTagOperation");
            Assert.NotNull(activity);
            activity.SetTag("mutable.list", mutableValue);
            var linkTraceId = ActivityTraceId.CreateFromString("00f067aa0ba902b7e4587b212c7a2cd2");
            var linkSpanId = ActivitySpanId.CreateFromString("330e7816653af064");
            var link = new ActivityLink(
                new ActivityContext(linkTraceId, linkSpanId, ActivityTraceFlags.None),
                new ActivityTagsCollection { ["link.name"] = "linked.operation" });
            activity.AddLink(link);
            activity.Stop();

            // What the ActivityStopped callback observes: the same instance the caller passed.
            Assert.Same(mutableValue, Assert.Single(stoppedTagValues));

            // Mutate the value object AFTER Stop, then re-read the finished activity's tags.
            mutableValue.Add("mutated-after-stop");

            var reRead = activity.TagObjects.Single(t => t.Key == "mutable.list").Value;
            Assert.Same(mutableValue, reRead);
            Assert.Contains("mutated-after-stop", (List<string>)reRead!);

            // The link added before Stop is present in the stopped capture (what the
            // ActivityStopped callback observed): exactly one link, with its context and
            // its one tag entry (the link's name, carried as the tag pair).
            var stoppedLink = Assert.Single(stoppedLinks);
            Assert.Equal("00f067aa0ba902b7e4587b212c7a2cd2", stoppedLink.Context.TraceId.ToHexString());
            Assert.Equal("330e7816653af064", stoppedLink.Context.SpanId.ToHexString());
            var stoppedLinkTag = Assert.Single(stoppedLink.Tags!);
            Assert.Equal("link.name", stoppedLinkTag.Key);
            Assert.Equal("linked.operation", stoppedLinkTag.Value);

            // A second link added AFTER Stop is visible on the stopped activity: AddLink performs no state check.
            var lateLinkTraceId = ActivityTraceId.CreateFromString("00f067aa0ba902b7e4587b212c7a2cd3");
            var lateLinkSpanId = ActivitySpanId.CreateFromString("330e7816653af065");
            var lateLink = new ActivityLink(
                new ActivityContext(lateLinkTraceId, lateLinkSpanId, ActivityTraceFlags.None),
                new ActivityTagsCollection { ["link.name"] = "late.linked.operation" });
            activity.AddLink(lateLink);

            var lateStoppedLink = activity.Links.Single(l => l.Context.TraceId.ToHexString() == "00f067aa0ba902b7e4587b212c7a2cd3");
            Assert.Equal("330e7816653af065", lateStoppedLink.Context.SpanId.ToHexString());
            var lateLinkTag = Assert.Single(lateStoppedLink.Tags!);
            Assert.Equal("link.name", lateLinkTag.Key);
            Assert.Equal("late.linked.operation", lateLinkTag.Value);
        }

        [Fact]
        public void ReusedTagCollection_EachActivityCopiesTagEntriesAtCreation_AndStorageIsIndependent()
        {
            const string sourceName = "SMALT.Tests.CopyAtStop.ReusedTagCollection";
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    _ = options;
                    return ActivitySamplingResult.AllData;
                }
            };

            ActivitySource.AddActivityListener(listener);
            using var source = new ActivitySource(sourceName);

            // One tag collection reused as the tags argument of two separate activities.
            var sharedTags = new List<KeyValuePair<string, object?>>
            {
                new("shared.key", "shared-value")
            };

            var first = source.StartActivity("FirstSharedTagOperation", ActivityKind.Internal, default(ActivityContext), sharedTags);
            Assert.NotNull(first);
            first.Stop();
            var second = source.StartActivity("SecondSharedTagOperation", ActivityKind.Internal, default(ActivityContext), sharedTags);
            Assert.NotNull(second);
            second.Stop();

            // Mutate the shared original collection after both activities have completed.
            sharedTags.Add(new KeyValuePair<string, object?>("late.tag", "late"));

            // Mutate one finished activity in place.
            first.SetTag("first-only", "first");

            // The late addition to the original collection reaches neither finished
            // activity: the assertions demonstrate independent storage after stop.
            // That each activity's tag storage is its own copy of the entries taken at
            // creation is source-derived (Activity.Create; see the design note) —
            // the assertions themselves do not pin the copy moment.
            Assert.DoesNotContain(first.TagObjects, t => t.Key == "late.tag");
            Assert.DoesNotContain(second.TagObjects, t => t.Key == "late.tag");

            // The in-place mutation of the first finished activity is not visible on the second.
            Assert.Contains(first.TagObjects, t => t.Key == "first-only" && t.Value is string s && s == "first");
            Assert.DoesNotContain(second.TagObjects, t => t.Key == "first-only");

            // The original shared entry is present on both, under each activity's own storage.
            Assert.Contains(first.TagObjects, t => t.Key == "shared.key" && t.Value is string v && v == "shared-value");
            Assert.Contains(second.TagObjects, t => t.Key == "shared.key" && t.Value is string v && v == "shared-value");
        }

        [Fact]
        public void UnfinishedActivity_NeverStopped_StopCallbackNeverFires_AndActivityRemainsLiveAndMutable()
        {
            const string sourceName = "SMALT.Tests.CopyAtStop.UnfinishedActivity";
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

            // Save the incoming ambient activity and restore it in finally, so the test
            // leaves Activity.Current as it found it. The probe activity itself is never
            // stopped — that is the point of the probe — so it cannot be restored by stopping it.
            Activity? incomingCurrent = Activity.Current;
            try
            {
                var activity = source.StartActivity("NeverStoppedOperation");
                Assert.NotNull(activity);
                activity.SetTag("never.stopped", "yes");
                activity.AddEvent(new ActivityEvent("never.stopped.event"));

                // The activity is never stopped. Record what it exposes afterwards
                // (no GC-based completion forcing: the observable behaviour is that it stays live).
                Assert.False(activity.IsStopped);
                Assert.Equal(TimeSpan.Zero, activity.Duration);
                Assert.Equal(new[] { "Sample(NeverStoppedOperation)", "ActivityStarted" }, sequence);
                Assert.Empty(stopped);

                // A consumer holding the reference can still read the live state...
                Assert.Contains(activity.TagObjects, t => t.Key == "never.stopped" && t.Value is string s && s == "yes");
                Assert.Contains(activity.Events, e => e.Name == "never.stopped.event");

                // ...and the activity remains mutable after the fact (SetTag performs no state check).
                activity.SetTag("late.tag", "late");
                Assert.Contains(activity.TagObjects, t => t.Key == "late.tag" && t.Value is string v && v == "late");
            }
            finally
            {
                Activity.Current = incomingCurrent;
            }
        }
    }
}
