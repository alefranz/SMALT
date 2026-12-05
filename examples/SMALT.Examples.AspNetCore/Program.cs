using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using SMALT.Examples.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<OrderMetrics>();
builder.Services.AddSingleton<OrderService>();

var app = builder.Build();

app.MapPost("/orders", (CreateOrderRequest request, OrderService orders) =>
{
    try
    {
        return Results.Ok(orders.ProcessOrder(request));
    }
    catch (InvalidOperationException ex)
    {
        return Results.Problem(
            title: "Order rejected",
            detail: ex.Message,
            statusCode: StatusCodes.Status400BadRequest);
    }
});

app.Run();

public partial class Program { }
