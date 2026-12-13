using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SMALT
{
    /// <summary>
    /// A read-only snapshot of an <see cref="Activity"/> captured when it stopped.
    /// </summary>
    /// <remarks>
    /// Tags, events, and links are copied at stop time into read-only snapshot collections.
    /// Reference-type tag values remain shared references with the caller.
    /// </remarks>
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

        /// <summary>The parent span identifier supplied by the runtime at stop time.</summary>
        /// <remarks>
        /// Returns the runtime-supplied <see cref="Activity.ParentSpanId"/> value (or the default
        /// value when no W3C parent span identifier is present) without modifying caller-cached
        /// values.
        /// </remarks>
        public ActivitySpanId ParentSpanId { get; }

        /// <summary>
        /// The parent identifier string supplied by the runtime (<see cref="Activity.ParentId"/>)
        /// at stop time, or <see langword="null"/> when none is present.
        /// </summary>
        /// <remarks>
        /// Captures the runtime-supplied string verbatim, including any caller-cached value.
        /// </remarks>
        public string? ParentId { get; }

        /// <summary>The native identifier string (<see cref="Activity.Id"/>) captured at stop time.</summary>
        /// <remarks>
        /// Holds the W3C identifier (<c>00-{traceId}-{spanId}-{flags}</c>) for W3C activities, or
        /// the hierarchical identifier for hierarchical activities.
        /// </remarks>
        public string Id { get; }

        /// <summary>The tags set on the activity, copied at stop time.</summary>
        /// <remarks>
        /// Duplicate keys collapse to the last value per key, and <see langword="null"/>-key entries
        /// are skipped. Tag entries are copied into a read-only dictionary, while reference-type
        /// tag values remain shared references with the caller.
        /// </remarks>
        public IReadOnlyDictionary<string, object?> Tags { get; }

        /// <summary>
        /// Baggage visible at stop, including inherited items. The first entry for each key
        /// wins, matching <see cref="Activity.GetBaggageItem"/>. Null keys are skipped.
        /// </summary>
        public IReadOnlyDictionary<string, string?> Baggage { get; }

        /// <summary>The span events added to the activity, copied at stop time.</summary>
        /// <remarks>
        /// Each <see cref="ActivityEventRecord"/> copies its event tag entries into a read-only
        /// dictionary isolated from writes through the emitter's original structs, while
        /// reference-type tag values remain shared references with the caller.
        /// </remarks>
        public IReadOnlyList<ActivityEventRecord> SpanEvents { get; }

        /// <summary>The links added to the activity, copied at stop time.</summary>
        /// <remarks>
        /// Each <see cref="ActivityLinkRecord"/> copies its link tag entries into a read-only
        /// dictionary isolated from writes through the emitter's original structs, while
        /// reference-type tag values remain shared references with the caller.
        /// </remarks>
        public IReadOnlyList<ActivityLinkRecord> Links { get; }
    }
}
