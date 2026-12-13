# Compatibility

| Item | Details |
| --- | --- |
| Package target | `net10.0` |
| Tested runtimes | .NET 10 and .NET 11 |
| Package dependencies | None |
| Licence | MIT |

The package uses the framework's built-in `ActivitySource` and `Meter` APIs. A .NET 11 test project uses the same library assembly as a .NET 10 test project. Projects targeting .NET 8, .NET 9, .NET Framework or .NET Standard need to move to .NET 10 or later to use the package.

W3C trace flags can differ between .NET 10 and .NET 11. When checking the recorded bit, use `ActivityTraceFlags.Recorded`. [See the sampling details.](testing-patterns.md#check-sampling-and-trace-flags)

## What SMALT captures

SMALT checks emitted activities and raw measurements. Use it to assert on span names, relationships, attributes and events, or the values and attributes recorded by a metric instrument. Exporter configuration, metric aggregation and backend ingestion are outside the scope of these tests.

For the availability of trace state, baggage, instrument types and asynchronous waits, see the [release notes](release-notes.md#unreleased).

The [API reference](api.md) describes the captured records. For `Microsoft.Extensions.Logging` output, see [MELT](https://github.com/alefranz/MELT).
