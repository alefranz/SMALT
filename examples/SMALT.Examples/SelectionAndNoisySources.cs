using System;
using System.Diagnostics;
using SMALT;
using Xunit;

namespace SMALT.Examples.Selection
{
    public class SelectionAndNoisySources
    {
        [Fact]
        public void SelectingSeveralNamesUnionedCapturesOnlyThoseSources()
        {
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource("SMALT.Examples.Selection.Orders")
                       .ListenToActivitySource("SMALT.Examples.Selection.Shipping"));

            using var orders = new ActivitySource("SMALT.Examples.Selection.Orders");
            using var shipping = new ActivitySource("SMALT.Examples.Selection.Shipping");
            using var unrelated = new ActivitySource("SMALT.Examples.Selection.Unrelated");

            orders.StartActivity("PlaceOrder")?.Stop();
            shipping.StartActivity("Dispatch")?.Stop();
            unrelated.StartActivity("BackgroundSweep")?.Stop();

            var records = telemetry.Activities;
            Assert.Equal(2, records.Count);
            Assert.Contains(records, record => record.OperationName == "PlaceOrder");
            Assert.Contains(records, record => record.OperationName == "Dispatch");
            Assert.DoesNotContain(records, record => record.OperationName == "BackgroundSweep");
        }

        [Fact]
        public void ANoisySourceIsIgnoredWhenOnlyTheSourceUnderTestIsSelected()
        {
            // A real process emits many activities. Select the narrow source the
            // test cares about; the noise is simply not selected.
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource("SMALT.Examples.Selection.App"));

            using var app = new ActivitySource("SMALT.Examples.Selection.App");
            using var noisy = new ActivitySource("SMALT.Examples.Selection.HealthProbe");

            for (var i = 0; i < 5; i++)
            {
                noisy.StartActivity("Probe")?.Stop();
            }

            app.StartActivity("DoWork")?.Stop();

            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("DoWork", record.OperationName);
            Assert.Equal("SMALT.Examples.Selection.App", record.SourceName);
        }

        [Fact]
        public void TheSelectionIsFrozenAtCreateSoLateAddsAreIgnored()
        {
            TestTelemetryOptions? retained = null;
            using var telemetry = TestTelemetryCollector.Create(options =>
            {
                retained = options;
                options.ListenToActivitySource("SMALT.Examples.Selection.Frozen");
            });

            // The options instance is still mutable, but this collector already
            // copied its selection: the late addition has no effect.
            retained!.ListenToActivitySource("SMALT.Examples.Selection.Late");

            using var frozen = new ActivitySource("SMALT.Examples.Selection.Frozen");
            using var late = new ActivitySource("SMALT.Examples.Selection.Late");

            frozen.StartActivity("FrozenWork")?.Stop();
            late.StartActivity("LateWork")?.Stop();

            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("FrozenWork", record.OperationName);
        }
    }
}
