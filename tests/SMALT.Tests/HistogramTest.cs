using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using SMALT;
using Xunit;

namespace SMALT.Tests
{
    public class HistogramTest
    {
        [Fact]
        public void RepeatedHistogramRecordingsAreEachObservedIndividuallyAsRawValues()
        {
            // Arrange
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter("SMALT.Tests.HistogramTest"));

            // Act
            ProcessOrders();

            // Assert — one MeasurementRecord per Record call, in emission order, each with
            // its raw value: the capture holds the emitted measurements, not SDK aggregates
            // (no sum, count or bucketing is computed — the explicit bucket boundaries are
            // advice only), so every repeated recording is individually observable.
            var measurements = telemetry.Measurements;
            Assert.Equal(3, measurements.Count);

            Assert.Equal("request.duration", measurements[0].InstrumentName);
            Assert.IsType<double>(measurements[0].Value);
            Assert.Equal(12.5, measurements[0].Value);
            Assert.Equal("standard", measurements[0].Tags["order.type"]);

            Assert.Equal("request.duration", measurements[1].InstrumentName);
            Assert.IsType<double>(measurements[1].Value);
            Assert.Equal(0.25, measurements[1].Value);
            Assert.Empty(measurements[1].Tags);

            Assert.Equal("request.duration", measurements[2].InstrumentName);
            Assert.IsType<double>(measurements[2].Value);
            Assert.Equal(4.75, measurements[2].Value);
        }

        private static void ProcessOrders()
        {
            using var meter = new Meter("SMALT.Tests.HistogramTest");
            var histogram = meter.CreateHistogram<double>("request.duration", "s",
                advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = new[] { 0.5, 1.0, 5.0 } });

            histogram.Record(12.5, new KeyValuePair<string, object?>("order.type", "standard"));
            histogram.Record(0.25);
            histogram.Record(4.75);
        }
    }
}
