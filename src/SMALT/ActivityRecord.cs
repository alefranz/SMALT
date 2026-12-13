using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SMALT
{
    /// <summary>
    /// A snapshot of an activity that completed (stopped) during capture. The entries are copied
    /// at the stop boundary; tag values remain shared references with the caller (the recorded
    /// value-sharing boundary, docs/design/api-decision.md §4). The collection surfaces implement
    /// only the read-only collection interfaces — no mutable interface, generic or non-generic, is
    /// implemented, so no cast or <c>SyncRoot</c> path reaches the backing storage (§4, decision c).
    /// </summary>
    public sealed class ActivityRecord
    {
        internal ActivityRecord(
            string sourceName,
            string operationName,
            string displayName,
            ActivityKind kind,
            ActivityStatusCode status,
            string? statusDescription,
            DateTime startTimeUtc,
            TimeSpan duration,
            ActivityTraceId traceId,
            string? traceState,
            ActivitySpanId spanId,
            ActivitySpanId parentSpanId,
            string? parentId,
            string id,
            IReadOnlyDictionary<string, object?> tags,
            IReadOnlyDictionary<string, string?> baggage,
            IReadOnlyList<ActivityEventRecord> spanEvents,
            IReadOnlyList<ActivityLinkRecord> links)
        {
            SourceName = sourceName;
            OperationName = operationName;
            DisplayName = displayName;
            Kind = kind;
            Status = status;
            StatusDescription = statusDescription;
            StartTimeUtc = startTimeUtc;
            Duration = duration;
            TraceId = traceId;
            TraceState = traceState;
            SpanId = spanId;
            ParentSpanId = parentSpanId;
            ParentId = parentId;
            Id = id;
            Tags = tags;
            Baggage = baggage;
            SpanEvents = spanEvents;
            Links = links;
        }

        /// <summary>The name of the <see cref="ActivitySource"/> the activity was emitted from.</summary>
        public string SourceName { get; }

        /// <summary>The operation name the activity was started with.</summary>
        public string OperationName { get; }

        /// <summary>The display name of the activity at stop time; defaults to the operation name when not set.</summary>
        public string DisplayName { get; }

        /// <summary>The kind of the activity (for example <see cref="ActivityKind.Internal"/> or <see cref="ActivityKind.Server"/>).</summary>
        public ActivityKind Kind { get; }

        /// <summary>The status code set on the activity at stop time.</summary>
        public ActivityStatusCode Status { get; }

        /// <summary>The status description set on the activity at stop time, or <see langword="null"/> when none was set.</summary>
        public string? StatusDescription { get; }

        /// <summary>The UTC start time of the activity.</summary>
        public DateTime StartTimeUtc { get; }

        /// <summary>The duration of the activity (end time minus start time) as recorded at stop.</summary>
        public TimeSpan Duration { get; }

        /// <summary>The trace identifier of the activity.</summary>
        public ActivityTraceId TraceId { get; }

        /// <summary>The W3C trace state from <see cref="Activity.TraceStateString"/> at stop, or <see langword="null"/> if absent.</summary>
        public string? TraceState { get; }

        /// <summary>The span identifier of the activity.</summary>
        public ActivitySpanId SpanId { get; }

        /// <summary>
        /// The span identifier of the parent activity as supplied by the runtime at stop, or the
        /// default value when the runtime has no W3C parent span id to supply. The collector
        /// captures the runtime-supplied value without repairing caller-cached values; the read
        /// order is <c>TraceId</c>, <c>ParentId</c>, <c>ParentSpanId</c>.
        /// </summary>
        public ActivitySpanId ParentSpanId { get; }

        /// <summary>
        /// The parent ID string supplied by the runtime (<see cref="Activity.ParentId"/>) at stop,
        /// or <see langword="null"/> when the runtime has no parent supply. The collector captures
        /// the runtime-supplied string verbatim, including any caller-cached value.
        /// </summary>
        public string? ParentId { get; }

        /// <summary>
        /// The activity's native ID string (<see cref="Activity.Id"/>) captured at stop: the W3C ID
        /// (<c>00-{traceId}-{spanId}-{flags}</c>) for a W3C activity, or the hierarchical ID for a
        /// hierarchical activity.
        /// </summary>
        public string Id { get; }

        /// <summary>
        /// The tags set on the activity, copied at stop time. Duplicate keys collapse to the last
        /// value per key (§4 decision); null-key entries — which the runtime permits — are skipped,
        /// so one malformed entry does not abort the capture (§4 null-key decision). The entries
        /// are copied; the tag values remain shared references with the caller. The surface
        /// implements only <see cref="IReadOnlyDictionary{TKey, TValue}"/>; no mutable dictionary
        /// interface is reachable.
        /// </summary>
        public IReadOnlyDictionary<string, object?> Tags { get; }

        /// <summary>
        /// Baggage visible at stop, including inherited items. The first entry for each key
        /// wins, matching <see cref="Activity.GetBaggageItem"/>. Null keys are skipped.
        /// </summary>
        public IReadOnlyDictionary<string, string?> Baggage { get; }

        /// <summary>
        /// The span events added to the activity, copied at stop time into <see cref="ActivityEventRecord"/>
        /// entries (§4 decision d): each entry's tag entries are copied into a read-only dictionary,
        /// isolated from writes through the emitter's original structs, while the tag values remain
        /// shared references with the caller (§4 value-sharing boundary). The surface implements only
        /// <see cref="IReadOnlyList{T}"/>; no mutable list interface is reachable.
        /// </summary>
        public IReadOnlyList<ActivityEventRecord> SpanEvents { get; }

        /// <summary>
        /// The links added to the activity, copied at stop time into <see cref="ActivityLinkRecord"/>
        /// entries (§4 decision d): each entry's tag entries are copied into a read-only dictionary,
        /// isolated from writes through the emitter's original structs, while the tag values remain
        /// shared references with the caller (§4 value-sharing boundary). The surface implements only
        /// <see cref="IReadOnlyList{T}"/>; no mutable list interface is reachable.
        /// </summary>
        public IReadOnlyList<ActivityLinkRecord> Links { get; }
    }
}
