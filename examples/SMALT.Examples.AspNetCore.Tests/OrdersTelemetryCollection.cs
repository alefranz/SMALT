using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using SMALT;
using Xunit;

namespace SMALT.Examples.AspNetCore.Tests
{
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class OrdersTelemetryCollection : ICollectionFixture<OrdersApiFactory>
    {
        public const string Name = "Orders API telemetry";
    }

    public sealed class OrdersApiFactory : WebApplicationFactory<Program>
    {
        public OrdersApiFactory()
        {
            Telemetry = TestTelemetryCollector.Create(options => options
                .ListenToActivitySource(OrderService.ActivitySourceName)
                .ListenToMeter(OrderMetrics.MeterName));
        }

        public TestTelemetryCollector Telemetry { get; }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // MELT is optional and uncoupled from SMALT; adding its test logger
            // here lets the integration tests correlate log entries with spans.
            builder.UseTestLogging();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                Telemetry.Dispose();
            }
        }
    }
}
