using System.Collections.Generic;
using System.Diagnostics.Metrics;
using SMALT;
using Xunit;

public class MetricQuickStart
{
    [Fact]
    public void RecordsAnOrderMeasurement()
    {
        const string meterName = "Example.OrderMetrics";
        using var telemetry = TestTelemetryCollector.Create(options =>
            options.ListenToMeter(meterName));

        using var meter = new Meter(meterName);
        var counter = meter.CreateCounter<long>("orders.processed");
        counter.Add(1, new KeyValuePair<string, object?>("order.type", "standard"));

        var measurement = Assert.Single(telemetry.Measurements);
        Assert.Equal("orders.processed", measurement.InstrumentName);
        Assert.Equal(typeof(Counter<long>), measurement.InstrumentType);
        Assert.Equal(1L, Assert.IsType<long>(measurement.Value));
        Assert.Equal("standard", Assert.IsType<string>(measurement.Tags["order.type"]));
    }
}
