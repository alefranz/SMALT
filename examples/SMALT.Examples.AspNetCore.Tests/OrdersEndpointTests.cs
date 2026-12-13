using System;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using MELT;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using SMALT;
using Xunit;

namespace SMALT.Examples.AspNetCore.Tests
{
    [Collection(OrdersTelemetryCollection.Name)]
    public sealed class OrdersEndpointTests : IDisposable
    {
        private readonly OrdersApiFactory _factory;
        private readonly HttpClient _client;
        private readonly ITestLoggerSink _logSink;

        public OrdersEndpointTests(OrdersApiFactory factory)
        {
            _factory = factory;
            _client = factory.CreateClient();
            _logSink = factory.GetTestLoggerSink();
            // Clear after CreateClient() so host startup records do not leak into tests.
            _factory.Telemetry.Clear();
            _logSink.Clear();
        }

        public void Dispose() => _client.Dispose();

        [Fact]
        public async Task PostOrders_EmitsSpanMetricAndCorrelatedLog()
        {
            var response = await _client.PostAsJsonAsync(
                "/orders",
                new CreateOrderRequest("ORD-1001", "standard", 49.95m));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var receipt = await response.Content.ReadFromJsonAsync<OrderReceipt>();
            Assert.Equal(new OrderReceipt("ORD-1001", "accepted"), receipt);

            var span = Assert.Single(_factory.Telemetry.Activities);
            Assert.Equal("ProcessOrder", span.OperationName);
            Assert.Equal(ActivityStatusCode.Unset, span.Status);
            Assert.Equal("ORD-1001", span.Tags["order.id"]);
            Assert.Equal("standard", span.Tags["order.type"]);

            var measurement = Assert.Single(_factory.Telemetry.Measurements);
            Assert.Equal("orders.processed", measurement.InstrumentName);
            Assert.Equal(typeof(Counter<long>), measurement.InstrumentType);
            Assert.Equal(1L, Assert.IsType<long>(measurement.Value));
            Assert.Equal("standard", Assert.IsType<string>(measurement.Tags["order.type"]));

            var logEntry = Assert.Single(
                _logSink.LogEntries,
                entry => entry.LoggerName == typeof(OrderService).FullName);
            LoggingAssert.Contains("OrderId", "ORD-1001", logEntry.Properties);
            LoggingAssert.Contains("TraceId", span.TraceId.ToString(), logEntry.Properties);
            LoggingAssert.Contains("SpanId", span.SpanId.ToString(), logEntry.Properties);
        }

        [Fact]
        public async Task PostOrders_KeepsHighCardinalityValuesOffMetrics()
        {
            using var response = await _client.PostAsJsonAsync(
                "/orders", new CreateOrderRequest("ORD-1003", "custom-123", 25m));
            response.EnsureSuccessStatusCode();

            var span = Assert.Single(_factory.Telemetry.Activities);
            Assert.Equal("ORD-1003", span.Tags["order.id"]);
            Assert.Equal("custom-123", span.Tags["order.type"]);

            var processed = Assert.Single(_factory.Telemetry.Measurements);
            Assert.Equal("orders.processed", processed.InstrumentName);
            Assert.Equal("other", processed.Tags["order.type"]);
            Assert.DoesNotContain("order.id", processed.Tags.Keys);
        }

        [Fact]
        public async Task PostOrders_WithInvalidAmount_RecordsErrorStatusAndExceptionEvent()
        {
            var response = await _client.PostAsJsonAsync(
                "/orders",
                new CreateOrderRequest("ORD-1002", "standard", 0m));

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

            var span = Assert.Single(_factory.Telemetry.Activities);
            Assert.Equal("ProcessOrder", span.OperationName);
            Assert.Equal(ActivityStatusCode.Error, span.Status);
            Assert.Equal("order rejected", span.StatusDescription);
            Assert.Equal("ORD-1002", span.Tags["order.id"]);

            var exceptionEvent = Assert.Single(span.SpanEvents, item => item.Name == "exception");
            Assert.Equal(typeof(OrderRejectedException).FullName, exceptionEvent.Tags["exception.type"]);
            Assert.Equal("order amount must be positive", exceptionEvent.Tags["exception.message"]);

            var measurement = Assert.Single(_factory.Telemetry.Measurements);
            Assert.Equal("orders.failed", measurement.InstrumentName);
            Assert.Equal(1L, Assert.IsType<long>(measurement.Value));
            Assert.Equal("invalid_amount", Assert.IsType<string>(measurement.Tags["error.reason"]));

            var logEntry = Assert.Single(
                _logSink.LogEntries,
                entry => entry.LoggerName == typeof(OrderService).FullName);
            Assert.Equal(LogLevel.Error, logEntry.LogLevel);
            Assert.IsType<OrderRejectedException>(logEntry.Exception);
            LoggingAssert.Contains("TraceId", span.TraceId.ToString(), logEntry.Properties);
            LoggingAssert.Contains("SpanId", span.SpanId.ToString(), logEntry.Properties);
        }

        [Fact]
        public async Task Clear_DiscardsSetupTelemetryBeforeAssertingTargetRequest()
        {
            var setupResponse = await _client.PostAsJsonAsync(
                "/orders",
                new CreateOrderRequest("ORD-SETUP", "standard", 10.00m));
            setupResponse.EnsureSuccessStatusCode();

            Assert.Single(_factory.Telemetry.Activities);
            Assert.Single(_factory.Telemetry.Measurements);

            _factory.Telemetry.Clear();
            _logSink.Clear();

            var response = await _client.PostAsJsonAsync(
                "/orders",
                new CreateOrderRequest("ORD-2001", "express", 120.00m));
            response.EnsureSuccessStatusCode();

            var span = Assert.Single(_factory.Telemetry.Activities);
            Assert.Equal("ORD-2001", span.Tags["order.id"]);

            var measurement = Assert.Single(_factory.Telemetry.Measurements);
            Assert.Equal("orders.processed", measurement.InstrumentName);
            Assert.Equal("express", Assert.IsType<string>(measurement.Tags["order.type"]));
        }
    }
}
