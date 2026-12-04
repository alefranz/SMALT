# SMALT

<img align="right" width="112" height="112" src="logo.png" alt="SMALT logo" />

**S**pans and **M**etrics **A**ssertion **L**ibrary for **T**esting.

[![NuGet](https://img.shields.io/nuget/v/SMALT?logo=nuget)](https://www.nuget.org/packages/SMALT/)

SMALT lets you test the activities (OpenTelemetry spans) and metric measurements your .NET code emits. It captures them from an `ActivitySource` or `Meter` without an OpenTelemetry SDK or backend.

SMALT was inspired by [MELT](https://github.com/alefranz/MELT), the library for testing logs emitted through `Microsoft.Extensions.Logging`. Both libraries let you capture what your code emits and check it with your usual test assertions.

## Getting started

Use a test project targeting .NET 10 or later. To start from an empty directory, create an xUnit project and install SMALT.

```sh
dotnet new xunit -n TelemetryTests -f net10.0
cd TelemetryTests
dotnet add package SMALT
```

Replace `UnitTest1.cs` with this test.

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

Run `dotnet test`. The activity is captured when the `using` block ends. In your own test, select the exact name your application uses and call the code that emits the activity.

## Documentation

- [Guide](https://alefranz.github.io/SMALT/guide) · Capture metrics, test your own code and troubleshoot missing records.
- [API reference](https://alefranz.github.io/SMALT/api) · Look up collector methods and record properties.
- [Release notes](https://alefranz.github.io/SMALT/release-notes)
