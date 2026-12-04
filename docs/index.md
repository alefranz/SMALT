---
layout: home

hero:
  name: SMALT
  text: Spans and Metrics Assertion Library for Testing
  tagline: Minimal .NET 10 testing library for OpenTelemetry spans and metrics at the System.Diagnostics boundary — zero dependencies, ordinary test assertions.
  image:
    src: /logo_large.png
    alt: SMALT logo
  actions:
    - theme: brand
      text: Get Started
      link: /guide
    - theme: alt
      text: API Reference
      link: /api
    - theme: alt
      text: For AI Agents
      link: /agents

features:
  - title: One Combined Collector
    details: Create one disposable TestTelemetryCollector per test scenario via Create, selecting ActivitySource and Meter names by exact ordinal match.
  - title: Immutable Snapshots
    details: Capture completed activities as ActivityRecord and raw metric recordings as MeasurementRecord with read-only, non-castable snapshot surfaces.
  - title: Zero Dependencies
    details: Targets net10.0 (verified on .NET 10 and .NET 11) using only framework System.Diagnostics and System.Diagnostics.Metrics APIs.
  - title: Explicit Observable Pulls
    details: Property reads never invoke MeasureFuncs. Call PullObservableInstruments() explicitly to capture current observable gauge and counter values.
  - title: Parallel-Test Friendly
    details: Distinct source and meter names isolate parallel tests, while Clear() atomically resets captured buffers between phases of a scenario.
  - title: Companion to MELT
    details: SMALT validates emitted spans and metrics without an OpenTelemetry SDK or collector; pair it with MELT for Microsoft.Extensions.Logging assertions.
---

## Quick start

Install from NuGet.org:

```sh
dotnet add package SMALT
```

::: code-group

```csharp [Activity]
using System;
using System.Diagnostics;
using SMALT;
using Xunit;

namespace SMALT.Examples
{
    public class ActivityQuickStart
    {
        [Fact]
        public void CompletedActivityIsCaptured()
        {
            // Arrange: select the activity source by its exact name.
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToActivitySource("SMALT.Examples.ActivityQuickStart"));

            using var source = new ActivitySource("SMALT.Examples.ActivityQuickStart");

            // Act: the code under test emits through the source.
            using var activity = source.StartActivity("ProcessOrder");
            activity?.SetTag("order.id", 42);
            activity?.Stop();

            // Assert: ordinary xUnit assertions on the captured record.
            var record = Assert.Single(telemetry.Activities);
            Assert.Equal("ProcessOrder", record.OperationName);
            Assert.Equal(42, record.Tags["order.id"]);
        }
    }
}
```

```csharp [Metric]
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using SMALT;
using Xunit;

namespace SMALT.Examples
{
    public class MetricQuickStart
    {
        [Fact]
        public void EmittedMeasurementIsCaptured()
        {
            // Arrange: select the meter by its exact name.
            using var telemetry = TestTelemetryCollector.Create(options =>
                options.ListenToMeter("SMALT.Examples.MetricQuickStart"));

            // Act: the code under test records through the meter.
            ProcessOrder();

            // Assert: ordinary xUnit assertions on the captured measurement.
            var measurement = Assert.Single(telemetry.Measurements);
            Assert.Equal("orders.processed", measurement.InstrumentName);
            Assert.IsType<long>(measurement.Value);
            Assert.Equal(5L, measurement.Value);
            Assert.Equal("standard", measurement.Tags["order.type"]);
        }

        private static void ProcessOrder()
        {
            using var meter = new Meter("SMALT.Examples.MetricQuickStart");
            var counter = meter.CreateCounter<long>("orders.processed");
            counter.Add(5, new KeyValuePair<string, object?>("order.type", "standard"));
        }
    }
}
```

:::

## Explore the docs

- [Consumer Guide](/guide) — installation, async/DI usage, selection, tags, events/links, numeric assertions, observable instruments, disposal, `Clear()`, and MELT correlation.
- [API Reference](/api) — exact public contracts for the six exported types (`TestTelemetryCollector`, `TestTelemetryOptions`, `ActivityRecord`, `ActivityEventRecord`, `ActivityLinkRecord`, `MeasurementRecord`) and common failure cases.
- [Reference for AI Agents](/agents) — compact, versioned reference for AI coding agents writing SMALT tests.
- [Support Policy & Known Limitations](/support) — supported runtimes (`.NET 10` and `.NET 11`), zero-dependency policy, and documented boundaries.
- [Release Notes](/release-notes) — what `SMALT` `0.1.0` contains.
