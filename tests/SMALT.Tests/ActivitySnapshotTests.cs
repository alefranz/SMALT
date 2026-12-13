using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using SMALT;
using Xunit;

namespace SMALT.Tests
{
    /// <summary>
    /// M1-02: activity snapshot fidelity, nesting across an await (W3C and hierarchical, matched
    /// on the captured native Id), and snapshot isolation for the combined collector. Each test is
    /// a self-contained consumer scenario using a distinct source name, because the listener list
    /// is process-wide and other tests in this assembly register listeners in parallel. The
    /// decisions these tests exercise are recorded in docs/design/api-decision.md §4 (snapshot
    /// ownership: entry-level copy + value sharing, duplicate-key collapse, read-only
    /// containers with no mutable interface, and the snapshot event/link record types). The
    /// isolation tests assert what the §4 contract promises — entry-level copy with value
    /// sharing — and do not over-assert value isolation beyond that recorded boundary. The
    /// capture-order tests pin the TraceId-then-ParentId-then-ParentSpanId capture and its two
    /// runtime boundaries (caller-cached values, parsed W3C parent-id strings), the mixed-format
    /// trace-segment regression, the explicit-context and parent-id-string mechanism conditions
    /// (default-span context under an ambient parent; format-conditional string conversion), the
    /// null-key skip policy on all three tag surfaces, and the R11 reconciliation regressions
    /// (the D4 span-only pre-read synthesis with the context's trace and flags, the default-span
    /// context under a hierarchical ambient parent, and the post-creation SetParentId raw-string
    /// preservation with the creation-overload conversion contrast).
    /// </summary>
    public class ActivitySnapshotTests
    {
        [Fact]
        public void Baggage_ChildOverridesParentAndRetainsInheritedValuesAtStop()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.Baggage";
            using var telemetry = TestTelemetryCollector.Create(options => options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);
            using var parent = source.StartActivity("parent")!;
            parent.SetBaggage("region", "west");
            parent.SetBaggage("tenant", "sample");
            using var child = source.StartActivity("child")!;
            child.SetBaggage("region", "east");
            child.Stop();

            parent.SetBaggage("tenant", "changed");
            child.SetBaggage("region", "changed");
            var baggage = Assert.Single(telemetry.Activities).Baggage;
            Assert.Equal("east", baggage["region"]);
            Assert.Equal("sample", baggage["tenant"]);
            Assert.False(baggage is IDictionary<string, string?>);
            Assert.False(baggage is IDictionary);
        }

        // ---- Acceptance 1: field fidelity --------------------------------------------------

        [Fact]
        public void CompletedActivity_SnapshotPreservesAllFields()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.Fidelity";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var parentContext = new ActivityContext(
                ActivityTraceId.CreateFromString("00f067aa0ba902b7e4587b212c7a2cd2"),
                ActivitySpanId.CreateFromString("330e7816653af064"),
                ActivityTraceFlags.None);

            var startTimeUtc = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
            var duration = TimeSpan.FromSeconds(5);

            var linkContext = new ActivityContext(
                ActivityTraceId.CreateFromString("00f067aa0ba902b7e4587b212c7a2cd3"),
                ActivitySpanId.CreateFromString("330e7816653af065"),
                ActivityTraceFlags.None);
            var link = new ActivityLink(linkContext, new ActivityTagsCollection { ["link.name"] = "linked.operation" });

            var eventTimestamp = new DateTimeOffset(2026, 11, 29, 12, 0, 1, TimeSpan.Zero);
            var spanEvent = new ActivityEvent("order.validated", eventTimestamp, new ActivityTagsCollection { ["event.detail"] = "ok" });

            var activity = source.StartActivity(
                "ProcessOrder", ActivityKind.Server, parentContext,
                links: new[] { link }, startTime: new DateTimeOffset(startTimeUtc));
            Assert.NotNull(activity);
            activity!.DisplayName = "Process order (display)";
            activity.TraceStateString = "vendor=sample";
            activity.SetTag("order.id", 42);
            activity.AddEvent(spanEvent);
            activity.SetStatus(ActivityStatusCode.Error, "validation failed");
            // Set a deterministic end time before Stop; Stop keeps a non-zero duration.
            activity.SetEndTime(startTimeUtc + duration);
            activity.Stop();
            activity.TraceStateString = "vendor=changed";

            var record = Assert.Single(telemetry.Activities);

            // Names and source.
            Assert.Equal(name, record.SourceName);
            Assert.Equal("ProcessOrder", record.OperationName);
            Assert.Equal("Process order (display)", record.DisplayName);

            // Kind, status and description.
            Assert.Equal(ActivityKind.Server, record.Kind);
            Assert.Equal(ActivityStatusCode.Error, record.Status);
            Assert.Equal("validation failed", record.StatusDescription);

            // Start time and duration.
            Assert.Equal(startTimeUtc, record.StartTimeUtc);
            Assert.Equal(duration, record.Duration);

            // Trace / span / parent identifiers.
            Assert.Equal(parentContext.TraceId, record.TraceId);
            Assert.Equal("vendor=sample", record.TraceState);
            Assert.Equal(activity.SpanId, record.SpanId);
            Assert.Equal(parentContext.SpanId, record.ParentSpanId);
            // For a W3C context start the runtime synthesizes the parent-id string from the parent
            // context (Activity.ParentId getter); the snapshot preserves it.
            Assert.Equal("00-00f067aa0ba902b7e4587b212c7a2cd2-330e7816653af064-00", record.ParentId);
            // The native ID is captured too: for a W3C activity it is the W3C ID string
            // (flags 00 — the collector's AllData does not set Recorded).
            Assert.Equal(activity.Id, record.Id);
            Assert.Equal("00-" + parentContext.TraceId + "-" + activity.SpanId + "-00", record.Id);

            // Tags.
            Assert.Equal(42, record.Tags["order.id"]);

            // Links: context and tags.
            var capturedLink = Assert.Single(record.Links);
            Assert.Equal(linkContext, capturedLink.Context);
            var linkTag = Assert.Single(capturedLink.Tags);
            Assert.Equal("link.name", linkTag.Key);
            Assert.Equal("linked.operation", linkTag.Value);

            // Span events: name, timestamp and tags.
            var capturedEvent = Assert.Single(record.SpanEvents);
            Assert.Equal("order.validated", capturedEvent.Name);
            Assert.Equal(eventTimestamp, capturedEvent.Timestamp);
            var eventTag = Assert.Single(capturedEvent.Tags);
            Assert.Equal("event.detail", eventTag.Key);
            Assert.Equal("ok", eventTag.Value);
        }

        // ---- Acceptance 2: nesting across an await -----------------------------------------

        [Trait("RuntimeScope", "VersionPinned")]
        [Fact]
        public async Task NestedActivities_AcrossAwait_PreserveParentRelationships()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.NestingAcrossAwait";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            Activity.Current = null; // control the parent: the parent below is the root
            try
            {
                var parent = source.StartActivity("ParentOperation");
                Assert.NotNull(parent);

                // The ambient activity flows across the await (AsyncLocal / ExecutionContext), so a
                // child started after the await is parented to the parent. Task.Yield forces a real
                // asynchronous continuation, exercising the flow rather than an inline completion.
                await Task.Yield();

                var child = source.StartActivity("ChildOperation");
                Assert.NotNull(child);
                Assert.Same(parent, child!.Parent);
                Assert.Equal(parent!.SpanId, child.ParentSpanId);
                Assert.Equal(parent.TraceId, child.TraceId);

                child.Stop();
                parent.Stop();

                var records = telemetry.Activities;
                Assert.Equal(2, records.Count);
                var childRecord = Assert.Single(records, r => r.OperationName == "ChildOperation");
                var parentRecord = Assert.Single(records, r => r.OperationName == "ParentOperation");

                // The relationships are preserved in the snapshots, not only on the live activities.
                Assert.Equal(parentRecord.SpanId, childRecord.ParentSpanId);
                Assert.Equal(parentRecord.TraceId, childRecord.TraceId);
                Assert.Equal(default, parentRecord.ParentSpanId); // the parent is a root

                // The native IDs are captured as the runtime supplied them (portable), and the
                // typed parent relationship holds on both runtimes. The STRING match — the child's
                // ParentId byte-equals the parent's native Id — is the version-pinned half:
                // here the caller pre-read child.ParentSpanId above, so the runtime synthesises
                // the child's ParentId at capture from the (never-recorded on ambient starts)
                // parent trace flags with "-00" (§4 rows A2/B2). On .NET 10 the parent's own root
                // byte is also "-00", so the strings match; on .NET 11 the runtime stamps the
                // parent's generated trace id with RandomTraceId ("-02") while the synthesis
                // stays "-00", so the strings differ by the flag byte alone. Both outcomes are
                // runtime-supplied strings preserved unchanged by the collector (M1-02 R9 matrix).
                Assert.Equal(parent.Id, parentRecord.Id);
                Assert.Equal(child.Id, childRecord.Id);
                if (RuntimeBehaviorProbe.SetsRandomTraceIdFlag)
                {
                    Assert.EndsWith(RuntimeBehaviorProbe.UnflaggedRootIdSuffix, parentRecord.Id);
                    Assert.Equal($"00-{parentRecord.TraceId}-{parentRecord.SpanId}-00", childRecord.ParentId);
                }
                else
                {
                    Assert.Equal(parentRecord.Id, childRecord.ParentId);
                }
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- Acceptance 2b: hierarchical nesting across an await (B2) ------------------------

        [Fact]
        public async Task HierarchicalNestedActivities_AcrossAwait_MatchParentIdToCapturedNativeId()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.HierarchicalNesting";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            Activity.Current = null; // control the parent chain: the parent below starts from "1.2"
            try
            {
                // A hierarchical parent-id start (captured via the M1-01 SampleUsingParentId
                // decision) produces a hierarchical parent without touching the process-wide
                // Activity.DefaultIdFormat, so parallel W3C tests are unaffected.
                var parent = source.StartActivity("HierarchicalParent", ActivityKind.Internal, "1.2");
                Assert.NotNull(parent);
                Assert.Equal(ActivityIdFormat.Hierarchical, parent!.IdFormat);
                Assert.Equal("1.2", parent.ParentId);

                // The ambient activity flows across the await; the child inherits the parent's
                // hierarchical format (an ambient start resolves its format from
                // Activity.Current.IdFormat), so its W3C identifiers are default and its ParentId
                // is the parent's native hierarchical Id — not a W3C string.
                await Task.Yield();

                var child = source.StartActivity("HierarchicalChild");
                Assert.NotNull(child);
                Assert.Same(parent, child!.Parent);
                Assert.Equal(ActivityIdFormat.Hierarchical, child.IdFormat);
                Assert.Equal(parent.Id, child.ParentId);
                Assert.Equal(default, child.TraceId);
                Assert.Equal(default, child.SpanId);

                child.Stop();
                parent.Stop();

                var records = telemetry.Activities;
                Assert.Equal(2, records.Count);
                var childRecord = Assert.Single(records, r => r.OperationName == "HierarchicalChild");
                var parentRecord = Assert.Single(records, r => r.OperationName == "HierarchicalParent");

                // B2: the W3C identifiers are default on both snapshots and cannot match; the
                // parent snapshot's captured native Id is what the child's ParentId matches.
                Assert.Equal(default, parentRecord.TraceId);
                Assert.Equal(default, parentRecord.SpanId);
                Assert.Equal(default, childRecord.TraceId);
                Assert.Equal(default, childRecord.SpanId);
                Assert.Equal(default, childRecord.ParentSpanId);
                Assert.Equal(parent.Id, parentRecord.Id);
                Assert.Equal(child.Id, childRecord.Id);
                Assert.Equal(parentRecord.Id, childRecord.ParentId);
                Assert.Equal("1.2", parentRecord.ParentId); // the parent's own parent-id start
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- Acceptance 3: snapshot isolation (entry-level copy) ---------------------------

        [Fact]
        public void PostStopChanges_DoNotRewriteSnapshot()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.PostStopIsolation";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var activity = source.StartActivity("IsolatedOperation");
            Assert.NotNull(activity);
            activity!.DisplayName = "Original display";
            activity.SetTag("order.id", 42);
            activity.AddEvent(new ActivityEvent("original.event"));
            activity.AddLink(new ActivityLink(new ActivityContext(
                ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None)));
            // The description is only kept for an Error status (SetStatus resets it otherwise).
            activity.SetStatus(ActivityStatusCode.Error, "original");
            activity.Stop();

            var record = Assert.Single(telemetry.Activities);

            // Later structural changes to the source activity must not rewrite the copied snapshot.
            // SetTag/AddTag/AddEvent/AddLink/DisplayName/SetStatus all still mutate the live activity
            // after stop (no state check), but the snapshot was copied at the stop boundary.
            activity.SetTag("order.id", 999);      // replace an existing key
            activity.SetTag("late.tag", "late");   // add a new key
            activity.AddTag("late.added", "late"); // AddTag appends
            activity.AddEvent(new ActivityEvent("late.event"));
            activity.AddLink(new ActivityLink(new ActivityContext(
                ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None)));
            activity.DisplayName = "Changed display";
            activity.SetStatus(ActivityStatusCode.Ok, "changed"); // Ok also resets the live description to null

            // The live activity really did change — the isolation assertions below must not pass
            // vacuously if the runtime ever starts rejecting post-stop mutation.
            Assert.Equal(999, activity.GetTagItem("order.id"));
            Assert.Equal("late", activity.GetTagItem("late.tag"));
            Assert.Equal("late", activity.GetTagItem("late.added"));
            Assert.Equal(2, activity.Events.Count());
            Assert.Equal(2, activity.Links.Count());
            Assert.Equal("Changed display", activity.DisplayName);
            Assert.Equal(ActivityStatusCode.Ok, activity.Status);
            Assert.Null(activity.StatusDescription);

            Assert.Equal(42, record.Tags["order.id"]);
            Assert.False(record.Tags.ContainsKey("late.tag"));
            Assert.False(record.Tags.ContainsKey("late.added"));
            var capturedEvent = Assert.Single(record.SpanEvents);
            Assert.Equal("original.event", capturedEvent.Name);
            Assert.Single(record.Links);
            Assert.Equal("Original display", record.DisplayName);
            Assert.Equal(ActivityStatusCode.Error, record.Status);
            Assert.Equal("original", record.StatusDescription);
        }

        // ---- Decision (b): mutable value deep-copying — value sharing is the boundary ------

        [Fact]
        public void MutableTagValues_RemainShared_DocumentedBoundary()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.ValueSharing";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var activityTagValue = new List<string> { "initial" };
            var eventTagValue = new List<string> { "event-initial" };
            var linkTagValue = new List<string> { "link-initial" };

            var activity = source.StartActivity("SharedValueOperation");
            Assert.NotNull(activity);
            activity!.SetTag("activity.list", activityTagValue);
            activity.AddEvent(new ActivityEvent("shared.event", tags: new ActivityTagsCollection { ["event.list"] = eventTagValue }));
            activity.AddLink(new ActivityLink(
                new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None),
                new ActivityTagsCollection { ["link.list"] = linkTagValue }));
            activity.Stop();

            var record = Assert.Single(telemetry.Activities);

            // §4 value-sharing boundary: the snapshot copies entries, not value objects. The same
            // instances are shared with the caller, so a mutation after stop is visible through the
            // snapshot. This is the recorded contract limit, not a defect — the collector does not
            // deep-copy values (decision b). These assertions pin the sharing the contract promises;
            // they do not assert value isolation, which the contract does not offer.
            Assert.Same(activityTagValue, record.Tags["activity.list"]);
            activityTagValue.Add("mutated-after-stop");
            Assert.Contains("mutated-after-stop", (List<string>)record.Tags["activity.list"]!);

            var capturedEvent = Assert.Single(record.SpanEvents);
            var eventTag = Assert.Single(capturedEvent.Tags);
            Assert.Same(eventTagValue, eventTag.Value);
            eventTagValue.Add("event-mutated");
            Assert.Contains("event-mutated", (List<string>)eventTag.Value!);

            var capturedLink = Assert.Single(record.Links);
            var linkTag = Assert.Single(capturedLink.Tags);
            Assert.Same(linkTagValue, linkTag.Value);
            linkTagValue.Add("link-mutated");
            Assert.Contains("link-mutated", (List<string>)linkTag.Value!);
        }

        // ---- Decision (a): duplicate tag keys collapse to the last value -------------------

        [Fact]
        public void DuplicateTagKeys_CollapseToLastValue()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.DuplicateKeys";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var activity = source.StartActivity("DuplicateKeyOperation");
            Assert.NotNull(activity);
            // AddTag appends without dedup, so the live activity carries the key twice.
            activity!.AddTag("dup.key", 1);
            activity.AddTag("dup.key", 2);
            Assert.Equal(2, activity.TagObjects.Count(t => t.Key == "dup.key"));
            activity.Stop();

            var record = Assert.Single(telemetry.Activities);

            // §4 decision (a): the entry copy collapses duplicate keys to the last value per key.
            var tag = Assert.Single(record.Tags);
            Assert.Equal("dup.key", tag.Key);
            Assert.Equal(2, tag.Value);
        }

        // ---- Decision (c): container mutability — non-castable read-only surfaces ----------

        [Fact]
        public void SnapshotContainers_AreReadOnlyAndNotCastable()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.ContainerMutability";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var activity = source.StartActivity("ContainerOperation");
            Assert.NotNull(activity);
            activity!.SetTag("order.id", 42);
            activity.AddEvent(new ActivityEvent("container.event"));
            activity.AddLink(new ActivityLink(new ActivityContext(
                ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None)));
            activity.Stop();

            var record = Assert.Single(telemetry.Activities);

            // §4 decision (c): the surfaces implement only the read-only interfaces, so no mutable
            // interface — generic or non-generic — is reachable and no cast can reach the backing
            // storage. (The original BCL wrappers implemented the mutable interfaces with throwing
            // mutators; the sealed snapshot wrappers implement none of them, so the casts fail
            // outright rather than throwing NotSupportedException.)
            Assert.False(record.Tags is Dictionary<string, object?>);
            Assert.False(record.SpanEvents is List<ActivityEventRecord>);
            Assert.False(record.Links is List<ActivityLinkRecord>);
            Assert.False(record.Tags is IDictionary<string, object?>);
            Assert.False(record.Tags is IDictionary);
            Assert.False(record.SpanEvents is IList<ActivityEventRecord>);
            Assert.False(record.SpanEvents is IList);
            Assert.False(record.Links is IList<ActivityLinkRecord>);
            Assert.False(record.Links is IList);
        }

        // ---- B1 regression: the backing storage is not reachable through SyncRoot or casts ----

        [Fact]
        public void SnapshotBackingStorage_NotMutableThroughSyncRootOrInterfaceCasts()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.BackingLeak";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var activity = source.StartActivity("BackingLeakOperation");
            Assert.NotNull(activity);
            activity!.SetTag("order.id", 42);
            activity.AddEvent(new ActivityEvent("original.event"));
            activity.AddLink(new ActivityLink(new ActivityContext(
                ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None)));
            activity.Stop();

            var record = Assert.Single(telemetry.Activities);

            // B1 regression: the BCL ReadOnlyDictionary/ReadOnlyCollection wrappers implemented the
            // non-generic ICollection/IList/IDictionary interfaces, and their ICollection.SyncRoot
            // returned the actual backing Dictionary/List (the tag key/value views leaked it too).
            // The snapshot surfaces must not implement any mutable interface, so none of those
            // casts exist. These assertions fail against the old wrapper approach.
            Assert.False(record.Tags is ICollection);
            Assert.False(record.Tags is IDictionary);
            Assert.False(record.Tags is IDictionary<string, object?>);
            Assert.False(record.SpanEvents is ICollection);
            Assert.False(record.SpanEvents is IList);
            Assert.False(record.SpanEvents is IList<ActivityEventRecord>);
            Assert.False(record.Links is ICollection);
            Assert.False(record.Links is IList);
            Assert.False(record.Links is IList<ActivityLinkRecord>);
            Assert.False(record.Tags.Keys is ICollection);
            Assert.False(record.Tags.Keys is ICollection<string>);
            Assert.False(record.Tags.Values is ICollection);
            Assert.False(record.Tags.Values is ICollection<object?>);

            // Attempt every previously-leaking mutation path. The type checks above fail first if
            // a wrapper regression re-exposes a mutable interface; these conditional attempts are
            // a second layer — if the type checks are ever weakened and a cast succeeds, the
            // mutation below runs, and the integrity assertions that follow must still hold.
            if (record.Tags is ICollection tagsCollection && tagsCollection.SyncRoot is IDictionary tagsBacking)
            {
                tagsBacking["order.id"] = 999;
                tagsBacking.Add("intruder", 1);
            }
            if (record.Tags.Keys is ICollection keysCollection && keysCollection.SyncRoot is IDictionary keysBacking)
            {
                keysBacking["order.id"] = 999;
            }
            if (record.Tags.Values is ICollection valuesCollection && valuesCollection.SyncRoot is IDictionary valuesBacking)
            {
                valuesBacking["order.id"] = 999;
            }
            if (record.SpanEvents is ICollection eventsCollection && eventsCollection.SyncRoot is IList eventsBacking)
            {
                eventsBacking.Add(new ActivityEvent("intruder.event"));
            }
            if (record.Links is ICollection linksCollection && linksCollection.SyncRoot is IList linksBacking)
            {
                linksBacking.Add(new ActivityLink(default(ActivityContext)));
            }

            // The held snapshot entries are unaffected, and the key/value views still enumerate
            // the copied entries.
            Assert.Equal(42, record.Tags["order.id"]);
            Assert.Single(record.Tags);
            Assert.Equal("order.id", Assert.Single(record.Tags.Keys));
            Assert.Equal(42, Assert.Single(record.Tags.Values));
            Assert.Equal("original.event", Assert.Single(record.SpanEvents).Name);
            Assert.Single(record.Links);

            // A fresh collector read is unaffected too: the old leak corrupted the shared backing
            // storage, so every reader — including a fresh read — saw the mutation.
            var fresh = Assert.Single(telemetry.Activities);
            Assert.Equal(42, fresh.Tags["order.id"]);
            Assert.Single(fresh.Tags);
            Assert.Equal("original.event", Assert.Single(fresh.SpanEvents).Name);
            Assert.Single(fresh.Links);
        }

        // ---- B3 regression: emitter writes through the original structs cannot rewrite the snapshot ----

        [Fact]
        public void NestedTagEntries_OriginalEmittedStructs_CannotRewriteSnapshot()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.NestedEmitterIsolation";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            // Keep the original emitted structs: copying them into the snapshot shares their tag
            // backing (the runtime's TagsLinkedList), so a write through the original struct's
            // writable tag enumerator must not reach the stored snapshot entries (§4 decision d).
            var emittedEvent = new ActivityEvent("emitted.event", tags: new ActivityTagsCollection { ["event-tag"] = 42 });
            var emittedLink = new ActivityLink(
                new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None),
                new ActivityTagsCollection { ["link-tag"] = 42 });

            var activity = source.StartActivity("NestedEmitterIsolation");
            Assert.NotNull(activity);
            activity!.AddEvent(emittedEvent);
            activity.AddLink(emittedLink);
            activity.Stop();

            var record = Assert.Single(telemetry.Activities);

            // Rewrite the tag entries through the ORIGINAL structs' writable enumerator — the
            // emitter mutation path the reviewer probe reproduced on the installed runtime.
            RewriteFirstTag(emittedEvent.EnumerateTagObjects(), "emitter-event-rewritten", 99);
            RewriteFirstTag(emittedLink.EnumerateTagObjects(), "emitter-link-rewritten", 99);

            // The live structs really did change — the isolation assertions below must not pass
            // vacuously if the runtime ever stops sharing the backing with the emitted structs.
            Assert.Equal("emitter-event-rewritten", FirstTag(emittedEvent.Tags).Key);
            Assert.Equal("emitter-link-rewritten", FirstTag(emittedLink.Tags!).Key);

            // The held snapshot entries are unaffected: the tag entries were copied at stop.
            var capturedEvent = Assert.Single(record.SpanEvents);
            Assert.Equal("emitted.event", capturedEvent.Name);
            var eventTag = Assert.Single(capturedEvent.Tags);
            Assert.Equal("event-tag", eventTag.Key);
            Assert.Equal(42, eventTag.Value);

            var capturedLink = Assert.Single(record.Links);
            var linkTag = Assert.Single(capturedLink.Tags);
            Assert.Equal("link-tag", linkTag.Key);
            Assert.Equal(42, linkTag.Value);

            // A fresh collector read is unaffected too: the old leak corrupted the shared tag
            // backing, so every reader — including a fresh read — saw the emitter's write.
            var fresh = Assert.Single(telemetry.Activities);
            Assert.Equal("event-tag", Assert.Single(fresh.SpanEvents[0].Tags).Key);
            Assert.Equal(42, Assert.Single(fresh.SpanEvents[0].Tags).Value);
            Assert.Equal("link-tag", Assert.Single(fresh.Links[0].Tags).Key);
            Assert.Equal(42, Assert.Single(fresh.Links[0].Tags).Value);
        }

        // ---- B3 regression: the stored elements expose no writable tag path ----------------------

        [Fact]
        public void NestedTagEntries_SnapshotElements_ExposeNoWritableTagPath()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.NestedConsumerIsolation";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var activity = source.StartActivity("NestedConsumerIsolation");
            Assert.NotNull(activity);
            activity!.AddEvent(new ActivityEvent("consumer.event", tags: new ActivityTagsCollection { ["event-tag"] = 42 }));
            activity.AddLink(new ActivityLink(
                new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None),
                new ActivityTagsCollection { ["link-tag"] = 42 }));
            activity.Stop();

            var record = Assert.Single(telemetry.Activities);

            // The stored elements are SMALT's snapshot records, not the runtime structs (§4
            // decision d): the runtime structs' EnumerateTagObjects() returns an enumerator whose
            // Current is a writable reference into the shared tag backing — the consumer mutation
            // path the reviewer probe reproduced. The snapshot records expose no such member (a
            // compile-time guarantee of the element type) and their tag surfaces implement no
            // mutable interface, so no cast reaches a writable tag entry.
            var capturedEvent = Assert.IsType<ActivityEventRecord>(Assert.Single(record.SpanEvents));
            var capturedLink = Assert.IsType<ActivityLinkRecord>(Assert.Single(record.Links));

            Assert.False(capturedEvent.Tags is IDictionary<string, object?>);
            Assert.False(capturedEvent.Tags is IDictionary);
            Assert.False(capturedEvent.Tags is ICollection);
            Assert.False(capturedLink.Tags is IDictionary<string, object?>);
            Assert.False(capturedLink.Tags is IDictionary);
            Assert.False(capturedLink.Tags is ICollection);

            // Second layer (as in the top-level backing-leak test): the type checks above fail
            // first if a regression re-opens a mutable interface; if they are ever weakened and a
            // cast succeeds, the mutation below runs and the integrity assertions must still hold.
            if (capturedEvent.Tags is IDictionary<string, object?> mutableEventTags)
            {
                mutableEventTags["event-tag"] = 99;
                mutableEventTags.Add("intruder", 1);
            }
            if (capturedEvent.Tags is IDictionary eventTagsNonGeneric)
            {
                eventTagsNonGeneric["event-tag"] = 99;
            }
            if (capturedLink.Tags is IDictionary<string, object?> mutableLinkTags)
            {
                mutableLinkTags["link-tag"] = 99;
                mutableLinkTags.Add("intruder", 1);
            }
            if (capturedLink.Tags is IDictionary linkTagsNonGeneric)
            {
                linkTagsNonGeneric["link-tag"] = 99;
            }

            // The held snapshot entries are unaffected.
            Assert.Equal("event-tag", Assert.Single(capturedEvent.Tags).Key);
            Assert.Equal(42, Assert.Single(capturedEvent.Tags).Value);
            Assert.Equal("link-tag", Assert.Single(capturedLink.Tags).Key);
            Assert.Equal(42, Assert.Single(capturedLink.Tags).Value);

            // A fresh collector read is unaffected too: the old consumer-path write corrupted the
            // shared tag backing, so every reader — including a fresh read — saw the mutation.
            var fresh = Assert.Single(telemetry.Activities);
            Assert.Equal("event-tag", Assert.Single(fresh.SpanEvents[0].Tags).Key);
            Assert.Equal(42, Assert.Single(fresh.SpanEvents[0].Tags).Value);
            Assert.Equal("link-tag", Assert.Single(fresh.Links[0].Tags).Key);
            Assert.Equal(42, Assert.Single(fresh.Links[0].Tags).Value);
        }

        // ---- B4 regression: a recorded ambient parent's native Id is matched by the child's ParentId ----

        [Trait("RuntimeScope", "VersionPinned")]
        [Fact]
        public async Task RecordedAmbientParent_ChildSnapshotParentId_MatchesParentNativeId()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.RecordedParent";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            Activity.Current = null; // control the parent chain: the recorded parent below is the root
            try
            {
                // CreateActivity with an explicit W3C format avoids touching the process-wide
                // Activity.DefaultIdFormat, so parallel W3C and hierarchical tests are unaffected.
                var parent = source.CreateActivity("RecordedParent", ActivityKind.Internal, default(ActivityContext), idFormat: ActivityIdFormat.W3C);
                Assert.NotNull(parent);
                parent!.ActivityTraceFlags = ActivityTraceFlags.Recorded; // the native Id carries the Recorded bit
                parent.Start();
                // The Recorded bit independently of the other trace flags (portable); the full
                // byte is version-pinned: "-01" on .NET 10, "-03" (Recorded | RandomTraceId) on
                // .NET 11, where the runtime also stamps its generated root trace id.
                RuntimeBehaviorProbe.AssertRecordedBitSet(parent.Id!);
                Assert.EndsWith(RuntimeBehaviorProbe.RecordedRootIdSuffix, parent.Id);

                // The ambient parent flows across the await; the child inherits the Recorded bit.
                await Task.Yield();

                var child = source.StartActivity("RecordedChild");
                Assert.NotNull(child);
                Assert.Same(parent, child!.Parent);
                // Deliberately do not read child.ParentSpanId before Stop: that would populate the
                // runtime's parent-span-id cache ahead of capture — the caller-cached boundary
                // (§4), not the collector's capture order.
                child.Stop();
                parent.Stop();

                var records = telemetry.Activities;
                Assert.Equal(2, records.Count);
                var childRecord = Assert.Single(records, r => r.OperationName == "RecordedChild");
                var parentRecord = Assert.Single(records, r => r.OperationName == "RecordedParent");

                // B4: with ParentSpanId captured first, the runtime synthesised the child's
                // ParentId with "-00" flags even though the ambient parent's native Id carries
                // the Recorded bit (probe-reproduced on the installed runtime). Capturing
                // ParentId first takes the ambient branch and preserves the string match — on
                // both runtimes, because the ambient branch copies the parent's native Id
                // verbatim, RandomTraceId byte included.
                RuntimeBehaviorProbe.AssertRecordedBitSet(parentRecord.Id!);
                Assert.EndsWith(RuntimeBehaviorProbe.RecordedRootIdSuffix, parentRecord.Id);
                Assert.Equal(parentRecord.Id, childRecord.ParentId);
                // ParentSpanId stays consistent with the matched ParentId.
                Assert.Equal(parentRecord.SpanId, childRecord.ParentSpanId);
                Assert.Equal(parentRecord.TraceId, childRecord.TraceId);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- B4 qualification: a parseable W3C parent-id string is re-supplied by the runtime ----

        [Fact]
        public void W3CParentIdStringStart_CapturedParentId_IsRuntimeResynthesised()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.WireParentId";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            // A parseable W3C parent-id string is converted to a parent context by the runtime,
            // and the ParentId getter synthesises the parent ID with version byte "00" — so a
            // "01-…" input is captured as "00-…" with the flags preserved (probe-confirmed on the
            // installed runtime; §4). The snapshot records the runtime's supply, not a
            // byte-for-byte copy of the input string.
            const string wireId = "01-00f067aa0ba902b7e4587b212c7a2cd2-330e7816653af064-01";
            var activity = source.StartActivity("WireParentId", ActivityKind.Internal, wireId);
            Assert.NotNull(activity);
            activity!.Stop();

            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("00-00f067aa0ba902b7e4587b212c7a2cd2-330e7816653af064-01", record.ParentId);
            Assert.NotEqual(wireId, record.ParentId);
            Assert.Equal(ActivitySpanId.CreateFromString("330e7816653af064"), record.ParentSpanId);
        }

        // ---- B9 regression: a default-span context does not exclude the ambient parent ----------
        // The explicit-context guarantee is conditional on the context's span id: creation fills
        // the parent-span-id cache only for a NON-DEFAULT span id (Activity.cs:1228-1231), and
        // Start attaches Activity.Current as Parent only while both the parent-id and
        // parent-span-id caches are empty (Activity.cs:799-806). A default-span context therefore
        // leaves the ambient attachment possible; the context's trace id (filled at creation,
        // Activity.cs:1226) is kept either way.

        [Trait("RuntimeScope", "VersionPinned")]
        [Fact]
        public void DefaultSpanContext_AmbientParentAttaches_ContextTraceIdPreserved()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.DefaultSpanContext";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            Activity.Current = null; // control the parent chain: the no-ambient case below is a root
            try
            {
                var contextTraceId = ActivityTraceId.CreateRandom();
                var contextSpanId = ActivitySpanId.CreateRandom();
                var fullContext = new ActivityContext(contextTraceId, contextSpanId, ActivityTraceFlags.Recorded);
                var defaultSpanContext = new ActivityContext(contextTraceId, default, ActivityTraceFlags.Recorded);

                // D2: a default-span context with NO current activity — no parent-span-id cache
                // entry and no ambient Parent, so ParentId is null; the trace id is the context's.
                var noAmbient = source.CreateActivity("DefaultSpanNoAmbient", ActivityKind.Internal, defaultSpanContext, idFormat: ActivityIdFormat.W3C);
                Assert.NotNull(noAmbient);
                noAmbient!.Start();
                noAmbient.Stop();

                // The recorded W3C ambient parent (explicit format: no DefaultIdFormat mutation).
                var parent = source.CreateActivity("RecordedAmbientParent", ActivityKind.Internal, default(ActivityContext), idFormat: ActivityIdFormat.W3C);
                Assert.NotNull(parent);
                parent!.ActivityTraceFlags = ActivityTraceFlags.Recorded; // native Id carries the Recorded bit
                parent.Start();
                RuntimeBehaviorProbe.AssertRecordedBitSet(parent.Id!);
                Assert.EndsWith(RuntimeBehaviorProbe.RecordedRootIdSuffix, parent.Id);
                Assert.NotEqual(contextTraceId, parent.TraceId); // distinct ambient and context traces

                // D3: the same default-span context UNDER the live ambient parent — Start attaches
                // the ambient Parent (both caches empty at Start), in either child format. Without
                // a ParentSpanId pre-read the ParentId getter takes the ambient branch: the
                // captured ParentId is the ambient parent's native Id while the captured TraceId
                // stays the CONTEXT's trace id and ParentSpanId is the ambient parent's span id.
                var hierChild = source.CreateActivity("DefaultSpanHierChild", ActivityKind.Internal, defaultSpanContext, idFormat: ActivityIdFormat.Hierarchical);
                Assert.NotNull(hierChild);
                hierChild!.Start();
                Assert.Same(parent, hierChild.Parent); // the ambient parent attached despite the explicit context
                hierChild.Stop();

                var w3cChild = source.CreateActivity("DefaultSpanW3CChild", ActivityKind.Internal, defaultSpanContext, idFormat: ActivityIdFormat.W3C);
                Assert.NotNull(w3cChild);
                w3cChild!.Start();
                Assert.Same(parent, w3cChild.Parent);
                w3cChild.Stop();

                // D4 (the span-then-parent pre-read of the D3 scenario): the ParentSpanId read fills the
                // parent-span-id cache from the ambient parent, so ParentId is synthesised from
                // the CONTEXT's trace-id cache and the CONTEXT's parent trace flags (recorded at
                // creation, Activity.cs:1236) — "00-{contextTrace}-{ambientSpan}-01", not the
                // ambient native Id and not the "-00" flags of an ambient-parent start.
                var preReadChild = source.CreateActivity("DefaultSpanPreReadChild", ActivityKind.Internal, defaultSpanContext, idFormat: ActivityIdFormat.Hierarchical);
                Assert.NotNull(preReadChild);
                preReadChild!.Start();
                _ = preReadChild.ParentSpanId;
                var cachedParentId = preReadChild.ParentId;
                Assert.Equal($"00-{contextTraceId}-{parent.SpanId}-01", cachedParentId);
                preReadChild.Stop();

                // D1 contrast: a NON-DEFAULT context span id fills the parent-span-id cache at
                // creation, so Start does not attach the ambient parent — the synthesised
                // ParentId carries the context's trace, span and flags.
                var fullContextChild = source.CreateActivity("FullContextChild", ActivityKind.Internal, fullContext, idFormat: ActivityIdFormat.Hierarchical);
                Assert.NotNull(fullContextChild);
                fullContextChild!.Start();
                Assert.Null(fullContextChild.Parent); // the full context excludes the ambient parent
                fullContextChild.Stop();

                parent.Stop();

                var records = telemetry.Activities;
                Assert.Equal(6, records.Count);
                var parentRecord = Assert.Single(records, r => r.OperationName == "RecordedAmbientParent");
                RuntimeBehaviorProbe.AssertRecordedBitSet(parentRecord.Id!);
                Assert.EndsWith(RuntimeBehaviorProbe.RecordedRootIdSuffix, parentRecord.Id);

                var noAmbientRecord = Assert.Single(records, r => r.OperationName == "DefaultSpanNoAmbient");
                Assert.Null(noAmbientRecord.ParentId); // the qualified null case: no ambient parent to supply one
                Assert.Equal(contextTraceId, noAmbientRecord.TraceId);
                Assert.Equal(default, noAmbientRecord.ParentSpanId);

                foreach (var operationName in new[] { "DefaultSpanHierChild", "DefaultSpanW3CChild" })
                {
                    var childRecord = Assert.Single(records, r => r.OperationName == operationName);
                    Assert.Equal(parentRecord.Id, childRecord.ParentId); // the ambient native Id, flags included
                    Assert.Equal(contextTraceId, childRecord.TraceId); // the CONTEXT's trace, not the ambient parent's
                    Assert.NotEqual(parentRecord.TraceId, childRecord.TraceId);
                    Assert.Equal(parentRecord.SpanId, childRecord.ParentSpanId); // the ambient parent's span id
                }

                var preReadRecord = Assert.Single(records, r => r.OperationName == "DefaultSpanPreReadChild");
                Assert.Equal(cachedParentId, preReadRecord.ParentId); // the already-cached synthesised string, as-is
                Assert.Equal($"00-{contextTraceId}-{parentRecord.SpanId}-01", preReadRecord.ParentId);
                Assert.NotEqual(parentRecord.Id, preReadRecord.ParentId); // no ambient match after the span pre-read
                Assert.Equal(contextTraceId, preReadRecord.TraceId);
                Assert.Equal(parentRecord.SpanId, preReadRecord.ParentSpanId);

                var fullContextRecord = Assert.Single(records, r => r.OperationName == "FullContextChild");
                Assert.Equal($"00-{contextTraceId}-{contextSpanId}-01", fullContextRecord.ParentId);
                Assert.Equal(contextTraceId, fullContextRecord.TraceId);
                Assert.Equal(contextSpanId, fullContextRecord.ParentSpanId);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- B10 regression: the string->context conversion is format-conditional ---------------
        // A parseable W3C parent-id string is converted to a parent context only when the resolved
        // ID format is W3C (ActivityCreationOptions.cs:56-74; ActivitySource.cs:263-275). With an
        // explicit Hierarchical format the raw string is stored as the parent-id string
        // (Activity.cs:1221-1223) and TraceId/ParentSpanId parse it lazily (Activity.cs:1428-1432,
        // 980-984) — no version-byte normalisation.

        [Fact]
        public void W3CParentIdString_ForcedHierarchicalFormat_RawStringPreserved_LazyW3CIds()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.ForcedHierarchicalWireId";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            Activity.Current = null; // control the parent chain: these starts carry their own parent id
            try
            {
                const string wireId = "01-00f067aa0ba902b7e4587b212c7a2cd2-330e7816653af064-01";
                var wireTraceId = ActivityTraceId.CreateFromString("00f067aa0ba902b7e4587b212c7a2cd2");
                var wireSpanId = ActivitySpanId.CreateFromString("330e7816653af064");

                // E3: the explicit Hierarchical format skips the conversion — the raw "01-…"
                // string is captured as-is, while the W3C identifiers are still obtained from it.
                var raw = source.CreateActivity("ForcedHierarchicalRaw", ActivityKind.Internal, wireId, idFormat: ActivityIdFormat.Hierarchical);
                Assert.NotNull(raw);
                Assert.Equal(ActivityIdFormat.Hierarchical, raw!.IdFormat);
                raw.Start();
                raw.Stop();

                // E3 with a span-then-parent pre-read: the caches fill from the raw string, and
                // the already-stored parent-id string is returned unchanged under every pre-read.
                var preRead = source.CreateActivity("ForcedHierarchicalPreRead", ActivityKind.Internal, wireId, idFormat: ActivityIdFormat.Hierarchical);
                Assert.NotNull(preRead);
                preRead!.Start();
                _ = preRead.ParentSpanId;
                var cachedParentId = preRead.ParentId;
                Assert.Equal(wireId, cachedParentId); // no synthesis: the raw string is already stored
                preRead.Stop();

                // E1 contrast: an explicit W3C format resolves the same string to a context, so
                // the synthesised ParentId normalises the version byte to "00".
                var converted = source.CreateActivity("ExplicitW3CConverted", ActivityKind.Internal, wireId, idFormat: ActivityIdFormat.W3C);
                Assert.NotNull(converted);
                Assert.Equal(ActivityIdFormat.W3C, converted!.IdFormat);
                converted.Start();
                converted.Stop();

                var records = telemetry.Activities;
                Assert.Equal(3, records.Count);

                var rawRecord = Assert.Single(records, r => r.OperationName == "ForcedHierarchicalRaw");
                Assert.Equal(wireId, rawRecord.ParentId); // the raw string, version byte included
                Assert.NotEqual("00-00f067aa0ba902b7e4587b212c7a2cd2-330e7816653af064-01", rawRecord.ParentId);
                Assert.Equal(wireTraceId, rawRecord.TraceId); // lazily parsed from the raw string
                Assert.Equal(wireSpanId, rawRecord.ParentSpanId);

                var preReadRecord = Assert.Single(records, r => r.OperationName == "ForcedHierarchicalPreRead");
                Assert.Equal(cachedParentId, preReadRecord.ParentId);
                Assert.Equal(wireId, preReadRecord.ParentId);
                Assert.Equal(wireTraceId, preReadRecord.TraceId);
                Assert.Equal(wireSpanId, preReadRecord.ParentSpanId);

                var convertedRecord = Assert.Single(records, r => r.OperationName == "ExplicitW3CConverted");
                Assert.Equal("00-00f067aa0ba902b7e4587b212c7a2cd2-330e7816653af064-01", convertedRecord.ParentId);
                Assert.Equal(wireTraceId, convertedRecord.TraceId);
                Assert.Equal(wireSpanId, convertedRecord.ParentSpanId);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- B11 regression: D4 span-only pre-read synthesises with the CONTEXT's trace/flags ----
        // Under a default-span context the trace-id cache and the parent trace flags are recorded
        // at creation from the context (Activity.cs:1226, 1236), while a ParentSpanId-first
        // pre-read fills the parent-span-id cache from the ambient parent — so the synthesised
        // ParentId is "00-{contextTrace}-{ambientSpan}-01": the context's trace segment and the
        // context's flags, NOT the ambient native Id and NOT the "-00" flags of an ordinary
        // ambient-parent start. See DefaultSpanContext_AmbientParentAttaches_ContextTraceIdPreserved
        // for the case where ParentId is read after ParentSpanId.

        [Trait("RuntimeScope", "VersionPinned")]
        [Fact]
        public void DefaultSpanContext_SpanOnlyPreRead_SynthesisedParentIdCarriesContextTraceAndFlags()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.DefaultSpanContextSpanOnly";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            Activity.Current = null; // control the parent chain: the recorded parent below is the root
            try
            {
                var contextTraceId = ActivityTraceId.CreateRandom();
                var defaultSpanContext = new ActivityContext(contextTraceId, default, ActivityTraceFlags.Recorded);

                // The recorded W3C ambient parent (explicit format: no DefaultIdFormat mutation).
                var parent = source.CreateActivity("SpanOnlyAmbientParent", ActivityKind.Internal, default(ActivityContext), idFormat: ActivityIdFormat.W3C);
                Assert.NotNull(parent);
                parent!.ActivityTraceFlags = ActivityTraceFlags.Recorded; // native Id carries the Recorded bit
                parent.Start();
                RuntimeBehaviorProbe.AssertRecordedBitSet(parent.Id!);
                Assert.EndsWith(RuntimeBehaviorProbe.RecordedRootIdSuffix, parent.Id);
                Assert.NotEqual(contextTraceId, parent.TraceId); // distinct ambient and context traces

                // D4 in both child formats: a span-only pre-read (S) and a trace-then-span
                // pre-read (T→S) leave ParentId to be synthesised AT CAPTURE — the collector's
                // TraceId-first order reads the context's trace-id cache, and the synthesis
                // carries the context's parent trace flags recorded at creation.
                foreach (var format in new[] { ActivityIdFormat.Hierarchical, ActivityIdFormat.W3C })
                {
                    var spanOnly = source.CreateActivity($"SpanOnly{format}", ActivityKind.Internal, defaultSpanContext, idFormat: format);
                    Assert.NotNull(spanOnly);
                    spanOnly!.Start();
                    Assert.Same(parent, spanOnly.Parent); // the default-span context attached the ambient parent
                    _ = spanOnly.ParentSpanId; // fills the parent-span-id cache from the ambient parent
                    spanOnly.Stop();

                    var traceThenSpan = source.CreateActivity($"TraceThenSpan{format}", ActivityKind.Internal, defaultSpanContext, idFormat: format);
                    Assert.NotNull(traceThenSpan);
                    traceThenSpan!.Start();
                    _ = traceThenSpan.TraceId;
                    _ = traceThenSpan.ParentSpanId;
                    traceThenSpan.Stop();
                }

                parent.Stop();

                var records = telemetry.Activities;
                Assert.Equal(5, records.Count);
                var parentRecord = Assert.Single(records, r => r.OperationName == "SpanOnlyAmbientParent");
                RuntimeBehaviorProbe.AssertRecordedBitSet(parentRecord.Id!);
                Assert.EndsWith(RuntimeBehaviorProbe.RecordedRootIdSuffix, parentRecord.Id);

                foreach (var format in new[] { ActivityIdFormat.Hierarchical, ActivityIdFormat.W3C })
                {
                    foreach (var operationName in new[] { $"SpanOnly{format}", $"TraceThenSpan{format}" })
                    {
                        var childRecord = Assert.Single(records, r => r.OperationName == operationName);
                        // The context's trace segment and the context's "-01" flags with the
                        // ambient span — not the ambient native Id, and not "-00".
                        Assert.Equal($"00-{contextTraceId}-{parentRecord.SpanId}-01", childRecord.ParentId);
                        Assert.NotEqual(parentRecord.Id, childRecord.ParentId); // no ambient match after the span pre-read
                        Assert.Equal(contextTraceId, childRecord.TraceId); // the CONTEXT's trace, not the ambient parent's
                        Assert.Equal(parentRecord.SpanId, childRecord.ParentSpanId); // the ambient parent's span id
                    }
                }
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- B11 regression: a default-span context under a HIERARCHICAL ambient parent ----------
        // The ambient lookup gates on the direct parent's W3C format, so a hierarchical ambient
        // parent supplies its native Id while the parent-span identifier stays default — even
        // with a W3C grandparent further up, and even under a ParentSpanId pre-read (which fills
        // no cache when the parent is not W3C). The context's trace id, filled at creation, is
        // preserved either way.

        [Fact]
        public void DefaultSpanContext_HierarchicalAmbientParent_NativeIdMatch_ContextTracePreserved()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.DefaultSpanContextHierAmbient";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            Activity.Current = null; // control the parent chain: the grandparent below is the root
            try
            {
                var contextTraceId = ActivityTraceId.CreateRandom();
                var defaultSpanContext = new ActivityContext(contextTraceId, default, ActivityTraceFlags.Recorded);

                // W3C grandparent (Recorded) -> hierarchical parent -> default-span context child.
                var grandparent = source.CreateActivity("HierAmbientGrandparent", ActivityKind.Internal, default(ActivityContext), idFormat: ActivityIdFormat.W3C);
                Assert.NotNull(grandparent);
                grandparent!.ActivityTraceFlags = ActivityTraceFlags.Recorded;
                grandparent.Start();

                var hierParent = source.CreateActivity("HierAmbientParent", ActivityKind.Internal, default(ActivityContext), idFormat: ActivityIdFormat.Hierarchical);
                Assert.NotNull(hierParent);
                hierParent!.Start();
                Assert.Same(grandparent, hierParent.Parent);

                // D5 in both child formats, without and with a ParentSpanId pre-read.
                foreach (var format in new[] { ActivityIdFormat.Hierarchical, ActivityIdFormat.W3C })
                {
                    var noPreRead = source.CreateActivity($"HierAmbient{format}", ActivityKind.Internal, defaultSpanContext, idFormat: format);
                    Assert.NotNull(noPreRead);
                    noPreRead!.Start();
                    Assert.Same(hierParent, noPreRead.Parent); // the default-span context attached the ambient parent
                    noPreRead.Stop();

                    var spanPreRead = source.CreateActivity($"HierAmbientSpanPreRead{format}", ActivityKind.Internal, defaultSpanContext, idFormat: format);
                    Assert.NotNull(spanPreRead);
                    spanPreRead!.Start();
                    _ = spanPreRead.ParentSpanId; // fills no cache: the direct parent is not W3C
                    spanPreRead.Stop();
                }

                hierParent.Stop();
                grandparent.Stop();

                var records = telemetry.Activities;
                Assert.Equal(6, records.Count);
                var hierParentRecord = Assert.Single(records, r => r.OperationName == "HierAmbientParent");

                foreach (var format in new[] { ActivityIdFormat.Hierarchical, ActivityIdFormat.W3C })
                {
                    foreach (var operationName in new[] { $"HierAmbient{format}", $"HierAmbientSpanPreRead{format}" })
                    {
                        var childRecord = Assert.Single(records, r => r.OperationName == operationName);
                        // The hierarchical parent's native Id — the ambient match holds, and a
                        // span pre-read does not disturb it (no parent-span-id cache entry).
                        Assert.Equal(hierParentRecord.Id, childRecord.ParentId);
                        // The context's trace id is preserved; no ancestor walk to the grandparent.
                        Assert.Equal(contextTraceId, childRecord.TraceId);
                        Assert.NotEqual(grandparent.TraceId, childRecord.TraceId);
                        Assert.Equal(default, childRecord.ParentSpanId);
                    }
                }
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- B12 regression: the string->context conversion is a CREATION-OVERLOAD step ---------
        // SetParentId(string) applied post-creation stores the raw string regardless of the
        // activity's ID format (Activity.cs:676-699) — even an explicit-W3C activity keeps a
        // parseable "01-…" string as-is — `TraceId` is parsed and cached at `Start` for the W3C
        // format, `ParentSpanId` lazily. The same string passed to the W3C CreateActivity overload
        // is converted to a context at creation
        // (ActivitySource.cs:263-275) and captured as "00-…". W3C format alone does not determine
        // conversion.

        [Fact]
        public void SetParentIdAfterCreation_W3CFormat_RawStringPreserved_ConversionOnlyAtCreation()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.SetParentIdAfterCreation";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            Activity.Current = null; // control the parent chain: these starts carry their own parent id
            try
            {
                const string wireId = "01-00f067aa0ba902b7e4587b212c7a2cd2-330e7816653af064-01";
                var wireTraceId = ActivityTraceId.CreateFromString("00f067aa0ba902b7e4587b212c7a2cd2");
                var wireSpanId = ActivitySpanId.CreateFromString("330e7816653af064");

                // E4: an explicit-W3C activity created with NO parent, then SetParentId(string).
                var postCreation = source.CreateActivity("SetParentIdPostCreation", ActivityKind.Internal, default(ActivityContext), idFormat: ActivityIdFormat.W3C);
                Assert.NotNull(postCreation);
                Assert.Equal(ActivityIdFormat.W3C, postCreation!.IdFormat);
                postCreation.SetParentId(wireId);
                postCreation.Start();
                postCreation.Stop();

                // E4 with a span-then-parent pre-read: the stored raw string is returned as-is.
                var preRead = source.CreateActivity("SetParentIdPreRead", ActivityKind.Internal, default(ActivityContext), idFormat: ActivityIdFormat.W3C);
                Assert.NotNull(preRead);
                preRead!.SetParentId(wireId);
                preRead.Start();
                _ = preRead.ParentSpanId;
                var cachedParentId = preRead.ParentId;
                Assert.Equal(wireId, cachedParentId); // no synthesis: the raw string is already stored
                preRead.Stop();

                // E1 contrast: the SAME string passed to the W3C creation overload is converted
                // to a context at creation — the synthesised ParentId normalises the version byte.
                var converted = source.CreateActivity("CreationOverloadConverted", ActivityKind.Internal, wireId, idFormat: ActivityIdFormat.W3C);
                Assert.NotNull(converted);
                Assert.Equal(ActivityIdFormat.W3C, converted!.IdFormat);
                converted.Start();
                converted.Stop();

                var records = telemetry.Activities;
                Assert.Equal(3, records.Count);

                var postCreationRecord = Assert.Single(records, r => r.OperationName == "SetParentIdPostCreation");
                Assert.Equal(wireId, postCreationRecord.ParentId); // the raw "01-…" string, version byte included
                Assert.NotEqual("00-00f067aa0ba902b7e4587b212c7a2cd2-330e7816653af064-01", postCreationRecord.ParentId);
                Assert.Equal(wireTraceId, postCreationRecord.TraceId); // parsed and cached at Start from the stored string (W3C format)
                Assert.Equal(wireSpanId, postCreationRecord.ParentSpanId);

                var preReadRecord = Assert.Single(records, r => r.OperationName == "SetParentIdPreRead");
                Assert.Equal(cachedParentId, preReadRecord.ParentId);
                Assert.Equal(wireId, preReadRecord.ParentId);
                Assert.Equal(wireTraceId, preReadRecord.TraceId);
                Assert.Equal(wireSpanId, preReadRecord.ParentSpanId);

                var convertedRecord = Assert.Single(records, r => r.OperationName == "CreationOverloadConverted");
                Assert.Equal("00-00f067aa0ba902b7e4587b212c7a2cd2-330e7816653af064-01", convertedRecord.ParentId);
                Assert.Equal(wireTraceId, convertedRecord.TraceId);
                Assert.Equal(wireSpanId, convertedRecord.ParentSpanId);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- B5 regression: null-key nested tags must not abort the capture ----------------------
        // Three reproduction paths (all stopped successfully before the dictionary-copy mechanism
        // was introduced; the dictionary indexer threw ArgumentNullException on the null key,
        // dropping the ENTIRE snapshot and leaving Activity.Current pointing at the stopped
        // activity, because Stop restores Current only after the stop dispatch returns).

        [Fact]
        public void NullKeyExceptionTag_DoesNotAbortCapture()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.NullKeyExceptionTag";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            try
            {
                var activity = source.StartActivity("NullKeyException");
                Assert.NotNull(activity);
                // AddException's TagList path permits null keys (TagList does no validation, and
                // the internal ActivityEvent(ref TagList) constructor copies the entries verbatim).
                activity!.AddException(new InvalidOperationException("example"),
                    new TagList { default(KeyValuePair<string, object?>), { "valid", 42 } });

                // The live event really carries the null-key entry — the skip assertions below
                // must not pass vacuously.
                var liveEvent = Assert.Single(activity.Events);
                Assert.Contains(liveEvent.Tags, t => t.Key is null);

                activity.Stop();

                // Stop completed: Current was restored (the abort left it on the stopped activity).
                Assert.NotSame(activity, Activity.Current);

                var record = Assert.Single(telemetry.Activities);
                var capturedEvent = Assert.Single(record.SpanEvents);
                Assert.Equal("exception", capturedEvent.Name);
                // The null-key entry is skipped; the valid entries survive (§4 null-key decision).
                Assert.DoesNotContain(capturedEvent.Tags, t => t.Key is null);
                Assert.Equal(42, capturedEvent.Tags["valid"]);
                Assert.True(capturedEvent.Tags.ContainsKey("exception.message"));
                Assert.True(capturedEvent.Tags.ContainsKey("exception.stacktrace"));
                Assert.True(capturedEvent.Tags.ContainsKey("exception.type"));
                Assert.Equal(4, capturedEvent.Tags.Count);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        [Fact]
        public void NullKeyEventTag_DoesNotAbortCapture()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.NullKeyEventTag";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            try
            {
                var activity = source.StartActivity("NullKeyEvent");
                Assert.NotNull(activity);
                var emitted = new ActivityEvent("nullkey.event",
                    tags: new ActivityTagsCollection { ["valid"] = 42, ["unset"] = 0 });
                activity!.AddEvent(emitted);

                // Default the second tag slot through the runtime's writable tag enumerator — a
                // null-key entry the construction paths cannot produce (ActivityTagsCollection
                // rejects null keys), but the shared backing permits after construction.
                var tags = emitted.EnumerateTagObjects();
                Assert.True(tags.MoveNext());
                Assert.True(tags.MoveNext());
                tags.Current = default;
                Assert.Contains(emitted.Tags, t => t.Key is null);

                activity.Stop();
                Assert.NotSame(activity, Activity.Current);

                var record = Assert.Single(telemetry.Activities);
                var capturedEvent = Assert.Single(record.SpanEvents);
                Assert.Equal("nullkey.event", capturedEvent.Name);
                Assert.DoesNotContain(capturedEvent.Tags, t => t.Key is null);
                var tag = Assert.Single(capturedEvent.Tags);
                Assert.Equal("valid", tag.Key);
                Assert.Equal(42, tag.Value);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        [Fact]
        public void NullKeyLinkTag_DoesNotAbortCapture()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.NullKeyLinkTag";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            try
            {
                var activity = source.StartActivity("NullKeyLink");
                Assert.NotNull(activity);
                var emitted = new ActivityLink(
                    new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None),
                    new ActivityTagsCollection { ["valid"] = 42, ["unset"] = 0 });
                activity!.AddLink(emitted);

                // The link reproduction path: default the second tag slot through the writable
                // enumerator of the original emitted struct.
                var tags = emitted.EnumerateTagObjects();
                Assert.True(tags.MoveNext());
                Assert.True(tags.MoveNext());
                tags.Current = default;
                Assert.Contains(emitted.Tags!, t => t.Key is null);

                activity.Stop();
                Assert.NotSame(activity, Activity.Current);

                var record = Assert.Single(telemetry.Activities);
                var capturedLink = Assert.Single(record.Links);
                Assert.DoesNotContain(capturedLink.Tags, t => t.Key is null);
                var tag = Assert.Single(capturedLink.Tags);
                Assert.Equal("valid", tag.Key);
                Assert.Equal(42, tag.Value);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- Edge matrix: activity-level tag keys — null skipped, empty preserved ---------------

        [Fact]
        public void NullKeyActivityTags_Skipped_EmptyKeyPreserved()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.NullKeyActivityTags";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            try
            {
                var activity = source.StartActivity("NullKeyActivityTags");
                Assert.NotNull(activity);
                // AddTag does no key validation, so null keys reach TagObjects directly.
                activity!.AddTag(null!, "null-key-value");
                activity.AddTag(null!, null); // a defaulted KeyValuePair entry
                activity.AddTag("valid", 42);
                activity.AddTag("", "empty-key"); // an empty key is a valid dictionary key — kept
                Assert.Equal(4, activity.TagObjects.Count());

                activity.Stop();
                Assert.NotSame(activity, Activity.Current);

                var record = Assert.Single(telemetry.Activities);
                Assert.DoesNotContain(record.Tags, t => t.Key is null);
                Assert.Equal(2, record.Tags.Count);
                Assert.Equal(42, record.Tags["valid"]);
                Assert.Equal("empty-key", record.Tags[""]);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- §4(d) correction: AddException CAN supply duplicate event tag keys -----------------

        [Fact]
        public void AddExceptionDuplicateTagKeys_CollapseToLastValue()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.ExceptionDuplicateKeys";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var activity = source.StartActivity("ExceptionDuplicateKeys");
            Assert.NotNull(activity);
            // ActivityTagsCollection rejects duplicate keys, but AddException's TagList bypasses
            // it: the live exception event really carries the key twice.
            activity!.AddException(new InvalidOperationException("example"),
                new TagList { { "code", 1 }, { "code", 2 } });
            var liveEvent = Assert.Single(activity.Events);
            Assert.Equal(2, liveEvent.Tags.Count(t => t.Key == "code"));

            activity.Stop();

            var record = Assert.Single(telemetry.Activities);
            var capturedEvent = Assert.Single(record.SpanEvents);
            Assert.Equal("exception", capturedEvent.Name);
            // The last-wins collapse (§4 decision a) handles the duplicates correctly.
            Assert.Equal(2, capturedEvent.Tags["code"]);
            Assert.Equal(1, capturedEvent.Tags.Count(t => t.Key == "code"));
            Assert.True(capturedEvent.Tags.ContainsKey("exception.message"));
        }

        // ---- B6/B7 regression: mixed-format capture — pre-read modes and the trace segment ----

        [Trait("RuntimeScope", "VersionPinned")]
        [Fact]
        public void MixedFormatChildOfW3CParent_TraceSegmentPreserved_InAllPreReadModes()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.MixedFormats";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            Activity.Current = null; // control the parent chain: the W3C parent below is the root
            try
            {
                // Explicit id formats avoid touching the process-wide Activity.DefaultIdFormat,
                // so parallel W3C and hierarchical tests are unaffected.
                var parent = source.CreateActivity("W3CParent", ActivityKind.Internal, default(ActivityContext), idFormat: ActivityIdFormat.W3C);
                Assert.NotNull(parent);
                parent!.ActivityTraceFlags = ActivityTraceFlags.Recorded; // native Id carries the Recorded bit
                parent.Start();
                RuntimeBehaviorProbe.AssertRecordedBitSet(parent.Id!);
                Assert.EndsWith(RuntimeBehaviorProbe.RecordedRootIdSuffix, parent.Id);

                // Mode 0: no caller pre-read — the ambient ParentId branch supplies the parent's
                // native Id, including the recorded flags.
                var child0 = source.CreateActivity("HierarchicalChild0", ActivityKind.Internal, default(ActivityContext), idFormat: ActivityIdFormat.Hierarchical);
                Assert.NotNull(child0);
                child0!.Start();
                child0.Stop();

                // Mode 1: the caller pre-reads ParentSpanId only — the runtime's parent-span-id
                // cache is populated ahead of capture while the hierarchical child's trace-id
                // cache is still null, so ParentId is synthesised at capture.
                var child1 = source.CreateActivity("HierarchicalChild1", ActivityKind.Internal, default(ActivityContext), idFormat: ActivityIdFormat.Hierarchical);
                Assert.NotNull(child1);
                child1!.Start();
                _ = child1.ParentSpanId;
                child1.Stop();

                // Mode 2: the caller pre-reads ParentSpanId and TraceId.
                var child2 = source.CreateActivity("HierarchicalChild2", ActivityKind.Internal, default(ActivityContext), idFormat: ActivityIdFormat.Hierarchical);
                Assert.NotNull(child2);
                child2!.Start();
                _ = child2.ParentSpanId;
                _ = child2.TraceId;
                child2.Stop();

                // Mode 3 (B7): the caller pre-reads ParentSpanId and THEN ParentId. The ParentId
                // read caches the synthesised string while the hierarchical child's trace-id cache
                // is still empty — "00--{span}-00", an empty trace segment. Capture preserves that
                // already-cached string as-is; reading TraceId first at capture cannot repair it.
                var child3 = source.CreateActivity("HierarchicalChild3", ActivityKind.Internal, default(ActivityContext), idFormat: ActivityIdFormat.Hierarchical);
                Assert.NotNull(child3);
                child3!.Start();
                _ = child3.ParentSpanId;
                var cachedParentId = child3.ParentId;
                Assert.Equal($"00--{parent.SpanId}-00", cachedParentId); // empty trace segment
                child3.Stop();
                Assert.Same(parent, Activity.Current); // Stop completes; the ambient parent is restored

                parent.Stop();

                var records = telemetry.Activities;
                Assert.Equal(5, records.Count);
                var parentRecord = Assert.Single(records, r => r.OperationName == "W3CParent");
                RuntimeBehaviorProbe.AssertRecordedBitSet(parentRecord.Id!);
                Assert.EndsWith(RuntimeBehaviorProbe.RecordedRootIdSuffix, parentRecord.Id);

                var c0 = Assert.Single(records, r => r.OperationName == "HierarchicalChild0");
                Assert.Equal(parentRecord.Id, c0.ParentId); // full ambient match, flags included
                Assert.Equal(parentRecord.TraceId, c0.TraceId);
                Assert.Equal(parentRecord.SpanId, c0.ParentSpanId);
                Assert.Equal(default, c0.SpanId); // hierarchical: own W3C span id is default

                // B6: with ParentSpanId pre-read, the synthesised ParentId must carry the trace
                // segment — the regression synthesised "00--{span}-00" because the collector read
                // TraceId after ParentId. Reading TraceId first populates the cache the
                // synthesising branch reads.
                var c1 = Assert.Single(records, r => r.OperationName == "HierarchicalChild1");
                Assert.Equal($"00-{parentRecord.TraceId}-{parentRecord.SpanId}-00", c1.ParentId);
                Assert.Equal(parentRecord.TraceId, c1.TraceId);
                Assert.Equal(parentRecord.SpanId, c1.ParentSpanId);
                Assert.Equal(default, c1.SpanId);
                // The documented caller-cached boundary: the synthesised flags are "-00", not the
                // ambient parent's "-01" — the collector does not repair an already-cached supply.
                Assert.NotEqual(parentRecord.Id, c1.ParentId);

                var c2 = Assert.Single(records, r => r.OperationName == "HierarchicalChild2");
                Assert.Equal(c1.ParentId, c2.ParentId); // the same synthesised supply
                Assert.Equal(parentRecord.TraceId, c2.TraceId);
                Assert.Equal(parentRecord.SpanId, c2.ParentSpanId);

                // B7: the already-cached ParentId string is preserved as-is — the empty trace
                // segment the caller cached is NOT repaired by the TraceId-first capture order.
                var c3 = Assert.Single(records, r => r.OperationName == "HierarchicalChild3");
                Assert.Equal(cachedParentId, c3.ParentId);
                Assert.Equal($"00--{parentRecord.SpanId}-00", c3.ParentId);
                Assert.Equal(parentRecord.TraceId, c3.TraceId); // capture still reads TraceId first
                Assert.Equal(parentRecord.SpanId, c3.ParentSpanId); // from the already-populated parent-span-id cache (the caller's pre-read), not parsed from the cached ParentId string
                Assert.Equal(default, c3.SpanId);
                Assert.NotEqual(parentRecord.Id, c3.ParentId); // no ambient match, no cache repair
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- Capture-order walk: caller pre-reads of the child's OWN ids are harmless -----------

        [Trait("RuntimeScope", "VersionPinned")]
        [Fact]
        public void CallerPreCachedOwnIds_DoNotDisturbAmbientParentMatch()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.PreCachedOwnIds";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            Activity.Current = null; // control the parent chain: the recorded parent below is the root
            try
            {
                var parent = source.CreateActivity("RecordedParent", ActivityKind.Internal, default(ActivityContext), idFormat: ActivityIdFormat.W3C);
                Assert.NotNull(parent);
                parent!.ActivityTraceFlags = ActivityTraceFlags.Recorded;
                parent.Start();

                var child = source.StartActivity("PreCachedChild");
                Assert.NotNull(child);
                Assert.Same(parent, child!.Parent);
                // The capture-order walk: TraceId, SpanId, Id and ParentId read the activity's own
                // fields (or take the ambient ParentId branch, caching the correct native Id) —
                // none populates the parent-span-id cache, so the ambient match must survive.
                // Only a ParentSpanId pre-read is the documented caller-cached boundary.
                _ = child.TraceId;
                _ = child.SpanId;
                _ = child.Id;
                _ = child.ParentId;
                child.Stop();
                parent.Stop();

                var records = telemetry.Activities;
                Assert.Equal(2, records.Count);
                var childRecord = Assert.Single(records, r => r.OperationName == "PreCachedChild");
                var parentRecord = Assert.Single(records, r => r.OperationName == "RecordedParent");
                RuntimeBehaviorProbe.AssertRecordedBitSet(parentRecord.Id!);
                Assert.EndsWith(RuntimeBehaviorProbe.RecordedRootIdSuffix, parentRecord.Id);
                Assert.Equal(parentRecord.Id, childRecord.ParentId);
                Assert.Equal(parentRecord.SpanId, childRecord.ParentSpanId);
                Assert.Equal(parentRecord.TraceId, childRecord.TraceId);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- Edge matrix: format mixes under a hierarchical ambient parent ----------------------

        [Fact]
        public void HierarchicalAmbientParent_FormatMixes_AndParentSpanIdPreRead()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.HierarchicalAmbientMixes";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            Activity.Current = null; // control the parent chain
            try
            {
                var parent = source.StartActivity("HierarchicalParent", ActivityKind.Internal, "1.2");
                Assert.NotNull(parent);
                Assert.Equal(ActivityIdFormat.Hierarchical, parent!.IdFormat);

                // A W3C child of a hierarchical ambient parent (explicit format): the ambient
                // ParentId branch supplies the parent's native hierarchical Id — no W3C
                // synthesis — and the parent span id stays default (the parent is not W3C).
                var w3cChild = source.CreateActivity("W3CChild", ActivityKind.Internal, default(ActivityContext), idFormat: ActivityIdFormat.W3C);
                Assert.NotNull(w3cChild);
                w3cChild!.Start();
                Assert.Same(parent, w3cChild.Parent);
                w3cChild.Stop();

                // A hierarchical child whose ParentSpanId the caller pre-reads: the getter finds
                // no W3C parent, caches nothing, and the ambient match survives — the
                // caller-cached boundary only bites when the parent is W3C.
                var hierarchicalChild = source.CreateActivity("HierarchicalChild", ActivityKind.Internal, default(ActivityContext), idFormat: ActivityIdFormat.Hierarchical);
                Assert.NotNull(hierarchicalChild);
                hierarchicalChild!.Start();
                _ = hierarchicalChild.ParentSpanId;
                hierarchicalChild.Stop();

                parent.Stop();

                var records = telemetry.Activities;
                Assert.Equal(3, records.Count);
                var parentRecord = Assert.Single(records, r => r.OperationName == "HierarchicalParent");
                Assert.Equal(default, parentRecord.TraceId);
                Assert.Equal("1.2", parentRecord.ParentId);

                var w3cRecord = Assert.Single(records, r => r.OperationName == "W3CChild");
                Assert.Equal(parentRecord.Id, w3cRecord.ParentId); // the hierarchical native Id
                Assert.Equal(default, w3cRecord.ParentSpanId);
                Assert.NotEqual(default, w3cRecord.TraceId); // its own random W3C trace
                Assert.NotEqual(parentRecord.TraceId, w3cRecord.TraceId);

                var hierarchicalRecord = Assert.Single(records, r => r.OperationName == "HierarchicalChild");
                Assert.Equal(parentRecord.Id, hierarchicalRecord.ParentId); // match survives the pre-read
                Assert.Equal(default, hierarchicalRecord.ParentSpanId);
                Assert.Equal(default, hierarchicalRecord.TraceId);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // ---- Edge matrix: tagless/default collections, null name, default status ----------------

        [Fact]
        public void TaglessEventsAndLinks_DefaultStatus_CapturedAsEmptySurfaces()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.TaglessDefaults";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            var activity = source.StartActivity("TaglessDefaults");
            Assert.NotNull(activity);
            activity!.AddEvent(new ActivityEvent("tagless.event")); // no tags
            activity.AddEvent(new ActivityEvent(null!, timestamp: default)); // null name, default timestamp
            activity.AddLink(new ActivityLink(default)); // default context, null tags
            activity.AddLink(new ActivityLink(
                new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None),
                new ActivityTagsCollection())); // an empty tags collection
            // No SetStatus: the default status is Unset with a null description.
            activity.Stop();

            var record = Assert.Single(telemetry.Activities);

            Assert.Equal(ActivityStatusCode.Unset, record.Status);
            Assert.Null(record.StatusDescription);
            Assert.Empty(record.Tags); // the activity itself is tagless

            Assert.Equal(2, record.SpanEvents.Count);
            Assert.Equal("tagless.event", record.SpanEvents[0].Name);
            Assert.Empty(record.SpanEvents[0].Tags);
            // The ActivityEvent CONSTRUCTOR normalises a null name to the empty string and a
            // default timestamp to the construction time; the snapshot records the runtime's
            // supply. A defaulted struct bypasses that normalisation — see
            // DefaultActivityEvent_InheritedNullName_PreservedAsSupplied.
            Assert.Equal("", record.SpanEvents[1].Name);
            Assert.NotEqual(default, record.SpanEvents[1].Timestamp);
            Assert.Empty(record.SpanEvents[1].Tags);

            Assert.Equal(2, record.Links.Count);
            Assert.Equal(default, record.Links[0].Context);
            Assert.Empty(record.Links[0].Tags); // null runtime Tags → an empty dictionary
            Assert.Empty(record.Links[1].Tags);
        }

        // ---- §4(d) note: AddEvent(default) bypasses the constructor's normalisation -----------

        [Fact]
        public void DefaultActivityEvent_InheritedNullName_PreservedAsSupplied()
        {
            const string name = "SMALT.Tests.ActivitySnapshot.DefaultEvent";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource(name));
            using var source = new ActivitySource(name);

            Activity? incoming = Activity.Current;
            Activity.Current = null; // control the parent chain so the restoration assert is exact
            try
            {
                var activity = source.StartActivity("DefaultEvent");
                Assert.NotNull(activity);
                // default(ActivityEvent) bypasses the constructor that normalises a null name to
                // the empty string and a default timestamp to the construction time: the runtime
                // supplies a null name and a default timestamp.
                activity!.AddEvent(default);
                activity.Stop();
                Assert.Null(Activity.Current); // Current was explicitly cleared before Start; Stop restores that null (incoming is restored in finally)

                var record = Assert.Single(telemetry.Activities);
                var captured = Assert.Single(record.SpanEvents);
                // Inherited runtime behaviour, not a capture regression: the snapshot preserves
                // the runtime's null name even though ActivityEventRecord.Name is non-nullable.
                Assert.Null(captured.Name);
                Assert.Equal(default, captured.Timestamp);
                Assert.Empty(captured.Tags);
            }
            finally
            {
                Activity.Current = incoming;
            }
        }

        // Rewrites the first tag entry through the runtime's writable tag enumerator (the B3
        // mutation mechanism: Activity.Enumerator<T>.Current is a writable ref into the backing).
        private static void RewriteFirstTag(Activity.Enumerator<KeyValuePair<string, object?>> enumerator, string key, object? value)
        {
            Assert.True(enumerator.MoveNext());
            enumerator.Current = new KeyValuePair<string, object?>(key, value);
        }

        private static KeyValuePair<string, object?> FirstTag(IEnumerable<KeyValuePair<string, object?>> tags)
        {
            using var enumerator = tags.GetEnumerator();
            Assert.True(enumerator.MoveNext());
            return enumerator.Current;
        }
    }
}
