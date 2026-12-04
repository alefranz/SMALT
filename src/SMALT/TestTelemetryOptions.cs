using System;
using System.Collections.Generic;

namespace SMALT
{
    /// <summary>
    /// Options for configuring which activity sources and meters are captured by <see cref="TestTelemetryCollector"/>.
    /// </summary>
    /// <remarks>
    /// Selections take effect only while <see cref="TestTelemetryCollector.Create"/> is running
    /// the configuration action: the collector freezes the selected names when configuration
    /// completes, so calls on a retained instance after <c>Create</c> returns have no effect on
    /// that collector's capture (api-decision.md §3). The type is sealed: subclassing reaches
    /// nothing (the name sets are internal) and inheritance has no supported use — the freeze,
    /// not the type boundary, is the mutation guarantee.
    /// </remarks>
    public sealed class TestTelemetryOptions
    {
        internal readonly HashSet<string> ActivitySources = new(StringComparer.Ordinal);
        internal readonly HashSet<string> Meters = new(StringComparer.Ordinal);

        /// <summary>
        /// Captures activities from the activity source with the specified exact name.
        /// </summary>
        /// <param name="name">The exact name of the activity source to capture.</param>
        /// <returns>The current <see cref="TestTelemetryOptions"/> instance for chaining.</returns>
        public TestTelemetryOptions ListenToActivitySource(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Activity source name must not be null or whitespace.", nameof(name));
            }

            ActivitySources.Add(name);
            return this;
        }

        /// <summary>
        /// Captures measurements emitted by instruments of the meter with the specified exact name.
        /// </summary>
        /// <param name="name">The exact name of the meter to capture.</param>
        /// <returns>The current <see cref="TestTelemetryOptions"/> instance for chaining.</returns>
        public TestTelemetryOptions ListenToMeter(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Meter name must not be null or whitespace.", nameof(name));
            }

            Meters.Add(name);
            return this;
        }
    }
}
