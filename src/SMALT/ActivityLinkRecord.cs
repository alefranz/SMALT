using System.Collections.Generic;
using System.Diagnostics;

namespace SMALT
{
    /// <summary>
    /// A snapshot of an activity link (<see cref="ActivityLink"/>) copied at the stop boundary
    /// (docs/design/api-decision.md §4, decision d). The runtime struct is not stored: copying it
    /// shares its tag backing with the emitter's original struct, and its tag enumerator exposes a
    /// writable reference into that backing. The tag entries are copied into a read-only snapshot
    /// dictionary instead; the tag values remain shared references with the caller (the §4
    /// value-sharing boundary).
    /// </summary>
    public sealed class ActivityLinkRecord
    {
        internal ActivityLinkRecord(ActivityContext context, IReadOnlyDictionary<string, object?> tags)
        {
            Context = context;
            Tags = tags;
        }

        /// <summary>The trace context of the linked activity.</summary>
        public ActivityContext Context { get; }

        /// <summary>
        /// The link's tags, copied at stop time; an empty dictionary when the link carried no tags
        /// (the runtime's <see cref="ActivityLink.Tags"/> is <see langword="null"/> in that case).
        /// Duplicate keys collapse to the last value per key, as for activity tags (§4 decision a);
        /// null-key entries are skipped (§4 null-key decision). The entries are isolated from
        /// writes through the emitter's original <see cref="ActivityLink"/> struct; the tag values
        /// remain shared references with the caller. The surface implements only
        /// <see cref="IReadOnlyDictionary{TKey, TValue}"/>; no mutable dictionary interface is reachable.
        /// </summary>
        public IReadOnlyDictionary<string, object?> Tags { get; }
    }
}
