using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using SMALT;
using Xunit;

namespace SMALT.Tests
{
    public class CounterTest
    {
        [Fact]
        public void EmittedCounterMeasurementIsCapturedWithValueAndTag()
        {
            // Arrange
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter("SMALT.Tests.CounterTest"));

            // Act
            ProcessOrder();

            // Assert
            var measurement = Assert.Single(telemetry.Measurements);
            Assert.Equal("orders.processed", measurement.InstrumentName);
            Assert.Equal(typeof(Counter<long>), measurement.InstrumentType);
            Assert.IsType<long>(measurement.Value);
            Assert.Equal(5L, measurement.Value);
            Assert.Equal("standard", measurement.Tags["order.type"]);
        }

        private static void ProcessOrder()
        {
            using var meter = new Meter("SMALT.Tests.CounterTest");
            var counter = meter.CreateCounter<long>("orders.processed");
            counter.Add(5, new KeyValuePair<string, object?>("order.type", "standard"));
        }
    }
}
