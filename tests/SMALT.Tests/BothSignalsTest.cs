using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using SMALT;
using Xunit;

namespace SMALT.Tests
{
    public class BothSignalsTest
    {
        [Fact]
        public void ActivityAndMeasurementsAreCapturedFromOneScenario()
        {
            // Arrange
            using var telemetry = TestTelemetryCollector.Create(options =>
                options
                    .ListenToActivitySource("SMALT.Tests.BothSignalsTest")
                    .ListenToMeter("SMALT.Tests.BothSignalsTest"));

            // Act
            ProcessOrder();

            // Assert
            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("ProcessOrder", record.OperationName);
            Assert.Equal(42, record.Tags["order.id"]);
            var spanEvent = Assert.Single(record.SpanEvents);
            Assert.Equal("order.validated", spanEvent.Name);
            // The activity is the scenario's own: attributed to the scenario's selected source.
            Assert.Equal("SMALT.Tests.BothSignalsTest", record.SourceName);

            var measurement = Assert.Single(telemetry.Measurements);
            Assert.Equal("orders.processed", measurement.InstrumentName);
            Assert.IsType<long>(measurement.Value);
            Assert.Equal(5L, measurement.Value);
            Assert.Equal("standard", measurement.Tags["order.type"]);
            // The measurement is the scenario's own: attributed to the scenario's selected meter.
            Assert.Equal("SMALT.Tests.BothSignalsTest", measurement.MeterName);
        }

        private static void ProcessOrder()
        {
            using var source = new ActivitySource("SMALT.Tests.BothSignalsTest");
            using var meter = new Meter("SMALT.Tests.BothSignalsTest");
            using var activity = source.StartActivity("ProcessOrder");

            activity?.SetTag("order.id", 42);
            activity?.AddEvent(new ActivityEvent("order.validated"));

            var counter = meter.CreateCounter<long>("orders.processed");
            counter.Add(5, new KeyValuePair<string, object?>("order.type", "standard"));

            activity?.Stop();
        }
    }
}
