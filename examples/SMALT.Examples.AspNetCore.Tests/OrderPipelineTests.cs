using System;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Xunit;

namespace SMALT.Examples.AspNetCore.Tests
{
    [Collection(OrdersTelemetryCollection.Name)]
    public sealed class OrderPipelineTests(OrdersApiFactory factory)
    {
        [Theory]
        [InlineData("mobile", "mobile", 25, HttpStatusCode.OK)]
        [InlineData("customer-12345", "other", 0, HttpStatusCode.BadRequest)]
        public async Task Middleware_EnrichesTheServerSpanAndRequestDuration(
            string header, string expectedChannel, int amount, HttpStatusCode status)
        {
            using var client = factory.CreateClient();
            factory.Telemetry.Clear();
            using var http = TestTelemetryCollector.Create(options => options
                .ListenToActivitySource("Microsoft.AspNetCore")
                .ListenToMeter("Microsoft.AspNetCore.Hosting"));

            var traceId = ActivityTraceId.CreateRandom();
            var parentId = ActivitySpanId.CreateRandom();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/orders")
            {
                Content = JsonContent.Create(new CreateOrderRequest("ORD-3001", "standard", amount))
            };
            request.Headers.Add("traceparent", $"00-{traceId}-{parentId}-01");
            request.Headers.Add("X-Order-Channel", header);
            request.Headers.Add("X-Sample-Region", "west");

            using var response = await client.SendAsync(request);
            Assert.Equal(status, response.StatusCode);

            // TestServer can return the response before hosting finishes the request.
            bool RequestCaptured() => http.Activities.Any(a => a.Kind == ActivityKind.Server)
                && http.Measurements.Any(m => m.InstrumentName == "http.server.request.duration");
            await WaitUntilAsync(RequestCaptured);

            var server = Assert.Single(http.Activities, a => a.Kind == ActivityKind.Server);
            Assert.Equal(traceId, server.TraceId);
            Assert.Equal(parentId, server.ParentSpanId);
            Assert.Equal(expectedChannel, server.Tags["order.channel"]);

            var process = Assert.Single(factory.Telemetry.Activities);
            Assert.Equal("ProcessOrder", process.OperationName);
            Assert.Equal(server.TraceId, process.TraceId);
            Assert.Equal(server.SpanId, process.ParentSpanId);

            var duration = Assert.Single(http.Measurements, m => m.InstrumentName == "http.server.request.duration");
            Assert.Equal(typeof(Histogram<double>), duration.InstrumentType);
            Assert.Equal("s", duration.Unit);
            Assert.True(Assert.IsType<double>(duration.Value) >= 0);
            Assert.Equal("/orders", duration.Tags["http.route"]);
            Assert.Equal((int)status, duration.Tags["http.response.status_code"]);
            Assert.Equal(expectedChannel, duration.Tags["order.channel"]);

            const string region = "sample.region";
            Assert.Equal("west", server.Baggage[region]);
            Assert.Equal("west", process.Baggage[region]);
            Assert.DoesNotContain(region, server.Tags.Keys);
            Assert.DoesNotContain(region, process.Tags.Keys);
            Assert.DoesNotContain(region, duration.Tags.Keys);

            http.Clear();
            factory.Telemetry.Clear();
            using var secondResponse = await client.PostAsJsonAsync(
                "/orders", new CreateOrderRequest("ORD-3002", "standard", amount));
            Assert.Equal(status, secondResponse.StatusCode);
            await WaitUntilAsync(RequestCaptured);

            var secondServer = Assert.Single(http.Activities, a => a.Kind == ActivityKind.Server);
            var secondProcess = Assert.Single(factory.Telemetry.Activities);
            Assert.Equal("ProcessOrder", secondProcess.OperationName);
            Assert.Equal(secondServer.SpanId, secondProcess.ParentSpanId);
            Assert.DoesNotContain(region, secondServer.Baggage.Keys);
            Assert.DoesNotContain(region, secondProcess.Baggage.Keys);
            Assert.Equal("west", server.Baggage[region]);
            Assert.Equal("west", process.Baggage[region]);
        }

        [Theory]
        [InlineData("vendor=sample")]
        [InlineData(null)]
        public async Task QueuedOrder_LinksTheWorkerTraceToTheProducer(string? traceState)
        {
            using var client = factory.CreateClient();
            var telemetry = factory.Telemetry;
            telemetry.Clear();

            var traceId = ActivityTraceId.CreateRandom();
            client.DefaultRequestHeaders.Add("traceparent", $"00-{traceId}-{ActivitySpanId.CreateRandom()}-01");
            if (traceState is not null)
            {
                client.DefaultRequestHeaders.Add("tracestate", traceState);
            }

            using var response = await client.PostAsJsonAsync(
                "/orders/queue", new CreateOrderRequest("ORD-4001", "express", 25m));
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

            // A 202 only acknowledges the enqueue. The consumer stops after ProcessOrder.
            await WaitUntilAsync(() => telemetry.Activities.Any(a => a.Kind == ActivityKind.Consumer));
            var spans = telemetry.Activities;
            var producer = Assert.Single(spans, a => a.Kind == ActivityKind.Producer);
            var consumer = Assert.Single(spans, a => a.Kind == ActivityKind.Consumer);
            var process = Assert.Single(spans, a => a.OperationName == "ProcessOrder");

            Assert.Equal(traceId, producer.TraceId);
            Assert.Equal(traceState, producer.TraceState);
            Assert.Equal("ORD-4001", producer.Tags["order.id"]);
            Assert.NotEqual(producer.TraceId, consumer.TraceId);
            Assert.Null(consumer.TraceState);
            Assert.Equal(default, consumer.ParentSpanId);
            Assert.Equal(ActivityStatusCode.Unset, consumer.Status);
            var link = Assert.Single(consumer.Links);
            Assert.Equal(producer.TraceId, link.Context.TraceId);
            Assert.Equal(producer.SpanId, link.Context.SpanId);
            Assert.Equal(traceState, link.Context.TraceState);
            Assert.Equal(consumer.TraceId, process.TraceId);
            Assert.Equal(consumer.SpanId, process.ParentSpanId);
            Assert.Equal("ORD-4001", process.Tags["order.id"]);
            Assert.Equal("orders.processed", Assert.Single(telemetry.Measurements).InstrumentName);
        }

        [Fact]
        public async Task QueuedOrder_RejectionIsReportedByTheWorkerAfterHttpAcceptance()
        {
            using var client = factory.CreateClient();
            var telemetry = factory.Telemetry;
            telemetry.Clear();

            using var response = await client.PostAsJsonAsync(
                "/orders/queue", new CreateOrderRequest("ORD-4002", "standard", 0m));
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

            await WaitUntilAsync(() => telemetry.Activities.Any(a => a.Kind == ActivityKind.Consumer));
            var consumer = Assert.Single(telemetry.Activities, a => a.Kind == ActivityKind.Consumer);
            Assert.Equal(ActivityStatusCode.Error, consumer.Status);
            var process = Assert.Single(telemetry.Activities, a => a.ParentSpanId == consumer.SpanId);
            Assert.Equal(ActivityStatusCode.Error, process.Status);
            Assert.Single(process.SpanEvents, e => e.Name == "exception");
            var failed = Assert.Single(telemetry.Measurements);
            Assert.Equal("orders.failed", failed.InstrumentName);
            Assert.Equal("invalid_amount", failed.Tags["error.reason"]);
        }

        private static async Task WaitUntilAsync(
            Func<bool> captured, [CallerArgumentExpression(nameof(captured))] string? condition = null)
        {
            var elapsed = Stopwatch.StartNew();
            while (!captured())
            {
                Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5), $"Timed out waiting for {condition}");
                await Task.Delay(10);
            }
        }
    }
}
