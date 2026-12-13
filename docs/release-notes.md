# Release notes

See [GitHub Releases](https://github.com/alefranz/SMALT/releases) for the notes and source tag for each published version.

## Changes since 0.1.0

- Wait for a matching activity or measurement with `TestTelemetryCollector.WaitUntilAsync`. A capture or `Clear()` prompts another check without polling.
- Inspect W3C trace state and local or inherited baggage on a stopped activity with `ActivityRecord.TraceState` and `ActivityRecord.Baggage`.
- Check which instrument emitted a value with `MeasurementRecord.InstrumentType`, even when several instruments record the same numeric type.
- Follow the [ASP.NET Core examples](testing-patterns.md#test-an-aspnet-core-app-with-webapplicationfactory) from HTTP middleware to a linked worker trace, including rejected orders, bounded metric tags and an observable queue depth gauge.

Try these changes in the [examples built from source](../examples/README.md#run-the-examples).

## 0.1.0

Initial release for .NET 10 and .NET 11.

- Capture completed activities, including identifiers, tags, events and links.
- Capture raw metric measurements with their original numeric types, instrument metadata and tags.
- Select activity sources and meters by name in one disposable collector.
- Read observable gauges and counters when your test chooses to pull them.
- Use `Clear()` to reset captured records between test steps.

[NuGet package](https://www.nuget.org/packages/SMALT/0.1.0) · [Source tag](https://github.com/alefranz/SMALT/tree/v0.1.0)
