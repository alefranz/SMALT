---
layout: home

hero:
  name: SMALT
  text: Test the telemetry your .NET code emits
  tagline: >-
    <strong>S</strong>pans and <strong>M</strong>etrics <strong>A</strong>ssertion
    <strong>L</strong>ibrary for <strong>T</strong>esting.<br>
    Assert on activities (OpenTelemetry spans) and metric measurements in your existing tests.
  image:
    src: /logo_large.png
    alt: SMALT logo
  actions:
    - theme: brand
      text: Getting started
      link: /guide
    - theme: alt
      text: API reference
      link: /api
---

## Capture and assert

::: code-group

```csharp [Activity]
using var telemetry = TestTelemetryCollector.Create(options =>
    options.ListenToActivitySource("Example.Orders"));
using var source = new ActivitySource("Example.Orders");

using (var activity = source.StartActivity("ProcessOrder"))
{
    activity?.SetTag("order.id", 42);
}

var span = Assert.Single(telemetry.Activities);
Assert.Equal("ProcessOrder", span.OperationName);
```

```csharp [Metric]
using var telemetry = TestTelemetryCollector.Create(options =>
    options.ListenToMeter("Example.Orders"));
using var meter = new Meter("Example.Orders");

meter.CreateCounter<long>("orders.processed").Add(1);

var measurement = Assert.Single(telemetry.Measurements);
Assert.Equal("orders.processed", measurement.InstrumentName);
Assert.Equal(1L, Assert.IsType<long>(measurement.Value));
```

:::

SMALT runs in your test process and has no package dependencies. Set up a test project and try either example. [Getting started](guide.md)
