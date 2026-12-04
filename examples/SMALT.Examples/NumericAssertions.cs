using System;
using System.Diagnostics.Metrics;
using SMALT;
using Xunit;

namespace SMALT.Examples.Inspection
{
    public class NumericAssertions
    {
        [Fact]
        public void MeasurementsPreserveTheirOriginalNumericType()
        {
            const string meterName = "SMALT.Examples.Inspection.Numeric";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(meterName));
            using var meter = new Meter(meterName);

            meter.CreateCounter<int>("retries").Add(3);
            meter.CreateCounter<double>("latency", "ms").Add(12.5);
            meter.CreateCounter<decimal>("cost", "GBP").Add(19.99m);

            var retries = Assert.Single(telemetry.Measurements, measurement => measurement.InstrumentName == "retries");
            Assert.IsType<int>(retries.Value);
            Assert.Equal(3, retries.Value);

            var latency = Assert.Single(telemetry.Measurements, measurement => measurement.InstrumentName == "latency");
            Assert.IsType<double>(latency.Value);
            Assert.Equal(12.5, latency.Value);
            Assert.Equal("ms", latency.Unit);

            var cost = Assert.Single(telemetry.Measurements, measurement => measurement.InstrumentName == "cost");
            Assert.IsType<decimal>(cost.Value);
            Assert.Equal(19.99m, cost.Value);
        }

        [Fact]
        public void HistogramRecordingsArriveAsRawValuesNotAggregates()
        {
            const string meterName = "SMALT.Examples.Inspection.Histogram";

            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter(meterName));
            using var meter = new Meter(meterName);

            // Explicit bucket boundaries are advice for an aggregator; the
            // capture holds the raw recorded value, so both sides of a
            // boundary are observed individually.
            var histogram = meter.CreateHistogram<double>(
                "request.duration",
                "s",
                "Request duration",
                advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = new[] { 0.5, 1.0, 5.0 } });

            histogram.Record(0.25);
            histogram.Record(12.5);

            var measurements = telemetry.Measurements;
            Assert.Equal(2, measurements.Count);
            Assert.IsType<double>(measurements[0].Value);
            Assert.Equal(0.25, measurements[0].Value);
            Assert.IsType<double>(measurements[1].Value);
            Assert.Equal(12.5, measurements[1].Value);
        }
    }
}
