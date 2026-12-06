using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SMALT
{
    /// <summary>
    /// A read-only snapshot of an <see cref="ActivityEvent"/> copied when its parent activity stopped.
    /// </summary>
    /// <remarks>
    /// Tag entries are copied into a read-only dictionary isolated from writes through the emitter's
    /// original <see cref="ActivityEvent"/> struct. Reference-type tag values remain shared
    /// references with the caller.
    /// </remarks>
    public sealed class ActivityEventRecord
    {
        internal ActivityEventRecord(string name, DateTimeOffset timestamp, IReadOnlyDictionary<string, object?> tags)
        {
            Name = name;
            Timestamp = timestamp;
            Tags = tags;
        }

        /// <summary>The event name supplied by the runtime.</summary>
        /// <remarks>
        /// Although the <see cref="ActivityEvent"/> constructor normalises a <see langword="null"/>
        /// name to an empty string, a default <see cref="ActivityEvent"/> (<c>AddEvent(default)</c>)
        /// can supply <see langword="null"/> at runtime, which this snapshot preserves.
        /// </remarks>
        public string Name { get; }

        /// <summary>The event timestamp.</summary>
        public DateTimeOffset Timestamp { get; }

        /// <summary>The event's tags copied at stop time.</summary>
        /// <remarks>
        /// Duplicate keys collapse to the last value per key (for example, when
        /// <see cref="Activity.AddException"/> supplies duplicate tags through a
        /// <see cref="TagList"/>), and <see langword="null"/>-key entries are skipped. Tag entries
        /// are isolated from the emitter's original <see cref="ActivityEvent"/> struct, while
        /// reference-type tag values remain shared references with the caller.
        /// </remarks>
        public IReadOnlyDictionary<string, object?> Tags { get; }
    }
}
