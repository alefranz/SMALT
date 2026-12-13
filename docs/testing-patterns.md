# Testing patterns

## Capture static sources and meters

A static or singleton `ActivitySource` or `Meter` can already exist when the test starts. Create the collector with its name before calling the code under test. SMALT discovers existing sources and instruments, then captures new activity starts and measurements. Let activities finish and await any work that emits telemetry before asserting.

### Isolate tests that share a name

Capture is process-wide. Two collectors that select the same name can both see the same emissions, even when each test builds its own service provider.

For fixed names in xUnit, put the test classes that exercise those names in the same collection by adding `[Collection("Orders telemetry")]` to each class. With xUnit's default collection parallelism, those tests run serially within the assembly. If other collections can emit through the same names, group those tests together too, or use `[CollectionDefinition("Orders telemetry", DisableParallelization = true)]` to run the collection separately from the other collections. [xUnit parallelism guide](https://xunit.net/docs/running-tests-in-parallel)

In other test frameworks with parallel execution enabled, disable parallelism for fixtures or tests that share fixed names: add `[NonParallelizable]` on NUnit test fixtures or methods, or `[DoNotParallelize]` on MSTest test classes, methods, or at the assembly level.

If the application accepts an injected `ActivitySource` or lets you configure its meter name, use a unique name per concurrent test. The collector and the application must use that same name. [Async service and injected activity source example](../examples/SMALT.Examples/AsyncAndDiUsage.cs)

### Capture metrics from an injected meter factory

An ASP.NET Core app or Generic Host provides `IMeterFactory`. With a standalone service collection, add `Microsoft.Extensions.Diagnostics` to the test project and call `AddMetrics()`. The injected factory owns the meters it creates. [Microsoft's guide to creating metrics](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/metrics-instrumentation#get-a-meter-via-dependency-injection)

For a service whose meter name is configurable, use the same test-specific name for its meter and for SMALT.

```csharp
using System.Diagnostics.Metrics;

public sealed class OrderMetrics
{
    private readonly Counter<long> _orders;

    public OrderMetrics(IMeterFactory factory, string meterName)
    {
        _orders = factory.Create(new MeterOptions(meterName))
            .CreateCounter<long>("orders.processed");
    }

    public void RecordProcessedOrder() => _orders.Add(1);
}
```

Use the following in an xUnit test that imports `System`, `System.Diagnostics.Metrics`, `Microsoft.Extensions.DependencyInjection` and `SMALT`.

```csharp
var meterName = $"Example.Orders.{Guid.NewGuid():N}";
using var telemetry = TestTelemetryCollector.Create(options =>
    options.ListenToMeter(meterName));

using var services = new ServiceCollection()
    .AddMetrics()
    .AddSingleton(provider => new OrderMetrics(
        provider.GetRequiredService<IMeterFactory>(), meterName))
    .BuildServiceProvider();

services.GetRequiredService<OrderMetrics>().RecordProcessedOrder();

var measurement = Assert.Single(telemetry.Measurements);
Assert.Equal("orders.processed", measurement.InstrumentName);
Assert.Equal(1L, Assert.IsType<long>(measurement.Value));
```

For fixed names, SMALT matches by name across service providers. Use the test collection pattern above. [Async and dependency injection examples](../examples/SMALT.Examples/AsyncAndDiUsage.cs)

## Inspect spans

### Check span status and kind

Assert on `Kind` (`ActivityKind.Client` or `ActivityKind.Server`), `Status` (`ActivityStatusCode.Error`), and `StatusDescription` to verify error handling and span roles. Calling `activity.AddException(exception)` records an `"exception"` span event without changing `Activity.Status`, so application code sets the status explicitly with `SetStatus(ActivityStatusCode.Error, description)` and tests assert both.

```csharp
using var activity = source.StartActivity("ChargePayment", ActivityKind.Client);
activity?.AddException(new InvalidOperationException("insufficient funds"));
activity?.SetStatus(ActivityStatusCode.Error, "payment declined");
activity?.Stop();

var span = Assert.Single(telemetry.Activities);
Assert.Equal(ActivityKind.Client, span.Kind);
Assert.Equal(ActivityStatusCode.Error, span.Status);
Assert.Equal("payment declined", span.StatusDescription);
```

[Events, links, status and tags example](../examples/SMALT.Examples/EventsLinksAndTags.cs)

### Check events and links

When code calls `activity.AddException(exception)`, look for an event named `exception` on the completed span. Custom events added with `AddEvent()` are also available in `SpanEvents`. Links are available in `Links`, with their trace and span IDs in `Context`.

```csharp
var span = Assert.Single(telemetry.Activities);
var exceptionEvent = Assert.Single(span.SpanEvents, item => item.Name == "exception");
Assert.Equal("insufficient funds", Assert.IsType<string>(exceptionEvent.Tags["exception.message"]));

var link = Assert.Single(span.Links);
Assert.Equal(linkedTraceId, link.Context.TraceId);
Assert.Equal(linkedSpanId, link.Context.SpanId);
```

[Complete events, links and tags example](../examples/SMALT.Examples/EventsLinksAndTags.cs)

### Match an ordinary nested span to its parent

For a W3C span started under the current activity, find the two records and compare their typed identifiers. The ID strings come from the runtime and can include flags that make a comparison of `child.ParentId` and `parent.Id` unreliable.

```csharp
using (var parentActivity = source.StartActivity("Checkout", ActivityKind.Server))
{
    using (var childActivity = source.StartActivity("ChargePayment", ActivityKind.Client))
    {
        childActivity?.SetTag("payment.provider", "card");
    }
}

var parent = Assert.Single(telemetry.Activities, span => span.OperationName == "Checkout");
var child = Assert.Single(telemetry.Activities, span => span.OperationName == "ChargePayment");

Assert.Equal(parent.TraceId, child.TraceId);
Assert.Equal(parent.SpanId, child.ParentSpanId);
```

For explicit parents, hierarchical IDs and prior reads of the live identifiers, see the [identifier design notes](design/api-decision.md#4-snapshot-ownership) and [Parent-child and trace propagation examples](../examples/SMALT.Examples/ParentChildAndPropagation.cs).

### Propagate an incoming ActivityContext

To test distributed trace propagation, construct an explicit incoming `ActivityContext` (or parse incoming W3C headers with `ActivityContext.Parse(traceparent, tracestate)`) and pass it to `StartActivity`. Assert that the captured server span inherits the incoming trace ID and parent span ID whilst generating its own `SpanId`.

```csharp
var incomingTraceId = ActivityTraceId.CreateRandom();
var incomingSpanId = ActivitySpanId.CreateRandom();
var incomingContext = new ActivityContext(
    incomingTraceId,
    incomingSpanId,
    ActivityTraceFlags.Recorded,
    isRemote: true);

using (var activity = source.StartActivity("HandleOrder", ActivityKind.Server, incomingContext))
{
    activity?.SetTag("order.id", 42);
}

var span = Assert.Single(telemetry.Activities);
Assert.Equal(ActivityKind.Server, span.Kind);
Assert.Equal(incomingTraceId, span.TraceId);
Assert.Equal(incomingSpanId, span.ParentSpanId);
Assert.NotEqual(incomingSpanId, span.SpanId);
```

[Parent-child and trace propagation examples](../examples/SMALT.Examples/ParentChildAndPropagation.cs)

### Check sampling and trace flags

SMALT requests `ActivitySamplingResult.AllData` so the activity can carry tags and events. This request leaves the `Recorded` bit unset for an otherwise unsampled root with only SMALT listening. To check whether the activity requested data for tags and events, inspect `activity.IsAllDataRequested`.

If application code checks `activity.Recorded` before emitting telemetry, register a second, test-scoped `ActivityListener` that returns `ActivitySamplingResult.AllDataAndRecorded` for that source. SMALT still captures the completed span whilst the recording listener sets the `Recorded` bit.

```csharp
using var telemetry = TestTelemetryCollector.Create(options =>
    options.ListenToActivitySource(sourceName));
using var recordingListener = new ActivityListener
{
    ShouldListenTo = source => source.Name == sourceName,
    Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
        ActivitySamplingResult.AllDataAndRecorded
};
ActivitySource.AddActivityListener(recordingListener);
```

When you have the live activity, use `activity.Recorded` to check the recorded bit. When checking a captured W3C `Id`, parse the ID and mask with `ActivityTraceFlags.Recorded` (`0x01`). This assertion applies to an isolated root span with only SMALT listening.

```csharp
var context = ActivityContext.Parse(span.Id, traceState: null);
Assert.Equal(ActivityTraceFlags.None, context.TraceFlags & ActivityTraceFlags.Recorded);
```

.NET 11 sets the `RandomTraceId` flag (`0x02`) on W3C root activities for which the runtime generates the trace ID. A test that expects the full flags byte to be `00` can therefore fail on .NET 11 even though the recorded bit is unset. Other listeners and the parent context can affect the live flags. [Sampling, disposal and shared-name examples](../examples/SMALT.Examples/SamplingDisposalAndInterference.cs)

## Inspect measurements

A `Histogram<double>` produces one `MeasurementRecord` per captured `Record()` call. Filter by instrument name and assert on the original numeric type.

```csharp
var duration = Assert.Single(telemetry.Measurements,
    measurement => measurement.InstrumentName == "orders.duration");
Assert.Equal(12.5, Assert.IsType<double>(duration.Value));
```

Assert on the individual samples for each instrument. Bucket counts and totals are the responsibility of the metrics pipeline. [Numeric assertion examples](../examples/SMALT.Examples/NumericAssertions.cs) · [Observable instruments example](../examples/SMALT.Examples/ObservableInstruments.cs)

### Pull tagged observable measurements

An observable gauge or counter callback can return multiple `Measurement<T>` values with tags, such as per-queue or per-tenant counts. Call `PullObservableInstruments()` and filter the captured records by tag.

```csharp
meter.CreateObservableGauge("queue.depth", () => new Measurement<int>[]
{
    new(4, new KeyValuePair<string, object?>("queue", "orders")),
    new(1, new KeyValuePair<string, object?>("queue", "notifications"))
});

telemetry.PullObservableInstruments();

var orders = Assert.Single(telemetry.Measurements,
    measurement => measurement.InstrumentName == "queue.depth"
        && Equals(measurement.Tags["queue"], "orders"));
Assert.Equal(4, Assert.IsType<int>(orders.Value));
```

[Observable instruments example](../examples/SMALT.Examples/ObservableInstruments.cs)

## Coexist with the OpenTelemetry SDK

SMALT listens directly to `ActivitySource` and `Meter`, so unit and integration tests do not need the OpenTelemetry SDK or any exporters configured.

When an application or integration test host does configure the OpenTelemetry SDK, SMALT coexists with it because .NET broadcasts activities and measurements independently to all active listeners:

- **Sampling and `Recorded` interaction:** The runtime applies the highest `ActivitySamplingResult` returned across all listeners (`AllDataAndRecorded` > `AllData` > `PropagationData` > `None`). If an OpenTelemetry sampler returns `RecordAndSample`, `activity.Recorded` is `true` even though SMALT returns `AllData`. Conversely, if an OpenTelemetry sampler drops a span, SMALT still captures it via `AllData`.
- **Assertions under an active SDK:** Tests running alongside a recording OpenTelemetry sampler should not assert that the `Recorded` bit is unset.

## Correlate spans with MELT logs

Give the application a logger from MELT's `TestLoggerFactory`. When the application writes the live activity's IDs to structured log properties, compare those properties with the completed span captured by SMALT.

```csharp
var span = Assert.Single(telemetry.Activities);
var entry = Assert.Single(loggerFactory.Sink.LogEntries);
LoggingAssert.Contains("TraceId", span.TraceId.ToString(), entry.Properties);
LoggingAssert.Contains("SpanId", span.SpanId.ToString(), entry.Properties);
```

[Complete MELT correlation example](../examples/SMALT.Examples.MeltCorrelation/ActivityLogCorrelation.cs)

## Test an ASP.NET Core app with WebApplicationFactory

When testing an ASP.NET Core app through `WebApplicationFactory<Program>`, share one factory and `TestTelemetryCollector` per test collection with `DisableParallelization = true` so concurrent test classes cannot mix records emitted through static `ActivitySource` or fixed `Meter` names. Call `telemetry.Clear()` after creating the client (and after any setup requests) so only the target HTTP call's telemetry is asserted.

```csharp
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class OrdersTelemetryCollection : ICollectionFixture<OrdersApiFactory>
{
    public const string Name = "Orders API telemetry";
}

public sealed class OrdersApiFactory : WebApplicationFactory<Program>
{
    public TestTelemetryCollector Telemetry { get; } =
        TestTelemetryCollector.Create(options => options
            .ListenToActivitySource(OrderService.ActivitySourceName)
            .ListenToMeter(OrderMetrics.MeterName));

    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.UseTestLogging(); // Optional: MELT.AspNetCore log correlation

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) Telemetry.Dispose();
    }
}
```

### Separate span details from metric tags

The sample's `ProcessOrder` activity stops before `POST /orders` writes its response. You can inspect it as soon as the HTTP call completes. Pair `builder.UseTestLogging()` from `MELT.AspNetCore` with `factory.GetTestLoggerSink()` to correlate the span with log entries.

The span keeps the order ID and original order type. The `orders.processed` counter omits the ID and limits `order.type` to `standard`, `express` or `other`. The [endpoint tests](../examples/SMALT.Examples.AspNetCore.Tests/OrdersEndpointTests.cs) submit a custom type to check both sides of that rule.

### Check middleware and request isolation

The [pipeline tests](../examples/SMALT.Examples.AspNetCore.Tests/OrderPipelineTests.cs) use the [unreleased APIs](release-notes.md#unreleased). They listen to the `Microsoft.AspNetCore` activity source and the `Microsoft.AspNetCore.Hosting` meter. The response can arrive before hosting stops the server span or records `http.server.request.duration`, so the tests [wait for both records](guide.md#wait-for-background-work) before asserting or clearing them.

The [middleware](../examples/SMALT.Examples.AspNetCore/Program.cs) sets `order.channel` on the server activity and separately through `IHttpMetricsTagsFeature` on the duration histogram. It maps unknown channels to `other`. The tests check the channel on both signals for successful and rejected requests.

With `X-Sample-Region: west`, the server puts `sample.region` in baggage. The child inherits it without adding a tag to either span or the duration metric. Send a second request without the header and check that its baggage is empty for that key. The first request's snapshots still hold `west`.

### Follow queued work across traces

`POST /orders/queue` returns HTTP 202 once the order is enqueued. The [worker](../examples/SMALT.Examples.AspNetCore/OrderWorker.cs) starts a new trace and links its consumer activity to the producer. After the consumer stops, compare the link with the producer in the factory's collector.

```csharp
var telemetry = factory.Telemetry;
await telemetry.WaitUntilAsync(
    t => t.Activities.Any(a => a.Kind == ActivityKind.Consumer),
    TimeSpan.FromSeconds(5));

var spans = telemetry.Activities;
var producer = Assert.Single(spans, a => a.Kind == ActivityKind.Producer);
var consumer = Assert.Single(spans, a => a.Kind == ActivityKind.Consumer);
var link = Assert.Single(consumer.Links);
Assert.NotEqual(producer.TraceId, consumer.TraceId);
Assert.Equal(producer.TraceId, link.Context.TraceId);
Assert.Equal(producer.SpanId, link.Context.SpanId);
Assert.Equal(producer.TraceState, link.Context.TraceState);
Assert.Null(consumer.TraceState);
```

The pipeline tests send requests with and without `tracestate`. They also check that an invalid amount produces error statuses on the consumer and its `ProcessOrder` child, an exception event on the child and an `orders.failed` measurement, even though the HTTP request succeeded.

For a deterministic gauge test, the [queue depth test](../examples/SMALT.Examples.AspNetCore.Tests/OrderMetricsTests.cs) creates a channel without starting the worker. It pulls `orders.queue.depth` before and after removing an order and checks that the `ObservableGauge<int>` reports 1 then 0.
