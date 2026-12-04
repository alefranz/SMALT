using System.Diagnostics;
using SMALT;
using Xunit;

public class ActivityQuickStart
{
    [Fact]
    public void ProcessOrderEmitsAnActivity()
    {
        const string sourceName = "Example.Orders";
        using var telemetry = TestTelemetryCollector.Create(options =>
            options.ListenToActivitySource(sourceName));

        using var source = new ActivitySource(sourceName);
        using (var activity = source.StartActivity("ProcessOrder"))
        {
            activity?.SetTag("order.id", 42);
        }

        var span = Assert.Single(telemetry.Activities);
        Assert.Equal("ProcessOrder", span.OperationName);
        Assert.Equal(42, Assert.IsType<int>(span.Tags["order.id"]));
    }
}
