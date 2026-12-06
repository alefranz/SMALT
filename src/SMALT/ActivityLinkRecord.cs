using System.Collections.Generic;
using System.Diagnostics;

namespace SMALT
{
    /// <summary>
    /// A read-only snapshot of an <see cref="ActivityLink"/> copied when its parent activity stopped.
    /// </summary>
    /// <remarks>
    /// Tag entries are copied into a read-only dictionary isolated from writes through the emitter's
    /// original <see cref="ActivityLink"/> struct. Reference-type tag values remain shared
    /// references with the caller.
    /// </remarks>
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
        /// The link's tags copied at stop time, or an empty dictionary when the link carried no tags.
        /// </summary>
        /// <remarks>
        /// Duplicate keys collapse to the last value per key, and <see langword="null"/>-key entries
        /// are skipped. Tag entries are isolated from the emitter's original
        /// <see cref="ActivityLink"/> struct, while reference-type tag values remain shared
        /// references with the caller.
        /// </remarks>
        public IReadOnlyDictionary<string, object?> Tags { get; }
    }
}
