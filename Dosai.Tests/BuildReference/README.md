# Build reference tests

`BuildReferenceTests` checks the `MethodCalls` rows of `methods` against the calls the build itself binds. The test copies each case under `Cases/` to a temporary directory and restores and builds the named project in Release with `dotnet msbuild`. Dosai leaves `DEBUG` undefined, as a Release build does. MSBuild also prints the project's Compile items, resolved references and analyzers. The test compiles those with the Roslyn version Dosai uses and lists every invocation, object creation and property accessor with its position and target. The compiler drops a call inside `nameof`, a call to a partial method with no implementation and a `[Conditional]` call whose symbol is not defined, and the list leaves them out too.

The list also holds the calls the compiler adds, such as disposal, enumeration and awaiter members, operators, deconstruction and base constructors. Of these, only calls into source and packages are listed, apart from base constructors, which are listed for framework types too. The IL can hold such a call under a hidden sequence point, or in a generated constructor with no sequence point, so the IL check then looks in the method or constructor that holds it.

A call counts as right when a `SourceRoslynDirect`, `SourceCandidate` or `SourceUnresolved` row has the same file, line, column and target and binds to the same assembly as the build. The baseline keeps the row's evidence kind with the call. A call whose row turns from `SourceRoslynDirect` into `SourceCandidate` therefore fails the test. For a call into a NuGet package the row must also name the package and version MSBuild resolved. Rows are compared in every source file of the built project. A row with no build call behind it is reported together with whether its statement in the built IL calls a method of that name and parameter count. Rows Dosai infers (`FrameworkModel`, `SourceRoslynVirtualCandidate`, `SourceRoslynDelegateTarget`) and calls inside a lambda converted to an expression tree are not compared.

`Baselines/<case>.json` holds the calls Dosai gets right and the rows it writes with no build call behind them. The test fails when a call in the baseline is no longer right, or a new row with no build call appears. Calls that improved are written to the test output. The test also fails when a listed call has no IL call in its statement, since the listing is then wrong.

The tests need the .NET SDK on `PATH`. They also need a network or a NuGet cache that already holds each case's packages, because every run restores. Dosai reads restored packages from `NUGET_PACKAGES` or else `~/.nuget/packages`, and the net48 and netstandard2.0 cases fail when the restore writes to another folder, as with `RestorePackagesPath`.

## Adding a case

Put the tree under `Cases/<case>/` and add `[InlineData("<case>", "<project file relative to the tree>")]` to `BuildReferenceTests`. Then write its baseline:

```bash
DOSAI_UPDATE_BUILD_REFERENCE_BASELINES=1 dotnet test Dosai.Tests/Dosai.Tests.csproj --filter "FullyQualifiedName~BuildReference.BuildReferenceTests"
```

The same command updates a baseline when a change to Dosai is meant to change it. Read the diff of the baseline before committing it.

Give each case one target framework. With `<TargetFrameworks>` MSBuild lists no Compile items unless one framework is named.
