using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace SMALT.Examples.AspNetCore
{
    public sealed record QueuedOrder(CreateOrderRequest Request, ActivityContext? Producer);

    internal sealed class OrderWorker(Channel<QueuedOrder> queue, OrderService orders) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await foreach (var order in queue.Reader.ReadAllAsync(stoppingToken))
            {
                // Give each job its own trace and link it back to the request that queued it.
                using var consumer = OrderService.Source.StartActivity(
                    "DequeueOrder", ActivityKind.Consumer, parentContext: default,
                    links: order.Producer is { } producer ? [new ActivityLink(producer)] : null);

                try
                {
                    orders.ProcessOrder(order.Request);
                }
                catch (OrderRejectedException)
                {
                    // ProcessOrder already recorded the exception on the child span.
                    consumer?.SetStatus(ActivityStatusCode.Error, "order rejected");
                }
            }
        }
    }
}
