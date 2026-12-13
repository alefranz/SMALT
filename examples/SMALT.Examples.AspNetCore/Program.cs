using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using SMALT.Examples.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(Channel.CreateBounded<QueuedOrder>(100));
builder.Services.AddHostedService<OrderWorker>();
builder.Services.AddSingleton<OrderMetrics>();
builder.Services.AddSingleton<OrderService>();

var app = builder.Build();

app.Use(async (context, next) =>
{
    // Keep the dimension bounded even when the caller sends an arbitrary header.
    var channel = context.Request.Headers["X-Order-Channel"].ToString() switch
    {
        "web" => "web",
        "mobile" => "mobile",
        _ => "other"
    };

    // Baggage flows to child activities without adding span or metric tags.
    if (context.Request.Headers["X-Sample-Region"] == "west")
    {
        Activity.Current?.SetBaggage("sample.region", "west");
    }

    // Span attributes do not automatically become request duration metric tags.
    Activity.Current?.SetTag("order.channel", channel);
    context.Features.Get<IHttpMetricsTagsFeature>()?.Tags.Add(new("order.channel", channel));
    await next(context);
});

app.MapPost("/orders", (CreateOrderRequest request, OrderService orders) =>
{
    try
    {
        return Results.Ok(orders.ProcessOrder(request));
    }
    catch (OrderRejectedException ex)
    {
        return Results.Problem(
            title: "Order rejected",
            detail: ex.Message,
            statusCode: StatusCodes.Status400BadRequest);
    }
});

app.MapPost("/orders/queue", async (CreateOrderRequest request, Channel<QueuedOrder> queue,
    CancellationToken cancellationToken) =>
{
    using var producer = OrderService.Source.StartActivity("EnqueueOrder", ActivityKind.Producer);
    producer?.SetTag("order.id", request.OrderId);
    var order = new QueuedOrder(request, Activity.Current?.Context);
    await queue.Writer.WriteAsync(order, cancellationToken);
    return Results.Accepted();
});

app.Run();

public partial class Program { }
