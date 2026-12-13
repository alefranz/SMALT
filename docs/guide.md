# Getting started

SMALT captures activities from `ActivitySource` and raw measurements from `Meter`. Use it to check the telemetry your application emits with your usual test framework.

For logs emitted through `Microsoft.Extensions.Logging`, use SMALT's companion testing library, [MELT](https://github.com/alefranz/MELT).

## Install SMALT

In an existing test project targeting .NET 10 or later, run `dotnet add package SMALT`. For a fresh xUnit project, run these commands from an empty directory.

```sh
dotnet new xunit -n TelemetryTests -f net10.0
cd TelemetryTests
dotnet add package SMALT
```

## Capture an activity

Replace the generated `UnitTest1.cs` with the test below, then run `dotnet test`.

```csharp
using System.Diagnostics;
using SMALT;
using Xunit;

public class ActivityQuickStart
{
    [Fact]
    public void ProcessOrderEmitsAnActivity()
    {
        const string sourceName = "Example.Orders";
        using var telemetry = TestTelemetryCollector.Create(options =>
            options.ListenToActivitySource(sourceName));

        using var source = new ActivitySource(sourceName);
        using (var activity = source.StartActivity("ProcessOrder"))
        {
            activity?.SetTag("order.id", 42);
        }

        var span = Assert.Single(telemetry.Activities);
        Assert.Equal("ProcessOrder", span.OperationName);
        Assert.Equal(42, Assert.IsType<int>(span.Tags["order.id"]));
    }
}
```

`ListenToActivitySource` selects the source by name. When the `using` block ends, the activity stops and SMALT captures its name, tags and other details. You can also stop an activity explicitly before asserting.

## Capture a metric

Add a file named `MetricQuickStart.cs` and run `dotnet test` again. Select the meter by name, then read `Measurements` after the code records a value.

```csharp
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using SMALT;
using Xunit;

public class MetricQuickStart
{
    [Fact]
    public void RecordsAnOrderMeasurement()
    {
        const string meterName = "Example.OrderMetrics";
        using var telemetry = TestTelemetryCollector.Create(options =>
            options.ListenToMeter(meterName));

        using var meter = new Meter(meterName);
        var counter = meter.CreateCounter<long>("orders.processed");
        counter.Add(1, new KeyValuePair<string, object?>("order.type", "standard"));

        var measurement = Assert.Single(telemetry.Measurements);
        Assert.Equal("orders.processed", measurement.InstrumentName);
        Assert.Equal(1L, Assert.IsType<long>(measurement.Value));
        Assert.Equal("standard", Assert.IsType<string>(measurement.Tags["order.type"]));
    }
}
```

Each `Add` on a counter or `Record` on a histogram produces its own measurement. SMALT preserves the numeric type, so you can assert on the `long` recorded above or, for example, the `double` recorded by a histogram. Histogram tests can check individual values. Exported totals, buckets and other aggregations are outside the scope of these tests.

With the [unreleased build](release-notes.md#unreleased), you can also check the instrument itself. Add `Assert.Equal(typeof(Counter<long>), measurement.InstrumentType);` to distinguish the counter from a histogram that also records `long` values.

## Test your application code

1. Find the names your application passes to `ActivitySource`, `Meter` or `IMeterFactory`.
2. Create the collector before running the code that emits the telemetry. Keep it in a `using` declaration for the test.
3. Call the application code as you normally would. Await async work and let activities stop before checking the records.
4. If you capture several operations or instruments, filter by `OperationName` or `InstrumentName` when you assert.

One collector can capture both signals. Match the exact, case-sensitive names and call the selection methods again for each additional source or meter.

```csharp
using var telemetry = TestTelemetryCollector.Create(options => options
    .ListenToActivitySource("MyApp.Orders")
    .ListenToMeter("MyApp.Orders"));
```

A source or meter can already exist when you create the collector, including static fields used by the application. [See testing patterns for dependency injection and shared names.](testing-patterns.md#capture-static-sources-and-meters)

## Read an observable instrument

Observable gauges and counters run their callbacks when you call `PullObservableInstruments()`. For example, add this test to the `MetricQuickStart` class.

```csharp
[Fact]
public void ReadsTheCurrentQueueDepth()
{
    const string meterName = "Example.Queue";
    using var telemetry = TestTelemetryCollector.Create(options =>
        options.ListenToMeter(meterName));

    using var meter = new Meter(meterName);
    var depth = 3;
    meter.CreateObservableGauge<int>("queue.depth", () => depth);

    telemetry.PullObservableInstruments();
    depth = 5;
    telemetry.PullObservableInstruments();

    Assert.Collection(telemetry.Measurements,
        first => Assert.Equal(3, Assert.IsType<int>(first.Value)),
        second => Assert.Equal(5, Assert.IsType<int>(second.Value)));
}
```

Each pull appends a record for each value it receives. Reading `Measurements` only reads values already captured. If an observable callback throws, the pull continues with the other instruments, then throws an `AggregateException`.

## Wait for background work

If the application exposes a completion task, await it first. When an HTTP response only acknowledges queued work, the [unreleased build](release-notes.md#unreleased) lets you wait for the worker's activity to stop. In an async test with `System`, `System.Diagnostics` and `System.Linq` in scope, use the collector that was listening when you submitted the order.

```csharp
await telemetry.WaitUntilAsync(
    t => t.Activities.Any(a => a.OperationName == "DequeueOrder"),
    TimeSpan.FromSeconds(5));

var worker = Assert.Single(telemetry.Activities, a => a.OperationName == "DequeueOrder");
Assert.Equal(ActivityStatusCode.Unset, worker.Status);
```

This example assumes one order. Wait for the record to appear, then assert on its contents so an unexpected status produces an assertion failure. The collector checks existing records immediately and rechecks after captures or `Clear()`. Keep the condition quick and free of side effects. Observable instruments still require an explicit pull. [Wait options and exceptions](api.md#testtelemetrycollector)

## Reset capture between steps

Use `telemetry.Clear()` after setup if it emitted records you want to discard. It clears both collections and keeps the collector listening. Wait for setup work to finish before clearing so that its callbacks have already run. At the end of the test, disposal releases the listeners and leaves the captured records available for inspection.

## Troubleshoot capture

| Symptom | What to check |
| --- | --- |
| `StartActivity()` returns `null` | The runtime creates an activity only if a listener requests it. Create the collector before starting the activity and check the exact source name. |
| A started activity is missing | Capture happens at stop. A `using var activity` declared in the test method lives until the end of that scope. Put it in a nested `using` block or call `Stop()` before asserting. |
| Code guarded by `activity.Recorded` did not run | SMALT requests `AllData`, which collects tags and events without setting the recorded bit. [Check sampling and trace flags.](testing-patterns.md#check-sampling-and-trace-flags) |
| A measurement is missing | Register the collector before the measurement is recorded and match the meter name, which belongs to the `Meter`, rather than the instrument name. Call `PullObservableInstruments()` for an observable instrument. |
| There are extra records | Select names unique to the scenario where possible. If tests must use a fixed name, group them so they run serially. [Isolate tests that share a name.](testing-patterns.md#isolate-tests-that-share-a-name) |
| The counter value looks wrong | Check which individual call produced the measurement. Several calls to `Add(1)` produce several records with a value of `1`. |

## More examples

- [Testing patterns](testing-patterns.md) · Dependency injection, span events and links, trace flags, histograms and MELT correlation.
- [ASP.NET Core integration test example (WebApplicationFactory)](../examples/SMALT.Examples.AspNetCore.Tests/OrdersEndpointTests.cs)
- [Filtering noisy sources and meters](../examples/SMALT.Examples/SelectionAndNoisySources.cs)
- [Run the example projects](../examples/README.md)
