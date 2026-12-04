using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SMALT
{
    /// <summary>
    /// A snapshot of a span event (<see cref="ActivityEvent"/>) copied at the stop boundary
    /// (docs/design/api-decision.md §4, decision d). The runtime struct is not stored: copying it
    /// shares its tag backing with the emitter's original struct, and its tag enumerator exposes a
    /// writable reference into that backing. The tag entries are copied into a read-only snapshot
    /// dictionary instead; the tag values remain shared references with the caller (the §4
    /// value-sharing boundary).
    /// </summary>
    public sealed class ActivityEventRecord
    {
        internal ActivityEventRecord(string name, DateTimeOffset timestamp, IReadOnlyDictionary<string, object?> tags)
        {
            Name = name;
            Timestamp = timestamp;
            Tags = tags;
        }

        /// <summary>
        /// The event name as the runtime supplies it. The <see cref="ActivityEvent"/> constructor
        /// normalises a null name to the empty string, but a defaulted struct
        /// (<c>AddEvent(default)</c>) bypasses the constructor and supplies a null name; the
        /// snapshot preserves that inherited runtime supply, so this non-nullable property can
        /// hold <see langword="null"/> for a defaulted event (docs/design/api-decision.md §4,
        /// decision d).
        /// </summary>
        public string Name { get; }

        /// <summary>The event timestamp.</summary>
        public DateTimeOffset Timestamp { get; }

        /// <summary>
        /// The event's tags, copied at stop time. Duplicate keys collapse to the last value per
        /// key, as for activity tags (§4 decision a) — <see cref="Activity.AddException"/> can
        /// supply duplicate keys through its <see cref="TagList"/>.
        /// Null-key entries are skipped (§4 null-key decision). The entries are isolated from
        /// writes through the emitter's original <see cref="ActivityEvent"/> struct; the tag values
        /// remain shared references with the caller. The surface implements only
        /// <see cref="IReadOnlyDictionary{TKey, TValue}"/>; no mutable dictionary interface is reachable.
        /// </summary>
        public IReadOnlyDictionary<string, object?> Tags { get; }
    }
}
