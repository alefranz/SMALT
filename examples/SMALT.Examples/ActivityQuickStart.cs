using System;
using System.Diagnostics;
using SMALT;
using Xunit;

namespace SMALT.Examples
{
    public class ActivityQuickStart
    {
        [Fact]
        public void CompletedActivityIsCaptured()
        {
            // Arrange: select the activity source by its exact name.
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource("SMALT.Examples.ActivityQuickStart"));

            using var source = new ActivitySource("SMALT.Examples.ActivityQuickStart");

            // Act: the code under test emits through the source.
            using var activity = source.StartActivity("ProcessOrder");
            activity?.SetTag("order.id", 42);
            activity?.Stop();

            // Assert: ordinary xUnit assertions on the captured record.
            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("ProcessOrder", record.OperationName);
            Assert.Equal(42, record.Tags["order.id"]);
        }
    }
}
