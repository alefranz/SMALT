using System.Collections.Generic;
using System.Diagnostics.Metrics;

namespace SMALT.Examples.AspNetCore
{
    public sealed class OrderMetrics
    {
        public const string MeterName = "SMALT.Examples.AspNetCore.Orders";

        private readonly Counter<long> _ordersProcessed;
        private readonly Counter<long> _ordersFailed;

        public OrderMetrics(IMeterFactory meterFactory)
        {
            var meter = meterFactory.Create(MeterName);
            _ordersProcessed = meter.CreateCounter<long>("orders.processed");
            _ordersFailed = meter.CreateCounter<long>("orders.failed");
        }

        public void RecordProcessed(string orderType) =>
            _ordersProcessed.Add(1, new KeyValuePair<string, object?>("order.type", orderType));

        public void RecordFailed(string reason) =>
            _ordersFailed.Add(1, new KeyValuePair<string, object?>("error.reason", reason));
    }
}
