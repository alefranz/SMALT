using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;

namespace SMALT
{
    /// <summary>
    /// A snapshot of a raw measurement emitted by an instrument of a selected <see cref="Meter"/> during capture.
    /// </summary>
    /// <remarks>
    /// Instrument metadata and tag entries are copied at emission time. Reference-type tag values
    /// remain shared references with the caller.
    /// </remarks>
    public sealed class MeasurementRecord
    {
        internal MeasurementRecord(
            string meterName,
            string instrumentName,
            Type instrumentType,
            string? unit,
            string? description,
            object value,
            IReadOnlyDictionary<string, object?> tags)
        {
            MeterName = meterName;
            InstrumentName = instrumentName;
            InstrumentType = instrumentType;
            Unit = unit;
            Description = description;
            Value = value;
            Tags = tags;
        }

        /// <summary>The name of the <see cref="Meter"/> the instrument belongs to.</summary>
        public string MeterName { get; }

        /// <summary>The name of the instrument that emitted the measurement.</summary>
        public string InstrumentName { get; }

        /// <summary>The concrete instrument type, such as <c>typeof(ObservableGauge&lt;int&gt;)</c>.</summary>
        public Type InstrumentType { get; }

        /// <summary>The unit declared by the instrument, or <see langword="null"/> when none was declared.</summary>
        public string? Unit { get; }

        /// <summary>The description of the instrument, or <see langword="null"/> when it has none.</summary>
        public string? Description { get; }

        /// <summary>
        /// The raw measurement value, preserving its original numeric type
        /// (<see cref="byte"/>, <see cref="short"/>, <see cref="int"/>, <see cref="long"/>,
        /// <see cref="float"/>, <see cref="double"/>, or <see cref="decimal"/>).
        /// </summary>
        public object Value { get; }

        /// <summary>The tags attached to the measurement, copied at emission time.</summary>
        /// <remarks>
        /// Duplicate keys collapse to the last value per key, and <see langword="null"/>-key entries
        /// are skipped. Reference-type tag values remain shared references with the caller.
        /// </remarks>
        public IReadOnlyDictionary<string, object?> Tags { get; }
    }
}
