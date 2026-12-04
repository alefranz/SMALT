# Testing patterns

## Capture static sources and meters

A static or singleton `ActivitySource` or `Meter` can already exist when the test starts. Create the collector with its name before calling the code under test. SMALT discovers existing sources and instruments, then captures new activity starts and measurements. Let activities finish and await any work that emits telemetry before asserting.

### Isolate tests that share a name

Capture is process-wide. Two collectors that select the same name can both see the same emissions, even when each test builds its own service provider.

For fixed names in xUnit, put the test classes that exercise those names in the same collection by adding `[Collection("Orders telemetry")]` to each class. With xUnit's default collection parallelism, those tests run serially within the assembly. If other collections can emit through the same names, group those tests together too, or use `[CollectionDefinition("Orders telemetry", DisableParallelization = true)]` to run the collection separately from the other collections. [xUnit parallelism guide](https://xunit.net/docs/running-tests-in-parallel)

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

For fixed names, SMALT matches by name across service providers. Use the test collection pattern above.

## Inspect spans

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
var parent = Assert.Single(telemetry.Activities, span => span.OperationName == "Checkout");
var child = Assert.Single(telemetry.Activities, span => span.OperationName == "ChargePayment");

Assert.Equal(parent.TraceId, child.TraceId);
Assert.Equal(parent.SpanId, child.ParentSpanId);
```

For explicit parents, hierarchical IDs and prior reads of the live identifiers, see the [identifier design notes](design/api-decision.md#4-snapshot-ownership).

### Check sampling and trace flags

SMALT requests `ActivitySamplingResult.AllData` so the activity can carry tags and events. This request leaves the `Recorded` bit unset for an otherwise unsampled root with only SMALT listening. If application code checks `activity.Recorded` before emitting some telemetry, arrange for a listener or sampler to record the activity in that test. To check whether the activity requested data for tags and events, inspect `activity.IsAllDataRequested`.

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

## Correlate spans with MELT logs

Give the application a logger from MELT's `TestLoggerFactory`. When the application writes the live activity's IDs to structured log properties, compare those properties with the completed span captured by SMALT.

```csharp
var span = Assert.Single(telemetry.Activities);
var entry = Assert.Single(loggerFactory.Sink.LogEntries);
LoggingAssert.Contains("TraceId", span.TraceId.ToString(), entry.Properties);
LoggingAssert.Contains("SpanId", span.SpanId.ToString(), entry.Properties);
```

[Complete MELT correlation example](../examples/SMALT.Examples.MeltCorrelation/ActivityLogCorrelation.cs)
