# Examples

These xUnit tests show [how to use SMALT](../docs/guide.md) with activities, metrics and observable instruments. The MELT example shows how to correlate a captured span with application logs.

## Run the examples

From the repository root with the .NET 10 SDK or later, run the following in a shell. Keep the .NET 10 runtime installed to run the tests.

```sh
export NUGET_PACKAGES="$(mktemp -d)"
dotnet pack src/SMALT/SMALT.csproj -c Release -o examples/packages
dotnet test examples/SMALT.Examples.slnx
```

The example projects restore SMALT from `examples/packages`. A fresh package cache ensures they use the package you just built even when its version matches an earlier build.
