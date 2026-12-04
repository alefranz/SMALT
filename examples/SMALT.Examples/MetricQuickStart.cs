using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using SMALT;
using Xunit;

namespace SMALT.Examples
{
    public class MetricQuickStart
    {
        [Fact]
        public void EmittedMeasurementIsCaptured()
        {
            // Arrange: select the meter by its exact name.
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter("SMALT.Examples.MetricQuickStart"));

            // Act: the code under test records through the meter.
            ProcessOrder();

            // Assert: ordinary xUnit assertions on the captured measurement.
            var measurement = Assert.Single(telemetry.Measurements);
            Assert.Equal("orders.processed", measurement.InstrumentName);
            Assert.IsType<long>(measurement.Value);
            Assert.Equal(5L, measurement.Value);
            Assert.Equal("standard", measurement.Tags["order.type"]);
        }

        private static void ProcessOrder()
        {
            using var meter = new Meter("SMALT.Examples.MetricQuickStart");
            var counter = meter.CreateCounter<long>("orders.processed");
            counter.Add(5, new KeyValuePair<string, object?>("order.type", "standard"));
        }
    }
}
