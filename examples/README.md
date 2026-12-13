# Examples

These xUnit tests show [how to use SMALT](../docs/guide.md) and apply [testing patterns](../docs/testing-patterns.md) with activities, metrics and observable instruments. The MELT example shows how to correlate a captured span with application logs, and the ASP.NET Core sample demonstrates end-to-end HTTP integration testing with `WebApplicationFactory`.

## Example index

| Example | What it demonstrates |
| --- | --- |
| [ActivityQuickStart.cs](SMALT.Examples/ActivityQuickStart.cs) | Captures a completed activity and asserts on its operation name and tags. |
| [MetricQuickStart.cs](SMALT.Examples/MetricQuickStart.cs) | Captures a counter measurement and asserts on its instrument name, typed value and tags. |
| [AsyncAndDiUsage.cs](SMALT.Examples/AsyncAndDiUsage.cs) | Captures activity tags set across an `await` boundary and tests code resolving `ActivitySource` and `IMeterFactory` from dependency injection. |
| [EventsLinksAndTags.cs](SMALT.Examples/EventsLinksAndTags.cs) | Inspects custom span events, recorded exceptions (`AddException`), span `Status`, `StatusDescription`, `Kind`, span links and duplicate tag key behaviour. |
| [NumericAssertions.cs](SMALT.Examples/NumericAssertions.cs) | Verifies preserved numeric types (`int`, `double`, `decimal`) and raw per-recording histogram measurements. |
| [ObservableInstruments.cs](SMALT.Examples/ObservableInstruments.cs) | Pulls scalar and tagged `Measurement<T>` observable gauges and up-down counters with `PullObservableInstruments()` and confirms reading `Measurements` does not trigger a pull. |
| [ParentChildAndPropagation.cs](SMALT.Examples/ParentChildAndPropagation.cs) | Captures nested parent–child spans and verifies distributed trace propagation from an explicit incoming `ActivityContext`. |
| [SamplingDisposalAndInterference.cs](SMALT.Examples/SamplingDisposalAndInterference.cs) | Demonstrates `AllData` sampling, checking the `Recorded` bit via `ActivityContext.Parse`, enabling `activity.Recorded`-guarded code with a recording `ActivityListener`, post-disposal inspection, `Clear()` versus `Dispose()`, and isolation between distinct source names. |
| [SelectionAndNoisySources.cs](SMALT.Examples/SelectionAndNoisySources.cs) | Selects multiple activity sources, ignores unrelated noisy sources, and shows that options are frozen at collector creation. |
| [ActivityLogCorrelation.cs](SMALT.Examples.MeltCorrelation/ActivityLogCorrelation.cs) | Correlates a span captured by SMALT with structured logs captured by [MELT](https://github.com/alefranz/MELT) via matching `TraceId` and `SpanId` properties. |
| [SMALT.Examples.AspNetCore](SMALT.Examples.AspNetCore/Program.cs) & [OrdersEndpointTests.cs](SMALT.Examples.AspNetCore.Tests/OrdersEndpointTests.cs) | Hosts a minimal ASP.NET Core API (`ActivitySource` + `IMeterFactory`) with `WebApplicationFactory<Program>`, isolates tests via xUnit `[Collection]`, clears telemetry between tests, verifies error status/exception events, and optionally correlates logs via `MELT.AspNetCore`. |
| [OrderPipelineTests.cs](SMALT.Examples.AspNetCore.Tests/OrderPipelineTests.cs) | Checks baggage inheritance and request isolation, verifies middleware attributes on the server span and request duration metric, follows an incoming W3C trace and verifies how a [background worker](SMALT.Examples.AspNetCore/OrderWorker.cs) links to the producer and reports rejected orders after HTTP 202. |
| [OrderMetricsTests.cs](SMALT.Examples.AspNetCore.Tests/OrderMetricsTests.cs) | Pulls the queue depth gauge before and after removing an order, with the worker stopped so the test controls the queue. |

## Run the examples

From the repository root with the .NET 10 SDK or later, run the following in a shell. Keep the .NET 10 runtime installed to run the tests.

```sh
export NUGET_PACKAGES="$(mktemp -d)"
dotnet pack src/SMALT/SMALT.csproj -c Release -o examples/packages
dotnet test examples/SMALT.Examples.slnx
```

The example projects restore SMALT from `examples/packages`. A fresh package cache ensures they use the package you just built even when its version matches an earlier build.
