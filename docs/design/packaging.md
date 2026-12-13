# Packaging decisions

- Use `SMALT` for the NuGet ID, assembly and root namespace.
- Ship one `net10.0` library with zero package dependencies. The framework
  supplies both listener APIs, and consumers can choose their test framework.
  Examples can use companion packages without adding core dependencies.
- Declare the MIT licence in package metadata. Pack the licence, README and icon
  at the package root. Use absolute links to the documentation site in the
  packed README and release notes so they resolve on NuGet.org.
  Use the SDK's `RepositoryUrl` property to record source provenance in the nuspec.
- Derive the package and assembly version from the published GitHub Release
  tag by removing the leading `v`. The library, packed consumer and examples
  share `SmaltVersion` through [Directory.Build.props](../../Directory.Build.props).
  Link each NuGet package to its GitHub Release for version-specific notes.
- Publish portable PDBs in a separate NuGet symbol package (`.snupkg`). NuGet.org
  can serve those symbols to debuggers without adding their size to the regular
  package download. The release workflow uploads and pushes the `.nupkg` and
  `.snupkg` produced by the same pack operation.
- Configure the GitHub Source Link provider as a private build dependency so
  portable PDBs map source locations to the package's exact repository commit.
  Publish repository metadata, embed untracked sources in PDBs, and enable
  deterministic source paths on GitHub Actions builds.
- Generate XML documentation (`GenerateDocumentationFile`) and ship
  `lib/net10.0/SMALT.xml` alongside `SMALT.dll` in the `.nupkg` for consumer
  IntelliSense, keeping internal helper types out of the XML documentation and
  verifying the packed file in [ci/verify-packed-consumer.sh](../../ci/verify-packed-consumer.sh).

See the [project file](../../src/SMALT/SMALT.csproj) for the manifest, the
[compatibility page](../support.md) for supported runtimes, and the
[CI guide](../../ci/README.md) for packed-consumer verification.
