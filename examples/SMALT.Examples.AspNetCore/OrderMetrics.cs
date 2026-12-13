using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Threading.Channels;

namespace SMALT.Examples.AspNetCore
{
    public sealed class OrderMetrics
    {
        public const string MeterName = "SMALT.Examples.AspNetCore.Orders";

        private readonly Counter<long> _ordersProcessed;
        private readonly Counter<long> _ordersFailed;

        public OrderMetrics(IMeterFactory meterFactory, Channel<QueuedOrder> queue)
        {
            var meter = meterFactory.Create(MeterName);
            _ordersProcessed = meter.CreateCounter<long>("orders.processed");
            _ordersFailed = meter.CreateCounter<long>("orders.failed");
            meter.CreateObservableGauge("orders.queue.depth", () => queue.Reader.Count, "{order}");
        }

        public void RecordProcessed(string orderType)
        {
            // Keep the original value on the span but limit the number of metric series.
            var type = orderType is "standard" or "express" ? orderType : "other";
            _ordersProcessed.Add(1, new KeyValuePair<string, object?>("order.type", type));
        }

        public void RecordFailed(string reason) =>
            _ordersFailed.Add(1, new KeyValuePair<string, object?>("error.reason", reason));
    }
}
