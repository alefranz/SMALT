using System;
using System.Diagnostics;
using SMALT;
using Xunit;

namespace SMALT.Tests
{
    public class ActivityTest
    {
        [Fact]
        public void CompletedActivityIsCapturedWithItsTagAndSpanEvent()
        {
            // Arrange
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource("SMALT.Tests.ActivityTest"));

            using var source = new ActivitySource("SMALT.Tests.ActivityTest");

            // Act
            var activity = source.StartActivity("ProcessOrder");
            activity?.SetTag("order.id", 42);
            activity?.AddEvent(new ActivityEvent("order.validated"));
            activity?.Stop();

            // Assert
            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("ProcessOrder", record.OperationName);
            Assert.Equal(42, record.Tags["order.id"]);
            var spanEvent = Assert.Single(record.SpanEvents);
            Assert.Equal("order.validated", spanEvent.Name);
        }
    }
}
