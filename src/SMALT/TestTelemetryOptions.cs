using System;
using System.Collections.Generic;

namespace SMALT
{
    /// <summary>
    /// Options for configuring which activity sources and meters are captured by <see cref="TestTelemetryCollector"/>.
    /// </summary>
    /// <remarks>
    /// Selections take effect only while <see cref="TestTelemetryCollector.Create"/> runs the
    /// configuration callback. The collector copies and freezes the selected names when
    /// <see cref="TestTelemetryCollector.Create"/> returns, so later calls on a retained options
    /// instance have no effect on that collector's capture.
    /// </remarks>
    public sealed class TestTelemetryOptions
    {
        internal readonly HashSet<string> ActivitySources = new(StringComparer.Ordinal);
        internal readonly HashSet<string> Meters = new(StringComparer.Ordinal);

        /// <summary>
        /// Captures completed activities from the activity source with the specified exact name.
        /// </summary>
        /// <param name="name">The exact ordinal name of the <see cref="System.Diagnostics.ActivitySource"/> to capture.</param>
        /// <returns>The current <see cref="TestTelemetryOptions"/> instance for chaining.</returns>
        /// <remarks>
        /// Names are matched using ordinal equality; wildcards and prefixes are treated literally.
        /// Duplicate names are treated as a single selection.
        /// </remarks>
        /// <exception cref="ArgumentException">
        /// <paramref name="name"/> is <see langword="null"/>, empty, or consists only of whitespace.
        /// </exception>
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
        /// Captures raw measurements emitted by instruments of the meter with the specified exact name.
        /// </summary>
        /// <param name="name">The exact ordinal name of the <see cref="System.Diagnostics.Metrics.Meter"/> to capture.</param>
        /// <returns>The current <see cref="TestTelemetryOptions"/> instance for chaining.</returns>
        /// <remarks>
        /// Subscribes to all instruments published by the selected meter. Names are matched using
        /// ordinal equality; wildcards and prefixes are treated literally, and duplicate names are
        /// treated as a single selection.
        /// </remarks>
        /// <exception cref="ArgumentException">
        /// <paramref name="name"/> is <see langword="null"/>, empty, or consists only of whitespace.
        /// </exception>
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
