using System;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace SMALT.Examples.AspNetCore
{
    public sealed record CreateOrderRequest(string OrderId, string OrderType, decimal Amount);

    public sealed record OrderReceipt(string OrderId, string Status);

    public sealed class OrderService
    {
        public const string ActivitySourceName = "SMALT.Examples.AspNetCore.Orders";

        private static readonly ActivitySource ActivitySource = new(ActivitySourceName);

        private readonly OrderMetrics _metrics;
        private readonly ILogger<OrderService> _logger;

        public OrderService(OrderMetrics metrics, ILogger<OrderService> logger)
        {
            _metrics = metrics;
            _logger = logger;
        }

        public OrderReceipt ProcessOrder(CreateOrderRequest request)
        {
            // The using block disposes and stops the activity before this method
            // returns, so the span is already captured before the HTTP response completes.
            using var activity = ActivitySource.StartActivity("ProcessOrder");
            activity?.SetTag("order.id", request.OrderId);
            activity?.SetTag("order.type", request.OrderType);

            try
            {
                if (request.Amount <= 0)
                {
                    throw new InvalidOperationException("order amount must be positive");
                }

                _metrics.RecordProcessed(request.OrderType);
                _logger.LogInformation(
                    "Processed order {OrderId} (trace {TraceId}, span {SpanId})",
                    request.OrderId,
                    activity?.TraceId.ToString(),
                    activity?.SpanId.ToString());

                return new OrderReceipt(request.OrderId, "accepted");
            }
            catch (Exception exception)
            {
                activity?.AddException(exception);
                activity?.SetStatus(ActivityStatusCode.Error, "order rejected");
                _metrics.RecordFailed("invalid_amount");
                _logger.LogError(
                    exception,
                    "Rejected order {OrderId} (trace {TraceId}, span {SpanId})",
                    request.OrderId,
                    activity?.TraceId.ToString(),
                    activity?.SpanId.ToString());
                throw;
            }
        }
    }
}
