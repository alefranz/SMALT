using System;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace SMALT.Examples.AspNetCore
{
    public sealed record CreateOrderRequest(string OrderId, string OrderType, decimal Amount);

    public sealed record OrderReceipt(string OrderId, string Status);

    public sealed class OrderRejectedException(string message) : Exception(message);

    public sealed class OrderService
    {
        public const string ActivitySourceName = "SMALT.Examples.AspNetCore.Orders";

        internal static readonly ActivitySource Source = new(ActivitySourceName);

        private readonly OrderMetrics _metrics;
        private readonly ILogger<OrderService> _logger;

        public OrderService(OrderMetrics metrics, ILogger<OrderService> logger)
        {
            _metrics = metrics;
            _logger = logger;
        }

        public OrderReceipt ProcessOrder(CreateOrderRequest request)
        {
            // The activity stops before control returns to the endpoint or worker.
            using var activity = Source.StartActivity("ProcessOrder");
            activity?.SetTag("order.id", request.OrderId);
            activity?.SetTag("order.type", request.OrderType);

            try
            {
                if (request.Amount <= 0)
                {
                    throw new OrderRejectedException("order amount must be positive");
                }

                _metrics.RecordProcessed(request.OrderType);
                _logger.LogInformation(
                    "Processed order {OrderId} (trace {TraceId}, span {SpanId})",
                    request.OrderId,
                    activity?.TraceId.ToString(),
                    activity?.SpanId.ToString());

                return new OrderReceipt(request.OrderId, "accepted");
            }
            catch (OrderRejectedException exception)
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
