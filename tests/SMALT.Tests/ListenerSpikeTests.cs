using System.Collections.Generic;
using System.Diagnostics;
using Xunit;

namespace SMALT.Tests
{
    /// <summary>
    /// Spike: raw <see cref="ActivitySource"/>/<see cref="ActivityListener"/>
    /// registration timing and sampling behaviour on .NET 10. Each test is a
    /// self-contained probe named for what it investigates, and every probe uses
    /// a distinct source name because the listener list is process-wide and other
    /// tests in this assembly register listeners in parallel.
    /// </summary>
    public class ListenerSpikeTests
    {
        [Fact]
        public void NoListenerRegistered_StartActivityReturnsNull()
        {
            using var source = new ActivitySource("SMALT.Tests.ListenerSpike.NoListener");

            var activity = source.StartActivity("ProbeOperation");

            Assert.Null(activity);
        }

        [Fact]
        public void ListenerRegisteredAfterSourceCreation_CapturesLaterEmissions()
        {
            const string sourceName = "SMALT.Tests.ListenerSpike.LateListener";
            using var source = new ActivitySource(sourceName); // created BEFORE the listener

            var sequence = new List<string>();
            int shouldListenToCalls = 0;
            var started = new List<Activity>();
            var stopped = new List<Activity>();
            var stoppedTags = new List<KeyValuePair<string, object?>>();
            var stoppedEvents = new List<string>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = s =>
                {
                    if (s.Name == sourceName)
                    {
                        sequence.Add("ShouldListenTo");
                        shouldListenToCalls++;
                    }

                    return s.Name == sourceName;
                },
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample(" + options.Name + ")");
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStarted = a =>
                {
                    sequence.Add("ActivityStarted");
                    started.Add(a);
                },
                ActivityStopped = a =>
                {
                    sequence.Add("ActivityStopped");
                    stopped.Add(a);

                    foreach (var tag in a.TagObjects)
                    {
                        stoppedTags.Add(tag);
                    }

                    foreach (var e in a.Events)
                    {
                        stoppedEvents.Add(e.Name);
                    }
                }
            };

            ActivitySource.AddActivityListener(listener); // registered AFTER source creation

            // Discovery boundary: ShouldListenTo has ALREADY been called once, at registration,
            // for the pre-existing source — asserted before any emission.
            Assert.Equal(1, shouldListenToCalls);
            Assert.Equal(new[] { "ShouldListenTo" }, sequence.ToArray());

            var activity = source.StartActivity("ProbeOperation");
            activity?.SetTag("spike.registered", "late");
            activity?.AddEvent(new ActivityEvent("spike.event"));
            activity?.Stop();

            Assert.NotNull(activity);
            Assert.Equal(
                new[]
                {
                    "ShouldListenTo",
                    "Sample(ProbeOperation)",
                    "ActivityStarted",
                    "ActivityStopped"
                },
                sequence);
            Assert.Same(activity, Assert.Single(started));
            Assert.Same(activity, Assert.Single(stopped));
            Assert.Contains(stoppedTags, t => t.Key == "spike.registered" && t.Value is string s && s == "late");
            Assert.Contains("spike.event", stoppedEvents);

            // Caching: a second emission runs the sample/start/stop sequence again without
            // re-invoking ShouldListenTo (the registration-time decision is not re-evaluated).
            var second = source.StartActivity("SecondOperation");
            second?.Stop();
            Assert.NotNull(second);
            Assert.Equal(1, shouldListenToCalls);
            Assert.Equal(
                new[]
                {
                    "ShouldListenTo",
                    "Sample(ProbeOperation)",
                    "ActivityStarted",
                    "ActivityStopped",
                    "Sample(SecondOperation)",
                    "ActivityStarted",
                    "ActivityStopped"
                },
                sequence);
        }

        [Fact]
        public void ListenerRegisteredBeforeSourceExists_CapturesFirstEmission()
        {
            const string sourceName = "SMALT.Tests.ListenerSpike.EarlyListener";

            var sequence = new List<string>();
            int shouldListenToCalls = 0;
            var stopped = new List<Activity>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = s =>
                {
                    if (s.Name == sourceName)
                    {
                        sequence.Add("ShouldListenTo");
                        shouldListenToCalls++;
                    }

                    return s.Name == sourceName;
                },
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample(" + options.Name + ")");
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStarted = _ => sequence.Add("ActivityStarted"),
                ActivityStopped = a =>
                {
                    sequence.Add("ActivityStopped");
                    stopped.Add(a);
                }
            };

            ActivitySource.AddActivityListener(listener); // registered BEFORE the source exists

            // Discovery boundary: nothing has been discovered yet — the source does not exist.
            Assert.Equal(0, shouldListenToCalls);

            using var source = new ActivitySource(sourceName);

            // ShouldListenTo is called once, at source construction — asserted before any emission.
            Assert.Equal(1, shouldListenToCalls);

            var activity = source.StartActivity("FirstOperation");
            activity?.Stop();

            Assert.NotNull(activity);
            Assert.Same(activity, Assert.Single(stopped));
            Assert.Equal(
                new[] { "ShouldListenTo", "Sample(FirstOperation)", "ActivityStarted", "ActivityStopped" },
                sequence);

            // Caching: a second emission runs the sample/start/stop sequence again without
            // re-invoking ShouldListenTo (the construction-time decision is not re-evaluated).
            var second = source.StartActivity("SecondOperation");
            second?.Stop();
            Assert.NotNull(second);
            Assert.Equal(1, shouldListenToCalls);
            Assert.Equal(
                new[]
                {
                    "ShouldListenTo",
                    "Sample(FirstOperation)",
                    "ActivityStarted",
                    "ActivityStopped",
                    "Sample(SecondOperation)",
                    "ActivityStarted",
                    "ActivityStopped"
                },
                sequence);
        }

        [Fact]
        public void SampleAllData_CreatesActivity_AndTagsAndEventsAreObservableAtStop()
        {
            const string sourceName = "SMALT.Tests.ListenerSpike.Sampling.AllData";
            var sequence = new List<string>();
            var recordedAtStop = new List<bool>();
            var allDataRequestedAtStop = new List<bool>();
            var stoppedTags = new List<KeyValuePair<string, object?>>();
            var stoppedEvents = new List<string>();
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
                    recordedAtStop.Add(a.Recorded);
                    allDataRequestedAtStop.Add(a.IsAllDataRequested);

                    foreach (var tag in a.TagObjects)
                    {
                        stoppedTags.Add(tag);
                    }

                    foreach (var e in a.Events)
                    {
                        stoppedEvents.Add(e.Name);
                    }
                }
            };

            ActivitySource.AddActivityListener(listener);
            using var source = new ActivitySource(sourceName);

            var activity = source.StartActivity("SampledOperation");
            Assert.NotNull(activity);
            activity.SetTag("sampling.mode", "AllData");
            activity.AddEvent(new ActivityEvent("sampled.event"));
            activity.Stop();

            Assert.Equal(
                new[] { "Sample(SampledOperation)", "ActivityStarted", "ActivityStopped" },
                sequence);
            Assert.Equal(new[] { false }, recordedAtStop);
            Assert.Equal(new[] { true }, allDataRequestedAtStop);
            Assert.Contains(stoppedTags, t => t.Key == "sampling.mode" && t.Value is string s && s == "AllData");
            Assert.Contains("sampled.event", stoppedEvents);
        }

        [Fact]
        public void SampleAllDataAndRecorded_CreatesRecordedActivity_AndTagsAndEventsAreObservableAtStop()
        {
            const string sourceName = "SMALT.Tests.ListenerSpike.Sampling.AllDataAndRecorded";
            var sequence = new List<string>();
            var recordedAtStop = new List<bool>();
            var allDataRequestedAtStop = new List<bool>();
            var stoppedTags = new List<KeyValuePair<string, object?>>();
            var stoppedEvents = new List<string>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample(" + options.Name + ")");
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStarted = _ => sequence.Add("ActivityStarted"),
                ActivityStopped = a =>
                {
                    sequence.Add("ActivityStopped");
                    recordedAtStop.Add(a.Recorded);
                    allDataRequestedAtStop.Add(a.IsAllDataRequested);

                    foreach (var tag in a.TagObjects)
                    {
                        stoppedTags.Add(tag);
                    }

                    foreach (var e in a.Events)
                    {
                        stoppedEvents.Add(e.Name);
                    }
                }
            };

            ActivitySource.AddActivityListener(listener);
            using var source = new ActivitySource(sourceName);

            var activity = source.StartActivity("SampledOperation");
            Assert.NotNull(activity);
            activity.SetTag("sampling.mode", "AllDataAndRecorded");
            activity.AddEvent(new ActivityEvent("sampled.event"));
            activity.Stop();

            Assert.Equal(
                new[] { "Sample(SampledOperation)", "ActivityStarted", "ActivityStopped" },
                sequence);
            Assert.Equal(new[] { true }, recordedAtStop);
            Assert.Equal(new[] { true }, allDataRequestedAtStop);
            Assert.Contains(stoppedTags, t => t.Key == "sampling.mode" && t.Value is string s && s == "AllDataAndRecorded");
            Assert.Contains("sampled.event", stoppedEvents);
        }

        [Fact]
        public void SampleNone_StartActivityReturnsNull_AndStartAndStopDoNotFire()
        {
            const string sourceName = "SMALT.Tests.ListenerSpike.Sampling.None";
            var sequence = new List<string>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample(" + options.Name + ")");
                    return ActivitySamplingResult.None;
                },
                ActivityStarted = _ => sequence.Add("ActivityStarted"),
                ActivityStopped = _ => sequence.Add("ActivityStopped")
            };

            ActivitySource.AddActivityListener(listener);
            using var source = new ActivitySource(sourceName);

            var activity = source.StartActivity("SampledOperation");

            Assert.Null(activity);
            Assert.Equal(new[] { "Sample(SampledOperation)" }, sequence);
        }

        [Fact]
        public void SampleUsingParentId_InvokedForParentIdStarts_AndControlsCreation()
        {
            const string sourceName = "SMALT.Tests.ListenerSpike.ParentId";
            var traceId = ActivityTraceId.CreateRandom();
            var spanId = ActivitySpanId.CreateRandom();
            var parentId = "00-" + traceId + "-" + spanId + "-01";
            var parentContext = new ActivityContext(traceId, spanId, ActivityTraceFlags.None, string.Empty, isRemote: false);

            var sequence = new List<string>();
            var sampleParents = new List<ActivityContext>();
            var startedOperations = new List<string>();
            var hasRemoteParents = new List<bool>();
            var parentSamplingResults = new Queue<ActivitySamplingResult>(
                new[] { ActivitySamplingResult.AllDataAndRecorded, ActivitySamplingResult.None });
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample");
                    sampleParents.Add(options.Parent);
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                SampleUsingParentId = (ref ActivityCreationOptions<string> options) =>
                {
                    var result = parentSamplingResults.Dequeue();
                    sequence.Add("SampleUsingParentId(" + options.Parent + ") -> " + result);
                    return result;
                },
                ActivityStarted = a =>
                {
                    startedOperations.Add(a.OperationName);
                    hasRemoteParents.Add(a.HasRemoteParent);
                },
                ActivityStopped = _ => sequence.Add("ActivityStopped")
            };

            ActivitySource.AddActivityListener(listener);
            using var source = new ActivitySource(sourceName);

            // (1) No parent at all.
            var root = source.StartActivity("RootOperation");
            Assert.NotNull(root);
            Assert.Equal(default, root.ParentSpanId);

            // (2) Parent supplied as a parent-id string only (no live Activity, no ActivityContext).
            var sampledChild = source.StartActivity("SampledChild", ActivityKind.Internal, parentId);
            Assert.NotNull(sampledChild);
            Assert.Equal(spanId, sampledChild.ParentSpanId);

            // (3) Same parent-id-string path, but SampleUsingParentId declines sampling.
            var unsampledChild = source.StartActivity("UnsampledChild", ActivityKind.Internal, parentId);
            Assert.Null(unsampledChild);

            // (4) Parent supplied as an ActivityContext.
            var contextChild = source.StartActivity("ContextChild", ActivityKind.Internal, parentContext);
            Assert.NotNull(contextChild);
            Assert.Equal(spanId, contextChild.ParentSpanId);

            // Stop in reverse start order (contextChild, sampledChild, root) so each Stop
            // restores Activity.Current to the still-active activity below.
            contextChild.Stop();
            sampledChild.Stop();
            root.Stop();

            Assert.Equal(
                new[]
                {
                    "Sample",
                    "SampleUsingParentId(00-" + traceId + "-" + spanId + "-01) -> AllDataAndRecorded",
                    "SampleUsingParentId(00-" + traceId + "-" + spanId + "-01) -> None",
                    "Sample",
                    "ActivityStopped",
                    "ActivityStopped",
                    "ActivityStopped"
                },
                sequence);
            Assert.Equal(new[] { "RootOperation", "SampledChild", "ContextChild" }, startedOperations);
            Assert.Equal(2, sampleParents.Count);
            Assert.Equal(default, sampleParents[0]);
            Assert.Equal(parentContext, sampleParents[1]);
            // A parent-id-string start is not treated as a remote parent: HasRemoteParent stays false.
            Assert.Equal(new[] { false, false, false }, hasRemoteParents);
        }

        [Fact]
        public void ParentIdStringStartWithNoSampleUsingParentId_FallsBackToSampleCallback()
        {
            const string sourceName = "SMALT.Tests.ListenerSpike.ParentIdFallback";
            var traceId = ActivityTraceId.CreateRandom();
            var spanId = ActivitySpanId.CreateRandom();
            var parentId = "00-" + traceId + "-" + spanId + "-01";

            var sequence = new List<string>();
            var sampleParents = new List<ActivityContext>();
            var startedOperations = new List<string>();
            var parentSpanIds = new List<ActivitySpanId>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample");
                    sampleParents.Add(options.Parent);
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                // SampleUsingParentId deliberately left null.
                ActivityStarted = a =>
                {
                    startedOperations.Add(a.OperationName);
                    parentSpanIds.Add(a.ParentSpanId);
                },
                ActivityStopped = _ => sequence.Add("ActivityStopped")
            };

            ActivitySource.AddActivityListener(listener);
            using var source = new ActivitySource(sourceName);

            var activity = source.StartActivity("FallbackChild", ActivityKind.Internal, parentId);

            Assert.NotNull(activity);
            Assert.Equal(new[] { "Sample" }, sequence);
            Assert.Equal(new[] { "FallbackChild" }, startedOperations);
            Assert.Equal(new[] { spanId }, parentSpanIds);
            Assert.Single(sampleParents, p => p.TraceId == traceId && p.SpanId == spanId);
            activity.Stop();
        }

        [Fact]
        public void HierarchicalParentIdStart_WithOnlySampleSet_NoCallbackFires_AndStartActivityReturnsNull()
        {
            const string sourceName = "SMALT.Tests.ListenerSpike.HierarchicalId.SampleOnly";
            var sequence = new List<string>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                // SampleUsingParentId deliberately left null: only the context callback is set.
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample");
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStarted = _ => sequence.Add("ActivityStarted"),
                ActivityStopped = _ => sequence.Add("ActivityStopped")
            };

            ActivitySource.AddActivityListener(listener);
            using var source = new ActivitySource(sourceName);

            // "1.2" is a hierarchical (non-W3C) parent id.
            var activity = source.StartActivity("HierarchicalChild", ActivityKind.Internal, "1.2");

            Assert.Null(activity);
            Assert.Empty(sequence);
        }

        [Fact]
        public void HierarchicalParentIdStart_InvokesSampleUsingParentId_WithRawId_AndNotSample()
        {
            const string sourceName = "SMALT.Tests.ListenerSpike.HierarchicalId.ParentIdCallback";
            var sequence = new List<string>();
            var parentIdCallbackParents = new List<string>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample");
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                SampleUsingParentId = (ref ActivityCreationOptions<string> options) =>
                {
                    sequence.Add("SampleUsingParentId(" + options.Parent + ")");
                    parentIdCallbackParents.Add(options.Parent);
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStarted = _ => sequence.Add("ActivityStarted"),
                ActivityStopped = _ => sequence.Add("ActivityStopped")
            };

            ActivitySource.AddActivityListener(listener);
            using var source = new ActivitySource(sourceName);

            // "1.2" is a hierarchical (non-W3C) parent id.
            var activity = source.StartActivity("HierarchicalChild", ActivityKind.Internal, "1.2");

            Assert.NotNull(activity);
            Assert.Equal("1.2", activity.ParentId);
            Assert.False(activity.HasRemoteParent);
            activity.Stop();

            Assert.Equal(new[] { "SampleUsingParentId(1.2)", "ActivityStarted", "ActivityStopped" }, sequence);
            Assert.Equal(new[] { "1.2" }, parentIdCallbackParents);
        }

        [Fact]
        public void NullParentIdStart_TakesContextPath_AndSampleReceivesDefaultContext()
        {
            const string sourceName = "SMALT.Tests.ListenerSpike.NullParentId";
            var sequence = new List<string>();
            var sampleParents = new List<ActivityContext>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                // SampleUsingParentId is set to prove the null parent id never takes the parent-id path.
                SampleUsingParentId = (ref ActivityCreationOptions<string> options) =>
                {
                    sequence.Add("SampleUsingParentId(" + options.Parent + ")");
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                {
                    sequence.Add("Sample");
                    sampleParents.Add(options.Parent);
                    return ActivitySamplingResult.AllDataAndRecorded;
                },
                ActivityStarted = _ => sequence.Add("ActivityStarted"),
                ActivityStopped = _ => sequence.Add("ActivityStopped")
            };

            ActivitySource.AddActivityListener(listener);
            using var source = new ActivitySource(sourceName);

            // A null parent id takes the context path, like a parentless start (no ambient activity here).
            var activity = source.StartActivity("NullParentChild", ActivityKind.Internal, parentId: (string?)null);

            Assert.NotNull(activity);
            Assert.Equal(default, activity.ParentSpanId);
            activity.Stop();

            Assert.Equal(new[] { "Sample", "ActivityStarted", "ActivityStopped" }, sequence);
            Assert.Equal(new[] { default(ActivityContext) }, sampleParents);
        }
    }
}
