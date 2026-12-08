# Migration to schema 5.1.0

Schema 5.1.0 ships with the target-framework-aware analysis (issue #56 follow-up). It is the
schema that Dosai 5.0.0 writes, and it builds on the .NET 11 / C# 15 changes described in
[migration-5.0.md](migration-5.0.md); a consumer moving from 4.1.0 reads both guides. The changes
are additive except for one restructured property and the call-graph ids of lambdas and local
functions; v5 is a new major, so these were made under the breaking-changes-allowed policy
instead of keeping a lossy encoding.

## `CustomAttributes[].ConstructorArguments` is restructured (breaking)

`ConstructorArguments` was `List<string>`: one comma-joined string per constructor argument, with
array arguments flattened. It is now `List<CustomAttributeArgumentInfo>`, a lossless structured
form:

```json
{
  "Name": "InlineDataAttribute",
  "ConstructorArguments": [
    {
      "Type": "object?[]",
      "IsArray": true,
      "IsNull": true
    }
  ]
}
```

- A null constant - `[Attr(null)]`, including a null array reference - sets `IsNull`; `Value` and
  `Elements` are null. Reading these was the issue-#56 crash: `FormatTypedConstant` threw
  `NullReferenceException` on them and one attribute aborted the whole scan.
- An array constant sets `IsArray` and lists its elements in `Elements`, in source order. An
  empty array is an empty list, distinct from `IsNull`. Elements recurse, so jagged arrays nest.
- A scalar constant carries its text in `Value` (formatted invariantly).
- `Type` carries the argument type's display string (`"string[]"` from the Roslyn source path,
  `"System.String[]"` from the assembly/reflection path - the two paths agree on everything
  else by test).

`IsArray` and `IsNull` are nullable and omitted when false, so scalar output stays compact.

This restructure is what makes `[Attr(null)]`, `[Attr]`, `[Attr("")]`, and
`[Attr(new object?[] { null })]` distinguishable - impossible in the old comma-joined string,
where a null array, an empty array, and a wrapped empty string all collapsed to `""`.

## `NamedArguments[].Value` can be null (additive)

`[Attr(Name = null)]` now serializes as `"Value": null` instead of the empty string. The property
is annotated `JsonIgnore(Condition = Never)` so it is still emitted when null (the serializer's
`WhenWritingNull` default would silently drop it). Verified against the emitted JSON.

## The assembly/reflection path now matches the source path (fix)

Assembly-only analysis used to stringify array-valued attribute arguments as
`System.Collections.ObjectModel.ReadOnlyCollection\`1[...]`. Constructor arguments now produce the
same structured encoding as the source path, verified agreeing on a built .NET 8 assembly.

Named arguments keep their scalar string shape on both paths: a null named argument is now a real
null, but an array-valued named argument still flattens comma-joined, so a null element there is
not distinguishable from an empty string. Array-valued named arguments are rare - the issue-#56
shapes (`[InlineData(null)]`, `[DataRow(null)]`, `[Routes(null)]`) are all constructor arguments.

## `Metadata.TargetFrameworks`, `Metadata.GuardTargetFramework` and `Metadata.SchemaVersion` (additive)

`Metadata.TargetFrameworks` lists every target framework detected for the scan root (null when
nothing was detected; a `Diagnostics` note marks that fallback).
`Metadata.GuardTargetFramework` names the single one of them that conditional-compilation guards
were evaluated against - the most modern target a multi-target project declares. It is reported
separately because it, not the list, decides which `#if` arms appear in the results; when a
project declares several targets, a `Diagnostics` note repeats the choice.
`Metadata.SchemaVersion` is `"5.1.0"`.

Consumers that group or diff results by target should read `GuardTargetFramework`, not the first
entry of `TargetFrameworks` - the list is in declaration order, which is frequently oldest-first.

## Guards resolve per project; `Metadata.ProjectGuardTargetFrameworks` (behavioral, additive)

Each C# and F# file's `#if` arms now resolve against its **nearest project** at or above it within
the scan root (the project's own target framework, else the nearest `Directory.Build.props`, else
`Directory.Build.targets`), instead of one target for the whole tree. In a tree holding a net48
project and a net8.0 project, the net48 project's `#if NETFRAMEWORK` members appear again and the
net8.0 project keeps its `#if NET8_0` members. Files outside every project, and files of a project
whose target is an MSBuild property reference (`$(NetCoreAppCurrent)`), resolve against
`GuardTargetFramework` as before. A single-file scan (`--path src/App/Program.cs`) reads its
project from the file's directory, so its guards, `TargetFrameworks` and `GuardTargetFramework`
follow that project instead of the latest-modern-net fallback.

On a tree with more than one project whose target is readable,
`Metadata.ProjectGuardTargetFrameworks` lists each project (path relative to the scan root,
`/`-separated), its detected targets and the one its files' guards used, sorted by path; the
multiple-targets `Diagnostics` note says the evaluation was per project. Single-project trees
leave it null.

```json
"ProjectGuardTargetFrameworks": [
  { "Project": "Legacy/Legacy.csproj", "TargetFrameworks": ["net48"], "GuardTargetFramework": "net48" },
  { "Project": "Modern/Modern.csproj", "TargetFrameworks": ["net8.0"], "GuardTargetFramework": "net8.0" }
]
```

## Field-like `Events[]` resolve their event symbol (behavioral)

A field-like event (`public event EventHandler Changed;`) is declared by its variable declarator,
which Roslyn resolves to an event symbol; the previous field-symbol cast was always null, so every
such record reported the compilation's name (`Dosai.SourceAnalysis.CSharp`) as `Namespace`, no
`ImplementedInterfaces` and the compilation's assembly and module. They now carry the event's
real namespace, containing type, interfaces, assembly and module, like `add`/`remove` events.

## Lambda and local-function call-graph ids (breaking for their ids)

An anonymous function's symbol has no name, so its call-graph id was `Ns.Type.(params):ret`: every
lambda of a type with the same parameter and return types was one node, whose callees merged
across every member that declared such a lambda (a lambda in an unreachable method looked
reachable through its twin in a reachable one). A local function's id was that of a same-named
member of the type. Both are now named after the member that declares them, the way the compiler
names the methods it generates:

- `Ns.Type.<Run>lambda2():void` - the second anonymous function (lambda or `delegate { }`) in the
  type's members named `Run`, counting every overload and partial part in source order and
  nested lambdas after the one containing them. Constructors are `<.ctor>`, getters `<get_P>`,
  field and auto-property initializers the field or property name, top-level statements
  `<<Main>$>`. Visual Basic lambdas follow the same scheme.
- `Ns.Type.<Run>Helper():int` - a local function; a second local function of the same name in
  the same members is `<Run>Helper|2`.
- `Ns.Type.<Run>query1(int):bool` - a lambda the compiler makes of a query expression's clause
  (`where`, `select`, `from ... from`, `join`, ...), named after the query: the first query
  expression in `Run`'s members. Its clauses' lambdas share that name and differ by signature.

The ids appear in `CallGraph.Nodes[].Id`, edge `SourceId`/`TargetId`, `MethodCalls[]`, reachability
and data-flow `methodId` properties. `MethodCalls[].CallerMethod` and, for a lambda or local
function target, `CalledMethod` carry the same name (`<Run>lambda2`) instead of an empty string,
`lambda expression` or the local name. Like the compiler's `<Run>b__0_0`, these nodes are
compiler-generated for the `DeadCode[]` report, which no longer lists lambdas on their own.

Calls in a primary constructor's base-type arguments (`class D(int x) : B(x)`, records
included) were missing from the call graph, the base constructor call among them. They are now
the constructor's calls, like a `: base(...)` initializer's.

## Reference-assembly sources and duplicate declarations (behavioral, `Diagnostics`)

Reference-assembly source - GenAPI API-surface stubs whose bodies only `throw null` (or return
`null`/`default`), or that carry the `aka.ms/api-review` header, such as dotnet/runtime's `ref/`
folders - no longer compiles its redeclarations of types a non-stub file of the tree also
declares. Compiling both declared every member twice, and calls on those members bound
ambiguously and differently between runs. A stub that declares nothing else is left out whole; a
stub that also declares types no other file does is compiled with only those, on their original
lines, so calls into API surface that has no implementation in the tree still bind. The
redeclarations no longer contribute `Methods[]`, `Properties[]` or other inventory records (they
duplicated the implementation's), and `Diagnostics` entries name how many stubs were skipped and
how many trimmed, with examples. A stub folder scanned on its own is analyzed as before. Types still declared by more than one file without all declarations being partial
(per-platform or per-target variants compiled together) get a `Diagnostics` entry of their own.
The same partition applies to `dataflows` and `crypto`.

## Framework references in self-contained builds (behavioral, `Diagnostics`)

The self-contained single-file `-full` binaries analyzed with no framework metadata references
at all on any machine without a shared framework at least as new as their own, so every BCL call
was `Unresolved:` and framework purls were wrong or Low. They now reference their bundled
runtime; any build falls back to the newest installed shared framework of any version, with a
`Diagnostics` note when that is older than Dosai's own. When no framework reference can be
resolved at all, `Diagnostics` says so and the unresolved-call note no longer recommends
restoring the tree. The restore hint "Found project.assets.json but no package assemblies were
resolved" now appears only when the assets file declares packages.

Every build now references the same framework: the shared framework's assemblies, including the
`System.Private.*` implementations its facades forward to (without them a bundled build left
`Uri`, `XmlDocument`, `XDocument` and `DataContractSerializer` unresolved). A non-bundled run
(`dotnet run`, the test host) no longer references Dosai's own dependencies as well - Roslyn,
System.CommandLine, FSharp.Compiler.Service - which bound an unrestored tree's calls into those
packages to Dosai's copies; released builds never did.

## Containment (behavioral)

A malformed attribute no longer aborts the scan, on either pipeline: the affected symbol's
(source) or member's (assembly) attribute list degrades to empty and a message is appended to
`Diagnostics`. On the assembly path this previously cost every remaining type in that file,
because the only handler was per-assembly. An unhandled exception in any CLI
command writes the exception to stderr, returns a non-zero exit code, and notes when the output
file already holds a partial result.

## Locale-independent output (fix, issue #63)

Output no longer depends on the locale of the machine running Dosai. Under a Turkish locale,
`Attributes` and parameter `Type` title-cased `internal` and `int` as `İnternal` and `İnt`; under
a Swedish locale, data-flow `Summary` text rendered a negative argument index with U+2212. Graph
sidecars and CBOM properties, `query` number comparisons (a German locale read `7.5` as 75) and
the `--debug` timestamps were locale-dependent in the same way. Consumers that normalized these
values can drop the normalization; everything except the per-run timestamps and CBOM serial
number is byte-identical across locales.

## Call-graph dispatch (behavioral, issues #64 and #65)

- A call to a generic method declared on a generic interface (`IBuilder<T>.Join<TEntity>()`) no
  longer aborts `methods` with `InvalidOperationException`; its implementations get their
  `SourceRoslynVirtualCandidate` edges like any other interface call.
- `base.M()` (VB `MyBase.M()` / `MyClass.M()`) no longer gets a dispatch-candidate edge to
  overrides: it is a non-virtual call and runs exactly the bound method.
- A call site with 32 or more candidate implementations kept only the first candidate; it now
  keeps 16, instantiated types first, like a call site with fewer candidates.
- A type implementing two constructions of one generic interface (`IHandler<int>` and
  `IHandler<string>`) yields its candidate edge once per call site instead of once per
  construction.
- Should Roslyn throw while resolving a candidate, the scan continues without that candidate and
  `Diagnostics` gains `Dispatch resolution failed at N call site(s), first <file>:<line> (...)`.
- A source file with an upper-case extension (`Program.CS`) is analyzed; it was parsed but its
  members never reached the inventory.

Symbol analysis also runs on one worker per processor (`DOSAI_SYMBOL_ANALYSIS_WORKERS` caps it);
the output is identical for every worker count.

## Crypto output streaming and `--crypto-dataflows` (issue #75)

The `crypto` command serializes both output formats (`dosai` and `cyclonedx`) straight to the
output file instead of building the document as one string; graph sidecars and the
methods/dataflows graph exports are written through a `StreamWriter` the same way. Default
output is byte-identical to the previous string-based path - only `Metadata.GeneratedAt` (and
the CycloneDX `serialNumber` GUID, both already per-run values) differ between two runs.

A new `crypto` option bounds the output's size on large trees, where `CryptoDataFlows` is
roughly 90% of the native JSON and the whole-document string passed the .NET array limit and
crashed with `OutOfMemoryException`:

- `--crypto-dataflows full` (default): unchanged output.
- `--crypto-dataflows slices`: `CryptoDataFlows.Nodes` and `.Edges` keep only the nodes and edges
  the slices reference (in result order), so every `DataFlowSliceIds` value on materials,
  operations, and findings still resolves. `CryptoDataFlows.Statistics.NodeCount`, `EdgeCount`,
  `SourceCount`, and `SinkCount` are recomputed over the retained collections; `SliceCount` and
  `FilesAnalyzed` are unchanged. Referential integrity holds for every other id-carrying
  collection too: `PackageReachability.NodeIds`/`EdgeIds` and `DangerousApiReachability.NodeIds`
  are pruned to the retained ids and entries left with no id evidence of any kind (no node, edge,
  slice, or entry-point ids) are dropped; weakness candidates and exploit chains keep their
  findings but lose trimmed node references (`SourceId`/`SinkId`, `SourceNodeId`/`SinkNodeId`
  become null); `SanitizedFlow.SourceIds` keeps only retained nodes. The `Reachable` flag,
  confidence, categories, and locations on retained reachability entries keep describing the
  full analysis.
- `--crypto-dataflows none`: the `CryptoDataFlows` property is omitted entirely. The
  `DataFlowSliceIds` lists, the `dosai:crypto:dataFlowSliceIds`-style properties, and
  `Statistics` (including `CryptoDataFlowSliceCount`, which still reflects the analysis) are
  kept; those slice ids intentionally reference the omitted graph.

The option applies to the JSON only. Crypto graph sidecars (`--graph-format`) always carry the
full graph: they are written before the detail trim, so `--crypto-dataflows none` plus
`--graph-format` produces sidecars and a graph-less JSON instead of failing after doing all the
work.

The MCP `dosai.crypto` tool takes the same value as an optional `crypto_dataflows` argument
(default `full`); unknown values are rejected in both the CLI (parse error) and the MCP tool
(JSON-RPC error).

Consumers that read only `Assets`, `Operations`, and `Materials` (cdxgen's crypto path) should
pass `none`.

## `methods --sections` (issue #96)

`methods` accepts a new option naming the top-level sections to write, additive like
`--crypto-dataflows` above and for the same reason: a consumer that reads part of the report
pays for the whole file otherwise. `--sections` takes one comma-separated list of section
names, matched case-insensitively with duplicates collapsed; the valid names are the
`MethodsSlice` sections in contract order, and an unknown name (or a list naming nothing)
fails before any analysis runs, exit code 1, leaving `--o` untouched. Without the flag the
output is byte-identical to before.

- `Metadata` is always written, whether or not it is listed; the written sections keep contract
  order whatever order the list gives.
- The option is write-only: analysis, `Diagnostics` and every kept section are exactly what an
  unfiltered run produces, `.nupkg` inputs honour it, and `--callgraph-format` exports the full
  graph whatever the selection.
- A new `Metadata.OmittedSections` (schema addition) lists the omitted section names in
  contract order, present only when at least one section was omitted. The property-level ignore
  condition keeps the key out of `agent-context`, `dataflows` and `crypto` output, which share
  `AnalysisMetadata`; those outputs are byte-identical to before.

Consumers that read the nine sections cdxgen reads should pass
`--sections Metadata,Dependencies,MethodCalls,AssemblyInformation,CallGraph,PackageReachability,Services,ApiEndpoints,AiComponents`;
on the issue's generated tree that cuts the report by 60%, and by 58-62% on real trees. See
`docs/commands.md` ("Output size") for which sections reference ids in which others, so a
consistent subset can be chosen.

The MCP `dosai.methods` tool takes the same list as an optional `sections` argument (default:
every section).

## Tree framework references and global usings (issue #74)

Calls into ASP.NET Core, Windows Desktop and package APIs now bind on trees that reference
them, which changes several outputs additively:

- Semantic binding: a Web/Worker/desktop project's calls (`WebApplication.CreateBuilder`,
  `ILogger.LogWarning`, `UseSerilog`, ...) resolve instead of reporting `SourceUnresolved`, so
  `MethodCalls`, the call graph, reachability and `PackageReachability` gain edges they never
  had. `Methods[].MethodCalls` target ids and the `Semantic binding failed for N call sites`
  counts change accordingly.
- New `Diagnostics` entries: reference packs used and their versions when not an exact
  target-major match, assemblies dropped as duplicates between packs, missing packs (with
  install-the-SDK guidance instead of restore/build advice when restoring cannot help), global
  usings that differ between projects, stale or multiple `GlobalUsings.g.cs` files, and
  condition-carrying `<Using>` items that were applied without evaluating the condition.
- The synthetic implicit-usings tree now follows the project's SDK (base list plus the Web,
  Worker and Windows Forms additions, `System.Net.Http.Json` on .NET 11+, no `System.Net.Http`
  on .NET Framework targets) and the project's `<Using>` items, including `Remove` - a project
  that removes an implicit using no longer binds calls through it. `<Using>` items apply in
  MSBuild's order (nearest `Directory.Build.props`, the project, nearest
  `Directory.Build.targets`), `Include`/`Remove` accept `;`-separated lists, and the
  `global::` prefix in a generated `GlobalUsings.g.cs` is normalized away, so a built and an
  unbuilt copy of one project no longer count as disagreeing.
- A target whose own reference pack is not installed binds against the nearest installed major
  (above before below) for both the base framework and its shared frameworks, named in a
  diagnostic. It used to fall through to the newest shared runtime for every framework but the
  base.

## Assembly inspection load sharing (issue #76)

No output change. The methods command loads the inspected files of each directory through
one shared collectible load context instead of one per assembly, cutting redundant
dependency loads (on Windows every in-memory load pays an AMSI scan, which dominated the
phase on large build-output folders). Loading stays by value with `FileShare.ReadWrite |
FileShare.Delete`, so inspected files stay deletable and replaceable during and after the
scan. The methods JSON for assembly inputs is byte-identical to the per-assembly contexts -
verified field-by-field against a copy of the old loop on missing-dependency fixtures and
byte-for-byte against the per-assembly build (659b86d) on the full OrchardCore web-app output
(1.4 GB of JSON) and on Dosai's own Release output, on macOS and Windows.

## Large-tree determinism and framework phase (issue #65)

- A metadata reference whose assembly name the tree also builds from source - a framework
  pack copy (dotnet/runtime builds `Microsoft.Extensions.*` that the ASP.NET Core pack ships),
  the tree's own `bin/` output (OrchardCore's `src` holds 3,829 of them), or a NuGet cache
  copy - is no longer added to the source compilation, and `Diagnostics` reports how many were
  left out. The duplicate types made some calls ambiguous, and Roslyn resolved those by
  evaluation timing: `MethodCalls`, the call graph and reachability could differ between runs
  and between worker counts. Those calls now always bind to the source (`Assembly` is the
  source compilation, `IsInternal` true). Trees without such duplicates are byte-identical to
  before apart from that diagnostic.
- No other output change. The framework phase renders tree texts in parallel and gates
  providers with one vectorized keyword search per list (10.6 s -> 6.8 s on dotnet/runtime's
  `src`).

## Flows confined to dependency code (issue #78, additive)

In a built source tree the data-flow IL pass reads every assembly under `bin/`, the packages
included, so flows that pass through package code stay in the graph. A flow whose every node
lies in a dependency assembly is the package's own behaviour rather than an application
finding, and is now marked and ranked as such. No slice is dropped.

- An assembly is the application's when the tree builds it from source, or when the nearest
  `*.deps.json` at or above it (within the scan root) lists it as a `project` library. Every
  other assembly in that build output is a dependency: packages, runtime packs,
  `<Reference>` copies, and tools a package drops in a subdirectory. Without a `*.deps.json`
  (.NET Framework output, loose copies) an assembly is a dependency only when the tree's
  restore metadata names a package that ships it, by whole name. A scan of a single assembly
  file treats that file as the application.
- `DataFlowNode.Properties["scope"]` is `dependency` on IL nodes from a dependency assembly.
- `DataFlowSlice.Scope` is `dependency` when every node of the slice has that property, and
  absent otherwise. Such a slice keeps its path, categories and confidence; its `Severity` is
  capped at `low` and its `Summary` ends with "the flow stays inside dependency code".
- `WeaknessCandidate.Scope` copies the slice's, with a confidence reason naming the cap.
- `DataFlowStatistics.DependencySliceCount` counts those slices (included in `SliceCount`);
  the text tree and the Markdown report show it when it is non-zero, and the report lists
  application weaknesses before dependency ones.
- `PackageReachability` from `dataflows`: a package whose every node, edge and slice lies in
  dependency code is `Low` confidence with the reason "All evidence lies inside dependency
  code". It used to be `High` from the package's own IL alone.
- `DangerousApiReachability`: a sink inside dependency IL is `Low` confidence with the
  evidence line "Sink lies inside dependency code".
- `agent-context` leaves dependency-scoped weaknesses and slices out of `HighRiskWeaknesses`
  and `HighRiskSlices`.
- `diff` keys slices by category pair, and a key now carries the highest severity among its
  slices, so a dependency slice capped at low cannot mask an application slice of the same
  shape in `RiskDelta`.
- Crypto: `Statistics.CryptoDependencyDataFlowSliceCount` (and the CycloneDX metadata property
  `dosai:crypto:dependencyDataFlowSliceCount` when non-zero) counts the crypto data-flow slices
  confined to dependency code.

## IL interpreter stack model (issue #78, fix)

A generic `stelem <T>` and `calli` were modelled as popping nothing, so the abstract stack
grew on every pass round a loop, every pass looked like a new state, and those methods ran
into the state budget with truncated results (87 summary and 36 interpreter budget hits on the issue's MailKit tree, with
stacks of up to 4,990 entries). The summary interpreter also models array stores now - a value
stored into an array taints every copy of the array reference - so `return new[] { arg }`
summarizes as returning `arg` by design rather than through the leaked stack entries, and
`void` methods no longer get a spurious return summary. On the issue's tree every slice of the
earlier output is still produced and one more is found inside MailKit's NTLM code;
`MethodSummaries` gains 122 entries, refines 17 and drops 5 bogus ones. eShopOnWeb's slices
are unchanged.

## Call-site paths from assembly IL (issue #79, fix)

A call site found in assembly IL names its source file through the assembly's portable PDB, and
the PDB records the path the compiler saw. `MethodCalls[].Path` carried that path as it was,
while the call graph edge beside it and the source analysis row for the same call carried it
relative to `--path`, so a tree holding a build of its own project listed each call twice, once
under the build machine's absolute path. Both now carry the same path:

- A file under the scan root is relative to it, as source rows are (`Program.cs`, `out/App.dll`
  for a call no sequence point covers).
- A file of an assembly the tree builds from source that lies elsewhere - a deterministic CI
  build's `/_/src/App/Program.cs`, a build on another machine (`D:\a\repo\src\App\Program.cs` on
  Linux too) or in another copy of the tree - is placed by the longest tail of its path that
  names a file under the root. Edges used to drop such paths.
- Anything else, such as a package's own sources, has no place in the tree: `Path` is omitted on
  `MethodCalls` as it already was on edges, and `FileName` still names the file.
- `FileName` of a document recorded in the other file system's form is the file name, not the
  whole path.

`dataflows` follows the same rule for IL nodes and edges. Their `Path` falls back to the file
name as edges already did; nodes used to climb out of the root (`../../../_/Program.cs`).
Consumers that read `MethodCalls[].Path` should fall back to `FileName` when it is absent.

## Package copies of framework assemblies in `bin/` (issue #81, fix)

A package that ships a newer copy of a shared-framework assembly
(`Microsoft.Extensions.Logging.Abstractions` 9.0.10 in a net8.0 web app) is copied to `bin/`
beside the reference pack that already has one. Every source compilation (methods, dataflows,
crypto) referenced both, and calls into the assembly did not bind (`SourceUnresolved`, with the
"Semantic binding failed" diagnostic).

- A compilation keeps one reference per assembly simple name: the highest assembly version, which
  is what the SDK compiles the project against. Equal versions keep the framework copy, then build
  output, then restore output; two build-output copies keep the first in path order.
- Such calls now bind (`SourceRoslynDirect`) to the version the build uses and carry that
  package's purl (`pkg:nuget/Microsoft.Extensions.Logging.Abstractions@9.0.10` in the example).
- `Diagnostics` names framework references a newer copy replaced ("framework reference(s) were
  replaced by a higher-version copy ...") and older build-output copies that were left out. Two
  build-output files of one name and assembly version with other content are two assemblies, not
  copies of one: the first in path order is still kept, and a line names both files.
- One reference per name holds for the whole tree, so a project that restores an older version of
  a package than another project's output holds binds against the newer API surface while its
  calls keep its own version's purl. `methods` and `dataflows` name each such assembly, the copy
  bound and the projects whose own version differs ("The source compilation references one copy
  of each assembly for the whole tree ..."). Per-project reference sets would remove the mismatch.

## Purls of framework calls in multi-project trees (issue #82, fix)

A record in a project with its own restore output used to fall back to the whole tree's package
tables when its project had no match, and took another project's package of a framework
assembly's name: a framework call in a web app carried
`pkg:nuget/Microsoft.AspNetCore.Http.Abstractions@2.1.1` (or `pkg:nuget/System.Runtime@4.3.1`) restored
by a sibling library, and `PackageReachability` listed that package.

- A project whose package closure is known - `project.assets.json`, `*.deps.json`,
  `packages.lock.json` or `packages.config` - resolves in its own packages only, then takes the
  versionless `System.*` fallback: the answer the project gets when scanned on its own. A project
  with only `<PackageReference>` items, and records outside every project, keep the tree-wide
  fallback.
- An assembly such a project references by file (a `<Reference>` with a `<HintPath>`, or a path
  as the item: a checked-in or vendored DLL) is outside every closure, so its name keeps the
  tree-wide fallback in that project, and a `Diagnostics` line names the reference and the purl it
  took from another project. A hint path into a `packages.config` repository folder
  (`packages/<id>.<version>/lib/...`) names its package and version exactly and resolves to that
  purl. A `<Reference>` with no file is the framework's and keeps the closure rule.
- A call-graph node whose every call site lies in such projects, and whose sites agree, carries
  their answer instead of the tree-wide one; other nodes are unchanged. The cross-project version
  line says so ("... and so does a call-graph node shared by them, unless every call site of the
  node sits in a project with a known package closure and those sites agree").

## Assembly copies in built trees (issue #83, fix)

The IL passes analyzed every copy of an assembly that a build leaves in the output of each
referencing project: `dataflows` (and `crypto`'s data flows) reported every flow through it once
per copy, with nodes that differed only in their id, and `methods` repeated every IL call record
of a binaries-only scan once per copy.

- Each distinct file is analyzed once, in `dataflows`, `crypto` and the `methods` IL call graph.
  Byte-identical copies (same length, module version id and SHA-256) are one assembly, and so is
  a ReadyToRun image of a build (`PublishReadyToRun`, the default of a self-contained publish),
  which carries the build's metadata and IL in a file of other bytes: files sharing a module
  version id are compared by metadata, method bodies, static data and resources. Distinct builds
  of one project (Debug and Release, two target frameworks) are still each analyzed.
- `Slices`, `Nodes`, `Edges`, `MethodCalls` and their counts drop to what a tree holding one copy
  produces, and `Statistics.FilesAnalyzed` counts the files analyzed, copies excluded.
- The analyzed copy is the one with a PDB beside it, then the one in its own project's output, then
  an IL-only file over a ReadyToRun image, then the first in path order. A `Diagnostics` line
  lists, per assembly, the copy analyzed, the byte-identical copies and the same-IL copies left
  out. A methods inventory entry read from another copy keeps its path; its call records belong
  to the analyzed copy.
- Copies are classified together for `Scope`: the application's when any copy is, else a
  dependency when any copy's build output or the restore metadata names it one. A loose copy
  that nothing names, beside a `<Reference>` copy in a build output, is now a dependency, as the
  build output says.
- The `dataflows` IL pass no longer depends on the order it reads assemblies and methods in. A
  second copy used to act as an accidental second pass that saw what the first had recorded; with
  copies collapsed, those flows come from the pass itself. Every assembly's method summaries are
  built before any body is analyzed, callees' assemblies first, so a call into an assembly read
  later uses its summary (more `MethodSummaries`, and interprocedural slices into other
  assemblies). A method that read a field before the method storing taint into it was analyzed is
  analyzed again (at most three rounds), so a field written after its reader in metadata order
  carries the taint (new slices, also in trees without copies).
- Stored field taints are kept per declaring assembly: a field symbol alone named the same
  compiler-generated field (`<>c.<>9__0_0`) in every assembly, and a taint stored in one package's
  field reached readers in unrelated packages. Slices that crossed packages only through such a
  field are gone.

## Source locations of async and iterator methods in IL (issue #84, fix)

An async or iterator method compiles to a stub with no sequence points of its own. Records of the
stub fell back to the assembly file at line 1: the parameter sources of such methods in
`dataflows`, and the call-graph node of the method in `methods`.

- They now carry the source location of the state machine's first sequence point, from the PDB:
  the method's opening brace in a Debug build, its first statement in Release. Records of methods
  without a PDB are unchanged.
- This needs the kickoff record the C# and VB compilers write (`StateMachineMethod`). F# writes
  none, but its `task { }` and `seq { }` methods keep a sequence point of their own; a parameter
  source on an F# closure's constructor (`lines@15..ctor`) still falls back to the assembly file.
- Only a portable PDB beside the assembly is read. An embedded PDB (`DebugType` `embedded`) is not
  read and leaves every record of the assembly at the assembly file, and a Windows PDB
  (`DebugType` `full` or `pdbonly` on .NET Framework) gives a "Could not read portable PDB"
  diagnostic, as before.

## Assembly scoping by build metadata, and `--dependency-flows` (issue #107, fix and additive option)

`methods` and `dataflows` now tell an application's assemblies from its packages the same way.
`methods` used to look for a `*.deps.json` only in the scanned directory and, in a source tree
that has none there, fell back to a name-prefix heuristic, so a package such as NodaTime counted
as application code until someone copied a `*.deps.json` into the root.

- An assembly is classified by the nearest `*.deps.json` at or above it (within the scan root),
  else by the restore metadata, and an assembly built from source is always the application's.
  The name heuristic remains only for an assembly nothing names; when it decides, `Diagnostics`
  says how many assemblies it decided. A copied root `*.deps.json` no longer changes the output.
- `methods` (the inventory and the IL call graph) leaves dependency assemblies out, as it did
  when a root `*.deps.json` existed. Trees that were scanned without one report far fewer methods
  from `bin/`, and no package under `bin/` appears as application code.
- `dataflows` keeps analyzing dependency assemblies (issue #78) whether or not a root
  `*.deps.json` exists, where a root one used to drop them and the application slices that end
  in package sinks with them. Its output for a tree with a root `*.deps.json` now equals the
  output without one.
- New option `--dependency-flows all|reachable` on `dataflows`, `crypto` and `agent-context`
  (environment variable `DOSAI_DEPENDENCY_FLOWS`). `reachable` interprets a dependency method
  only when application code reaches it: a call, `newobj` or `ldftn` reaches every definition of
  the member it names (generic arguments and arity removed, so a call to `M<int>` reaches `M<T>`),
  a member reaches its type's static constructor, and a field read reaches every method that
  stores the field. Overrides are not followed, because the interpreter takes a call's summary
  from the member the call names. The walk's member and field keys carry the declaring type's full
  nesting chain (issue #128), so a nested type of one assembly - a compiler-generated `<>c` or
  a user-written `Cache` - never joins another assembly's, and a key that cannot be qualified
  falls back to a legacy key unique over the whole set. `callvirt` and `ldvirtftn` reach the
  implementations held by types reached code instantiates (issue #120): instantiation evidence
  is `newobj`, `box`, `ldtoken`, `constrained.`, `initobj`, the generic arguments of method
  instantiations and the generic arguments and signature types of called members, with a
  generic base type or interface decoded through its type specification; types are keyed with
  their arity, so `Box` and `Box<T>` are two types. Calls to interface members (static abstract
  ones too), MethodImpl rows and explicit overrides in derived interfaces are followed. Evidence is counted in reached bodies only, with no class-hierarchy fallback, fired against a
  memoized inheritance table built from every analyzed assembly and matching explicit
  interface implementations by their dotted metadata name. The flows through the package code
  a run can execute are kept while flows that only analyzing every package body finds are
  left out: on the Serilog fixture of issue #120 the dead formatters stay out
  (`MessageTemplateTextFormatter`, `JsonFormatter`, `LogEvent.Copy`) while the console sink's
  `OutputTemplateRenderer` and `ExceptionTokenRenderer` bodies come back with
  `Serilog.Sinks.Console`'s package reachability, and the interpreter still takes a call's
  summary from the member the call names, so a flow needing value propagation through an
  interface call's return can differ from `all`. A diagnostic counts the method bodies left
  out; on that MailKit app `reachable` took `dataflows` from 70 s and 127 MB to 3.5 s and
  0.3 MB.
- **Default by input.** Without the option or the variable, a built source tree uses `all`, as
  before, and an assembly-only input (a publish directory, a container file system, a `bin/`
  folder scanned on its own) uses `reachable`. Such an input used to be scoped to the project
  libraries of its root `*.deps.json`, so `dataflows` reported no flow into a package at all; it
  now reports the application's flows into and through its packages, at a cost of seconds rather
  than the minute `all` takes on the same folder (0.5 s before, 3.5 s now, 68 s with `all`).
  `crypto` and `agent-context` follow the same default. Pass `--dependency-flows all` to analyze
  every package method of an assembly-only input.

## Methods read a library's types from a copy that loads (issue #111, fix)

The methods inventory read an assembly's types from the first copy of it that it met. A class
library's own `bin/` lacks the packages the application's output carries, so a type that needs a
package (a class implementing NodaTime's `IClock`) could not load from there, and the complete
copy in the application's `bin/` was skipped. Which copy came first followed directory names:
renaming `src/API` to `src/ZAPI` on modular-monolith-with-ddd dropped 4,011 application methods.

- A copy that does not load completely no longer ends the search. The other files of the same
  assembly identity are tried in `AssemblyCopies` order (byte-identical copies, ranked by a PDB
  beside them, a project's own output, IL-only over ReadyToRun, then tree order), and the first
  one in that order that loads completely supplies the types. When none does, the copy that reads
  the most members is used, the earlier in that order on a tie. Only copies whose directory holds
  a reference the first load could not find are read again, so a reference no directory holds
  (a shared framework missing on the machine) costs no extra reads.
  The records then carry the path of the copy they were read from, and a `Diagnostics` line
  names the copy that was set aside. The partial-load warning is printed only for the copy used.
- The load context of a directory also probes the scanned directory itself (the directory of a
  scanned file), where it used to probe the parent of the scan path. For `--path .` or a bare
  relative name that parent is empty, which meant the current directory: the types that loaded
  depended on where the process was started. A scan of a subdirectory (`--path app/plugins`) no
  longer resolves references from its parent directory either; scan the parent to include them.

## Each file compiles with its own project's global usings (issue #110, fix)

The whole tree compiled with one synthetic global-usings tree holding every project's implicit
usings, so one project's usings applied to the others: the Web SDK's
`Microsoft.Extensions.Logging` made `ILogger` ambiguous (CS0104) in a class library that logs
through Serilog, and its calls stayed `SourceUnresolved`.

- When every project resolves to the same set of usings (or there is one project) nothing
  changes and the output is byte-identical.
- When they differ, the usings every project shares stay global, each file gets the rest of its
  own project's set as file-local `using` directives, and a file outside every project gets the
  union of the sets. A classic project (implicit usings off)
  beside an implicit-usings project now compiles with no implicit usings, as it does on its own,
  where it used to receive the other project's. Calls that bound only through another project's
  usings no longer bind; calls that were lost to an ambiguity now do (`MethodCalls`, call graph
  edges, data-flow nodes and crypto evidence).
- The directives go right after the file's last `using` or `extern alias`, else at the start of a
  blank or `//` comment line before its first attribute or member, so no code token moves. Only a
  file with no using whose code starts on its first line (a top-level `Program.cs` from the
  templates) gets them in front of that code, and the columns of that one line move by the
  inserted text. Lines never move. `Dependencies` lists only the directives the file declares.
- Only implicit and `<Using>` items are scoped per project. A hand-written `global using` in one
  project's source still applies to every file of the tree, as it did before.
- The `Diagnostics` line for disagreeing projects now says that each file uses its own project's
  usings; it used to say that the compilation carried the union.

## `crypto` reuses `methods` and `dataflows` reports (issue #106, additive)

`crypto` rebuilt the methods slice and walked the data flows a second time with the crypto pack on
trees that `methods` and `dataflows` had just analysed (cdxgen's research profile runs all three).

- New `crypto` options `--methods-report <file>` and `--dataflows-report <file>`. A report is
  used only when it parses, has a schema version of the same major, was written by this exact
  build (`Metadata.AnalyzerBuild`, the informational version with its commit), was written for
  the same scan root (`Metadata.InputFullPath`), and is complete for the use (`Methods`,
  `CallGraph`, `EntryPoints` and `Reachability` present for a methods report; `crypto` among
  `Patterns.PatternPacks`, patterns that record their pack, and no custom sanitizer or
  passthrough for a data-flow report). Otherwise `Diagnostics` says why and crypto analyses the
  tree itself. Reports written before this release carry neither field and are always refused.
  Without the options nothing changes.
- Additive metadata fields in every report: `AnalyzerBuild` (the informational version, such as
  `5.0.0+abc1234`; `AnalyzerVersion` stays the assembly version) and `InputFullPath`
  (`InputPath` resolved to a full path when the report was written).
- Each report line added to `Diagnostics` starts `The methods slice was taken from the report`,
  `The crypto data flows were taken from the data-flow report`, or contains `was not reused`.
- Additive fields in the data-flow report: `Slices[].Packs` (the pattern packs the slice needs,
  sorted: the packs of the patterns its nodes matched, leaving out every node a base pattern also
  matched; absent when the base patterns alone produce it) and `Patterns.Sources`,
  `Sinks`, `Passthroughs` and `Sanitizers` entries carry `Pack` (the pack name, `custom` for a
  `--patterns` file, absent for the base set). `Patterns.PatternPacks`, already part of the
  report, is what a consumer checks for `crypto`. The default `dataflows` run already includes the
  crypto pack, so its output changes only by these fields.
- With a methods report the crypto output is byte-identical to a run without one apart from the
  per-run timestamp and the reuse line. With a data-flow report the embedded `CryptoDataFlows` is
  a view of the report: the slices every matched node of which a base or crypto pattern matched,
  the nodes those slices use, the nodes a base or crypto pattern matched, what flows forward from
  a source a crypto-only walk seeds, and the edges between them. It carries the report's ids, so
  the dataFlowSliceIds on crypto evidence name the slices of the report, and leaves the derived
  lists (weaknesses, package and dangerous-API reachability, exploit chains, attack surface)
  empty. It is not byte-identical to a crypto-only walk: a sanitizer of another pack can stop a
  flow that walk keeps.

## Calls in `.razor` and `.cshtml` files (issue #98, additive)

`methods` on a project directory now lists the calls made in `.razor` components, Razor Pages
and MVC views. They were missing: the source analysis reads `.cs` files only, the build writes
the compiled component nowhere but into an assembly, and the call graph leaves a source tree's
`bin/` out so that every `.cs` call is not listed a second time from IL.

The call graph now also reads the tree's own builds under `bin/` whose PDB names a `.razor` or
`.cshtml` file that the tree holds, and keeps from them only the call sites placed in such files.
The change is additive: `MethodCalls` and `CallGraph.Edges` gain rows with `EvidenceKind`
`AssemblyIlDirect` (`AssemblyIlGeneratedState` in an async view, `AssemblyIlDelegateTarget` for
a handler bound by `@onclick`), `Path` relative to the scan root
(`Components/Pages/Counter.razor`), `FileName` the template's name, and the generated member
(`BuildRenderTree`, `ExecuteAsync`, the `@code` method) as the caller; a call into a `.cs` member
names that member's source node, and the call graph gains the nodes the rows name. No schema
field changes. A tree without a built Razor project, or with none of its Razor builds under
`bin/`, gives the same report as before (the `Dosai` tree is byte-identical apart from the
timestamp and the build id).

Things to know when you read the new rows:

- The tree must be built. A template the tree no longer holds (a stale build) or one outside the
  scanned directory adds nothing, and `Diagnostics` counts each, along with templates changed
  after their build.
- Lines come from the Razor compiler's PDB mapping, which differs between SDKs. Code the compiler
  leaves unmapped (an `@onclick` handler, a plain HTML attribute value, a component parameter;
  dotnet/razor#11432, #13056) is listed at the line of the mapped code before it when it calls the
  application or a package, and is left out when it calls the framework or ASP.NET Core, since the
  compiler's own render-tree and tag-helper plumbing is unmapped in the same way.
- Debug and Release builds of one template list each call once.
- A `.razor.cs` code-behind call is still one source row; its IL copy is not added.
- A call from a `.cs` file into a member declared in a template stays `SourceUnresolved`.
- Rows for mapped expressions include the builder call that writes them (`AddContent`,
  `RazorPageBase.Write`) beside the application's own call.

In template builds, an IL id names a nested type through its declaring chain
(`App.Components.Counter.<>c.<BuildRenderTree>b__0_0()`, with `Namespace` the outer type's):
every component's `<>c` and `<>c__DisplayClass0_0` used to share one id, so the lambdas of
unrelated components shared a node. Other assemblies read from IL keep the unqualified name.

One fix changes reports for every assembly read from IL, including assembly-only scans of a
`bin/` or publish directory. A state machine maps to its method by the type's declaring chain:
two classes' nested `<Run>d__0` were one name, and the second class's async calls took a caller
named after the nested type alone (visible in any assembly holding two async methods of the same
name, and in every Razor Pages view, each of which has an `ExecuteAsync`). On the API output of
modular-monolith-with-ddd that moves the caller of 3,693 of the 14,114 call records and adds
1,297 edges and 49 nodes, with no edge left without its endpoints.

## Forwarded-header tracking: `proxy-derived` sources and `ForwardedHeadersEnabled` (additive)

Request values the ASP.NET Core `ForwardedHeaders` middleware rewrites, and direct reads of the
forwarded headers by literal name, are tracked as data-flow sources of a new category
`proxy-derived` (the same vocabulary as chen and the cdxgen plugins):

- `ConnectionInfo.RemoteIpAddress`/`RemotePort` and `IHttpConnectionFeature.RemoteIpAddress`
  carry taint kinds `client-ip`, `http`;
- `HttpRequest.Host`, `UriHelper.GetDisplayUrl()`/`GetEncodedUrl()` and the legacy
  `System.Web.HttpRequest.Url` carry `host`, `http`;
- `HttpRequest.Scheme` and `HttpRequest.IsHttps` carry `scheme`, `http`;
- `Request.Headers["X-Forwarded-For"]`, `Request.Headers.TryGetValue("X-Forwarded-For", ...)`,
  `Request.ServerVariables["HTTP_X_FORWARDED_FOR"]`, legacy `Request.Headers.Get(...)` and
  `[FromHeader(Name = "X-Forwarded-For")]` carry `forwarded-header`, `http`, and record the
  lower-cased header name in the source node's `Properties.header`.

A flow that used to start at one of these members reported source category `http` (the whole
`HttpContext`/`HttpRequest` pattern); it now reports `proxy-derived` with the specific taint
kinds, once, not twice. Every other source, sink and graph byte is unchanged, and the same
sources match from assembly-only input. A `proxy-derived` value is spoofable only behind a
proxy that passes the headers through unchanged; the analysis cannot see the proxy.

A new informational finding records that the middleware is on: `ForwardedHeadersEnabled`
(info, CWE-348) at `app.UseForwardedHeaders(...)`, at a
`services.Configure<ForwardedHeadersOptions>(...)` that names flags, and in configuration
(`ForwardedHeaders_Enabled` in an appsettings file, `ASPNETCORE_FORWARDEDHEADERS_ENABLED` in a
launchSettings.json profile; launchSettings.json is now collected as a configuration file).
`Properties.framework` is `aspnet`; when a literal or flags expression names the headers,
`Properties.headers` is the family (`x-forwarded`) and `Properties.forwardedHeaders` lists the
flags; and an unbounded `ForwardLimit = null` in the same configuration
is `Properties.forwardLimit` = `unbounded`. `ForwardedHeaders.None` and a `false` setting give
no finding, and the existing `ForwardedHeadersTrustAll` finding is unchanged.

## Union switch findings and hand-written union cases (additive)

Two new weakness candidate kinds report switches over C# 15 unions that compile cleanly but can
misbehave at run time, both in category `union-switch` with severity `low`:

- `UnionSwitchWithoutNullArm` (CWE-248): a switch expression with a union position, the switched
  value itself or a union inside a tuple element or property, where no arm matches an empty
  union. `default`, an uninitialized field, or a deserialized empty value has a null `Value`,
  matches none of the case arms, and throws `SwitchExpressionException`. `Evidence` names the
  positions (`value`, `#0`, `Owner.Pet`).
- `UnionSwitchMissingCase` (CWE-478): a switch statement over a union that leaves a case type
  not fully handled and has no `default`. The compiler does not check switch statements, so
  those values are skipped silently. `Evidence` names the unhandled case types.

Confidence is `Medium`, with the source category in `SourceCategory`, when the switched value
carries data from a source, and `Low` otherwise. `SourceLocation` and `SinkLocation` carry the
scan-relative path with forward slashes (`src/Program.cs:12:9`; the file name when the scan root
is the file), and ids are content-derived (`union-switch-<kind>-<path>-<line>`). A suppression
`file` now also matches a location by its bare file name after the last `/`, so existing
file-name suppressions keep working for locations that carry a directory. The `dataflows` text
report lists weakness candidates that belong to no slice (these findings and ReDoS candidates)
under "Other weakness candidates"; before, they were only counted in the summary line. Only
source is checked.

The data classifier now reads the case types of a hand-written `[Union]` type as the compiler
does: public single-parameter constructors and the static `Create` methods of an implemented
`IUnionMembers` interface. A union whose cases are named only by that interface used to
classify as if it had no cases, and a private single-parameter constructor used to count as a
case; both now follow the compiler. Union declarations classify as before.

## Framework-reference diagnostics and target-following binding (issue #127, behavioral)

Every command's `Diagnostics` gain one base-naming line naming where the base framework
references came from, in five shapes: an exact-major pack ("Base framework references for target
'net10.0' come from the Microsoft.NETCore.App 10.0.15 reference pack (exact major)"), Dosai's own
runtime on a same-major target, the .NET Framework reference assemblies of a net4x tree, a
net4x tree whose reference-assemblies package the NuGet cache lacks (the one framework
diagnostic whose fix is a restore, because restore auto-fetches the package), and the
netstandard/netcoreapp/undetectable shapes that keep the process-wide set. A tree holding a
net4x project beside a root-wide modern target gets one extra line naming those projects and
pointing at `Metadata.ProjectGuardTargetFrameworks`.

The binding itself changes where it was silently wrong: a tree whose target is a modern .NET
major below Dosai's own runtime now binds through the matching reference pack (or the nearest
major, with a note) whether or not it declares a second shared framework, and a net4x tree binds
the .NET Framework reference assemblies from the NuGet cache when restore fetched them. Assembly
strings a consumer may have pinned change accordingly: `System.Private.CoreLib, Version=11.0.0.0`
for a net10.0 tree becomes `System.Runtime, Version=10.0.0.0`, and a net48 tree binds
`mscorlib, Version=4.0.0.0` (the pack's facades forward there and Roslyn reports the defining
assembly). The unresolved-call diagnostic selects a restore-advice branch for the missing net4x
package; every other branch keeps its wording.

## The weak-hash rules read the algorithm argument of the one-shot hash APIs (issue #134, behavioral)

`CryptographicOperations.HashData`/`HashDataAsync`/`TryHashData` (and their `Hmac*` twins) now
have their `HashAlgorithmName` argument read by the semantic walker, so an MD5 or SHA-1 choice
reports in the body shapes the line pass skips: expression bodies, field-initializer lambdas
and VB `Dim` statements. Both constant forms decode, the static property (also through
`using static`) and `new HashAlgorithmName("MD5")`. The evidence contract moves on lines that
already reported: a block-body MD5 asset and finding anchor at the argument instead of the
token (column 67 becomes 49 on the fixture's line), and the operation names the called API with
`source: roslyn`. On the MAC half, a decoded argument names the MAC (`HmacData` with MD5 becomes
a weak HMAC-MD5 asset) and replaces the generic strong `HMAC` asset the method name used to
give. The line pass skips the algorithm tokens the walker classified from an argument, so a
block-body and an expression-body `HmacData(HashAlgorithmName.MD5, ...)` both give one HMAC-MD5
asset and no plain-MD5 hashing finding. A runtime-chosen MAC algorithm is recorded as an `HMAC`
asset of `unknown` strength rather than the generic strong one; a `static readonly
HashAlgorithmName` field is resolved through its initializer. `IncrementalHash.CreateHash` and
`CreateHMAC` and the `SignData`, `VerifyData` and `SignHash` families of `RSA`, `ECDsa` and
`DSA` are decoded the same way (a signature call keeps its RSA or ECDsa asset and adds the
digest it signs with), and hyphenated constant spellings (`"SHA-256"`) record nothing.

## Initializer calls attribute to the constructors that run them (issue #130, behavioral)

Calls made directly in field, auto-property and event initializers appear in `MethodCalls` and
the call graph, attributed to the constructor the compiler runs the initializer in: `Ns.T..cctor()`
for static members, `Ns.T..ctor()` for instance members, one row per declared constructor (each
row keeping the initializer's own line and column, with `EvidenceKind` `SourceRoslynDirect`, or
`SourceUnresolved` on unrestored trees). On a class with several constructors the rows multiply
exactly as the compiler's IL does, which promotes packages used only from initializers from
`Dependency` to `ExternalCallGraphNode`. The static-constructor id loses its `:void` suffix
(`Repro.Settings..cctor():void` becomes `Repro.Settings..cctor()`) and the phantom
`Ns.T..ctor()` node that the inventory minted beside a declared static constructor is gone.
A constructor that chains with `: this(...)` is not an owner (the constructor it chains to runs
the initializer; every other constructor of a primary-constructor type chains), except that a
struct constructor chaining with `: this()` keeps its rows only while the struct declares no
parameterless constructor of its own (the implicit one runs the initializers); with a declared
`S()`, that constructor owns them. Attribute
arguments and Visual Basic initializer calls stay unrecorded; the diagnostic counts each dropped
site once, `As New` clauses and property initializers included.

## Source-pass flows from initializers and expression bodies (issue #131, behavioral)

The `dataflows` source pass analyzes field and property initializers, expression-bodied
properties and indexers, and a primary constructor's base arguments on unbuilt trees, where
before only flows inside method bodies (and lambdas of field initializers) were found. A
static field initializer's taint reaches the methods that read the field, and the source node
of such a slice sits at the initializer, under the synthesized constructor's method id
(`Ns.T..cctor()`), matching the IL pass's placement. On a built tree each flow is reported
once: the source pass claims its flows (the key holds the tree-relative paths, lines, sink name,
source and sink category and argument index) and the assembly pass drops the ones the source
pass already holds, never merging two assembly flows with each other, so the
`EvidenceKind` mix changes on built trees (flows previously reported as `assembly-il` are
reported as `source`). Node ids (`dfn{...}`) shift because the source pass now walks more
roots before the IL pass numbers its nodes; ids are order-dependent and deterministic, but a
consumer pinning raw node ids sees churn.

## Relative paths use forward slashes on every OS (fix)

Every record's tree-relative path (`MethodCalls[].Path`, the call-graph edges' paths,
data-flow nodes' `Path`, crypto locations, `ApiEndpoints[].FilePath`, and the IL pass's
records) uses forward slashes on every OS. On Windows these fields carried backslashes,
so the same scan produced `Views/Home/Privacy.cshtml` on Linux and
`Views\Home\Privacy.cshtml` on Windows, and consumers matching records against source
paths saw different values per host. Diagnostics prose and `FileName` fields are
unchanged; on Linux and macOS no output changes at all, and a Unix file name that holds a
literal backslash keeps it (only Windows rewrites the separator).

## Rows read from an assembly carry root-relative paths (issue #155, behavioral)

`Methods[].Path` for a row the assembly inventory read from a dll, and the
`EntryPoints[].Path` copied from it, is now relative to the scan root with forward slashes,
the same form every call record and source row gives: `bin/Debug/net11.0/App.dll` for a
directory scan, `App.dll` for a single-file scan. These fields held the absolute path the
walk found the file under, or, for a single-dll scan, the `--path` string exactly as typed,
so the same tree gave different output from different working directories. `Metadata.InputPath`
and `Metadata.InputFullPath` still repeat the input by design. A consumer that resolved a row's
`Path` against its own working directory must resolve it against `Metadata.InputPath`'s
directory instead.

The equal-version tie diagnostic of the source compilation names its two files the same way
(`kept pkgs/p1/bin/Foo.dll, left out pkgs/p2/bin/Foo.dll`), where it named absolute paths.

`agent-context`'s `SuggestedNextCommands` name the tool as `dosai` and the scanned tree by its
own name (`dosai dataflows --path App ...`), where they repeated the typed `--path` and pointed
at `dotnet run --project ./Dosai`.

Two id changes follow from the same report:

- The call-graph node of a state machine's `MoveNext` is its owner method's inventory id. An
  assembly-only input used to give each async or iterator method two nodes, the inventory's
  (`Demo.Worker.RunAsync(System.String):System.Threading.Tasks.Task`, reachable) and the IL
  symbol's (`Demo.Worker.RunAsync(string):System.Threading.Tasks.Task`, which held the body's
  calls and was unreachable). One node remains, the inventory's, so calls inside async and
  iterator bodies are reachable from the entry points.
- An assembly whose file name differs from its assembly name, through a rename or a case
  difference, now gives its members; it gave none. A loaded assembly that still yields no
  members adds a `Diagnostics` line naming the file.
- The IL call graph matches inventory rows to their assembly by the file's full path, so an
  assembly whose rows it used to miss now gets the `AssemblyIlVirtualCandidate` rows its
  instantiated types give, like every other analyzed assembly. On the Hangfire tree,
  `.nuget/NuGet.exe` gains 49,453 such rows, and its direct calls are unchanged.

## Dependency flows run through the bodies a stub hides (issue #158, behavioral)

With `--dependency-flows reachable`, a package's async or iterator method reached the flow
only up to its stub: the compiler puts the body into the state machine the stub's attribute
names, and nothing in the assembly names `MoveNext`. The reach walk now follows the stub's
`AsyncStateMachineAttribute`, `IteratorStateMachineAttribute` or
`AsyncIteratorStateMachineAttribute` to the machine's members (`MoveNext` for async;
`GetEnumerator`, `MoveNext`, `get_Current`, `Dispose` for an iterator; `GetAsyncEnumerator`,
`MoveNextAsync`, `MoveNext`, `DisposeAsync` for an async iterator), so the slices these forms
lost are reported under `reachable` too. `crypto` and `agent-context` agree with `dataflows`,
because they read the same pass. A publish directory, where `reachable` is the default, keeps
the same flows. A generic async method in a generic class keeps its flow in both modes, and a
package method that builds a `Func<...>` and invokes it with its argument carries the argument
into the delegate's target: the summary links `Invoke` to the target the method's own `ldftn`
stored. Two limitations stay: a callback registered with the runtime (`QueueUserWorkItem`) and
a call through an interface into package code give no slice, as before.

Stored field taints are keyed by the field's full declaring chain, open over a generic
instance's arguments (`Ns.C.<RunAsync>d__0.payload`), where they were keyed by the nested
type's own name alone. Two nested types of one assembly that share a field name no longer
exchange taints, and a reference through a closed generic instance meets its definition, so a
flow through a generic state machine is found. Summary `Fields` entries and the field keys of
dependency summaries name nested and generic types by that chain; fields of top-level types
render as before.

Method summaries join the same rule: a summary is kept under its declaring assembly and its
symbol, and a call reads the assembly its parent type names, then the open form within it.
Every assembly declares compiler-generated shapes (`<>f__AnonymousType0`2.get_X`,
`<>c.<M>b__0_0`) whose symbols collide across assemblies, and once dependency state machines
are analyzed, one package's summary could answer another assembly's same-shaped call, which
joined flows between unrelated packages and raised a package's reachability without a call
from the application. A parent that resolves to no assembly keeps the whole-set lookup those
shapes always had.

A summary's `SinkCategories` are listed by severity, highest first, then in ordinal order,
where they were listed in the order the pass met them. A slice takes its category and severity
from the first of them, so a summary that reaches both a command sink and a log sink reports
the command sink in every method and assembly order. A call through a type moved behind
`TypeForwardedTo` reads the summary and the field taints of the assembly that now declares
the type, and a summary key that two assemblies or two symbols claim answers no call.

## MVC endpoints read the model ASP.NET routes by (issues #142 and #143, behavioral)

The MVC provider builds one controller model per controller symbol, shared by the
attribute and conventional passes, and the assembly-only pass follows the same rules on
metadata. The output changes below match what `MapControllers()` and the conventional maps
register, checked against ASP.NET Core 11.0.0 on every fixture of the report.

Actions are inherited. A controller exposes the public instance members of itself and of
every base up to `ControllerBase`, `Controller` or `object`: an override replaces its base,
both members of a `new` pair stay, and routing attributes come from the nearest method of
the override chain that declares any, so an override with its own `[HttpPost]` replaces the
base's `[HttpGet]` and an override without attributes inherits the base's. An override
replaces its base even when it is no action itself, so a `[NonAction]` override hides the
base action. `[NonAction]`,
`[ActionName]`, `[Authorize]`, `[AllowAnonymous]`, `[Area]` and `[ApiController]` are
inherited the same way, and a `[NonController]` or `[Controller]` on any base decides the
derived type. A base's `[Route]` (nearest declaring type wins, at any depth) prefixes every
action, and a generic base contributes its actions to each closed controller
(`CrudController<T>` to `ItemsController`). Class routes, areas and authorization are read
from the symbol, so a base that lives in a package or another project applies too.
Partial controllers are one controller: the symbol merges the parts, so `[NonController]`,
abstract, `[Route]` and `[Authorize]` on any part decide, and the service is listed once.

Routing is decided per action. An action is attribute-routed when the controller carries a
class `[Route]` or any of its routing attributes carries a template (`[Route("")]`
included); every other action is conventional, with the verbs of its templateless
attributes (`[HttpGet]` without a template is a conventional GET, `[AcceptVerbs("POST")]` a
conventional POST). `[ApiController]` excludes its controller from conventional routing.
Static, generic, and `object`-override members are not actions; only the implementation of
`IDisposable.Dispose` is skipped, so a `new Dispose()` is an action.

Conventional expansion follows the registered patterns, `MapControllerRoute` and
`MapAreaControllerRoute` alike, with named arguments and constant patterns and area names
(`AreaNames.Admin`) read like literals. `{controller}`, `{action}` and `{area}` substitute
their concrete values (the area from an inherited `[Area]`), and every other parameter
segment keeps its name (`{id}`). Both passes decide whether a pattern serves an action by
one rule, the test ASP.NET makes for the action's required route values (area, controller
and action): a value the pattern has a parameter for is accepted, and any other value must
equal the registration's default for that key. So an area registration, which records its
area name as a default, serves the controllers of that area only, with the area prefix on
the path; `{area:exists}` serves only controllers with an area; a controller with an
`[Area]` is served only by patterns that carry an `{area}` parameter or fix its area; and
`defaults: new { controller = "Blog" }` on `blog/...` maps the blog controller's actions
only. A default for any other key (`new { foo = "bar" }`) does not constrain the match, as
in ASP.NET; such a default used to drop the whole pattern. When no conventional pattern is registered anywhere in the
scanned set and the set contains the host's startup code, no conventional endpoints are
invented; a scan that cannot see the host keeps the `{controller}/{action}` fallback.

The assembly-only pass reads the same model from metadata, across the files of the scanned
set: a controller's bases are followed into every opened assembly, so an action declared by
a base of a referenced library keeps its templates, attributes and declaring type, and the
anonymous object a `defaults:` argument builds is decoded from the constructor call. A
property or event accessor is not an action there, the way reflection's `GetMethods()` never
returns one, and a `new` slot that hides a base member keeps none of the hidden member's
attributes, where the slot inheritance of overrides still applies. An override is matched to
its base member by name and parameter types, with a generic base's type parameters replaced
by the arguments the controller closes it with (`Find(T)` of `GenOne<T>` under
`Gen1Controller : GenOne<int>`), nested parameter types told apart by their declaring type
(`Put(A.Dto)` and `Put(B.Dto)`), and a base that does not override the member skipped
rather than ending the chain. `MapAreaControllerRoute` records its area like the source
pass does, and two registrations of one pattern with different defaults stay apart. A
controller chain that carries both `[Authorize]` and `[AllowAnonymous]` reports both, as the
source pass does.

Attribute-route paths and conventional paths now agree on the bare-parameter form: the
constraint markers are dropped on both sides (`{userid:int}` and `{id:int?}` both reach
the path as `{userid}` and `{id}`), while `RouteParameters` keeps the constraints. 5.0
dropped them on the conventional side too, but dropped a whole optional segment instead
of its marker: a conventional `{id?}` now keeps the segment as `{id}`. The optional marker
is kept in `RouteParameters[].Optional`, which is true for `{id?}` and `{id:int?}` in both
passes and both routing kinds, so a consumer can still tell an optional segment from a
required one.

Two id and linking changes follow:

- Operation ids carry the path for `ANY` endpoints (`...#Any:/v1/things`), where they were
  the action name alone: an action under two class routes, or an inherited action exposed
  by two controllers, used to collapse into one id. An operation with no verb (a SignalR
  hub method, a hosted worker, a queue consumer) keeps the bare operation name it always
  had; only a verb of `ANY` takes the path.
- Two methods on one verb and path are two endpoints in ASP.NET, and both are listed:
  `X(int)` and `X(string)` under one `[HttpGet("x")]`, or the overloads `List()` and
  `List(int page)` of a conventional action (5.0 kept the first overload only, so the
  second had no entry point). The first keeps the plain operation id, and a later one
  takes its method name and parameter list as a suffix, spelled alike in both passes
  (C# keywords for predefined types, nested types joined by a dot, no by-reference
  marker): `...#GET:/api/Dup/x:X(string)` from source and from an assembly, whose ids
  already end in the method name. One method that two conventional patterns expand to the same
  verb and path stays one row.
- An endpoint names the type that declares the action in its new `DeclaringType` field
  (`ToolsBase` under `ClassName: ToolsController`), and its location follows the declaring
  method's own file. With every inherited action carrying its own entry point, a flow links
  to its own method's route instead of falling back to the nearest route above it in the
  file, which used to attribute an inherited action's flow to an unrelated route; a method
  exposed by several controllers links to the first of its routes.
- A slice whose source is a parameter seeded from the application's own route handler keeps
  application scope even when the rest of the flow lies in package code, where every node
  in dependency code used to cap it at low.

## Calls that do not bind cleanly keep their rows (issue #144, behavioral)

A call that Roslyn could not bind cleanly used to give no `MethodCalls` row unless its
receiver or created type was missing. That dropped every call with an argument the
compilation cannot type (a source-generated `AppJson.Default.Item`, a type from a package
that was not restored), every ambiguous or inaccessible call, every constructor initializer
and primary-constructor base call with such an argument, and every call with a `dynamic`
argument or receiver. Those calls now give rows. A row whose target is the one candidate the
call's arguments admit carries the new evidence kind `SourceCandidate` (score 3, source
`roslyn-source-candidate`); a row whose target is a guess between several admitted candidates
carries `SourceRoslynVirtualCandidate` (score 1, the score of a virtual-dispatch candidate). In
`dataflows` such a guess gives no method edge, so no exploit chain runs through it.

`TargetId` is the candidate the call's known arguments admit when every candidate lies in one
assembly, so the row credits that assembly's package purl as a bound call does. The admission
test reads the arguments Roslyn can still reason about on a call that did not bind: an explicit
`ref`, `out` or `in` keyword must match the parameter's, and an argument passed that way must
have exactly the parameter's type (an `int` variable or `out int v` admits neither `ref double`
nor `out double`; `out var` and a discard admit any type). A `null` literal is admitted only by
parameters that can hold null, and a method group, `default` or a collection expression rules
out the candidates Roslyn classifies no conversion for. A lambda that binds is treated the same
way; a lambda whose body does not bind converts to nothing, so it is admitted by a delegate (or
an expression tree of one) that takes as many parameters as the lambda declares, and by nothing
else. When the candidates span several assemblies the target is `Candidates:<name>`
and the row has no purl; a call on a `dynamic` receiver is `Dynamic:<name>`, and a dynamic
element access appends the brackets (`Dynamic:handlers[]`). A call with a `dynamic` argument
gives one row per admitted candidate (up to 64), because the runtime may choose any of them,
so an event projector that calls `When((dynamic)@event)` now reaches every `When` overload.
`Confidence` is `Medium` for a single target and `Low` when the target was chosen among
several candidates or is not a member. When every candidate is declared in source, a
candidate in the caller's own project is preferred, so two projects that declare the same
type no longer point each other's calls at one copy; `methods`, `dataflows` and `crypto`
apply the same preference. A row with a member target renders `CalledMethod` and `Arguments`
the way the bound row of the same call does: an extension call names its static method with
the type arguments the receiver gave it, and `Arguments` lists that method's parameter types,
receiver first. `ArgumentExpressions` keeps the call's source text, and a row without a target
renders the argument expressions.

A call whose receiver resolved but whose member the compilation cannot see (an extension
method from a package that was not restored, `connection.Query<T>(...)`) is now a
`SourceUnresolved` row with an `Unresolved:<name>` target, where it gave none.

`DeadCode` leaves out every source method named as a candidate of such a call, and a new
slice diagnostic counts the kept and dropped call sites by reason. Past the per-file cap a
site gives no row, but the source methods its candidates name still stay out of `DeadCode`.
A call on the result of an inner call that failed gives no row of its own, however the
receiver is spelled: parentheses, `await`, a logical not, a null-forgiving `!`, a cast, an
element access, a chain of member reads and a conditional access are walked through to the call
that carries the failure. On a
mixed-target tree, a call whose argument has an error type (a source-generated type the
compilation has not seen) keeps its candidate rows when every project of the tree is
restored, because restoring cannot type that argument and the mixed-tree unresolved shape
would misdescribe it.
In `dataflows`, a sink reached through such a call keeps its slice (sinks are matched against
the candidates' qualified names, where the call's text was matched before), and the receiver
carries its taint as on a bound call: an instance call's receiver reaches a sink pattern that
admits the receiver, and an extension call's receiver is the first argument of its static
method. In `crypto`, a call whose candidates are all the same API, such as
`Rfc2898DeriveBytes.Pbkdf2` with a source-generated argument, is recorded and its argument
findings (iteration count, hash algorithm) are reported; the chosen overload can differ from
the one the build binds when an argument's type is unknown. `crypto` now skips `obj/`, `bin/`
and `*.g.cs` sources as `methods` and `dataflows` do, so it no longer reports findings from
generated or build-output copies.


## Calls through an `extern alias` bind (issue #157, behavioral)

A project can give a reference an extern alias: `Aliases="Time"` on a `<PackageReference>`
(restore writes it onto the package's compile assets in `project.assets.json`), on a
`<Reference>` to a DLL, or on a `<ProjectReference>`. Dosai used to add every reference
without the alias and compile every project of a target family into one compilation, so a
call written as `Time::NodaTime.Instant.FromUnixTimeSeconds(0)` was a `SourceUnresolved`
row with the namespace `Time::NodaTime` and no purl, the call around it lost its row, and the
package's reachability fell to `Low`. A DLL that one project aliases to tell it apart from a
package of the same namespaces also entered every other project's compilation without the
alias and made their calls into the package ambiguous.

A C# project whose references carry an alias other than `global` now compiles on its own.
Its references are those of its family, with its aliases applied by assembly simple name
(the restore output names a package's assemblies; an item's own name or hint path names a
DLL), the DLLs under its own directory, and the rest of the family as a compilation
reference. Every other project keeps the family's compilation, which no longer takes the
DLLs under an aliased project's directory. A tree without aliases compiles as before and
its output does not change. The visible changes on an aliased tree:

- Calls through an alias are `SourceRoslynDirect` rows with the bound assembly, namespace
  and purl, the calls around them keep their rows, and `PackageReachability` counts them.
  `dataflows` keeps the slices and `crypto` the findings that depended on those calls.
- A call the build binds to a DLL the project references by file (`<Reference>` with a hint
  path outside a `packages.config` folder) no longer carries the purl of a package whose
  name matches the call's namespace: the vendored `FakeNoda.dll` that declares
  `NodaTime.Instant` is not `pkg:nuget/NodaTime`. This holds on trees without aliases too.
  A hint path into a v3-layout package folder
  (`packages/clock/1.0.0/lib/net11.0/Clock.dll`) names `clock@1.0.0` the way a
  `packages.config` folder does, instead of reading the version folder as a composite
  name.
- A file inside an in-tree NuGet package folder (one carrying NuGet's `.nupkg.metadata`
  marker) is left out of the source compilation as build output when a
  `project.assets.json` of the tree names that package folder, as a library or as a
  downloaded dependency such as a reference pack, and is offered as restore cache instead; the folder is found from any layout depth
  (`runtimes/linux-x64/lib/...`, `analyzers/...`) by walking to the root. An unrestored
  folder's DLL a project references by hint path still binds, and a restored folder's file
  the restore output does not offer still binds from the file.
- A call through a `<ProjectReference Aliases>` binds to the referenced project's method,
  so the method leaves `DeadCode`. The referenced project is compiled as an assembly of its
  own to carry the alias. That compilation is named after the project, and a
  `InternalsVisibleTo` from another project of the tree keeps granting access to it (a
  strong-named friend is claimed through the public key the `InternalsVisibleTo` attribute
  names, with a diagnostic when that key does not parse), but every output field still renders the
  family's shared assembly name, so no row, id or graph node changes spelling. Linked
  files (`<Compile Include="..\Shared\X.cs">`, globs included) join the aliased project's
  compilation, `Exclude` and `<Compile Remove>` take files out of it, and an item whose path
  uses an MSBuild property is skipped with one diagnostic per project. A DLL under an aliased
  project's directory stays with the family when another project references that same path, and
  an aliased project that another project of the family references binds there as a
  compiled assembly, so its members and its own access rules apply.
- An unresolved row loses an extern alias qualifier (`Time::`, named by an `extern alias`
  directive in scope) along with `global::`, so its `Namespace` is the namespace written after
  it and resolves a purl the way an unaliased call does. A using alias's qualifier
  (`pbr::FileDescriptor` in generated gRPC code) stands for a namespace of its own and stays.
- New `Diagnostics` lines name the projects that compile on their own and their aliases,
  and the extern alias directives whose alias no reference of their project carries, with
  the project (the build's CS0430). An alias that a custom target sets on `ReferencePath`
  (Hangfire's test projects do this) is named as such: Dosai does not run targets.
- The `Semantic binding failed for N call sites` diagnostic no longer advises restoring or
  building when every project of the tree has its `obj/project.assets.json`: it says what
  else leaves a call unresolved, and points to the extern alias diagnostic when that one is
  present.

## Damaged-assembly reads and delegate summaries in the IL passes (behavioral)

Five fixes change what `dataflows`, `crypto` and `agent-context` report on assemblies read
from IL. One keeps the commands running where they exited with no report.

- An `ldftn` whose token names no member (a TypeDef token, the shape a damaged assembly
  carries; the runtime itself refuses to run such a file) crashed the pass with a
  `NullReferenceException` that escaped the per-method catch, so the scan exited 1 with no
  report. The prescan keeps only resolved targets, and the scan completes with the damaged
  method's calls left out.
- A TypeRef row whose ResolutionScope names the row itself recursed without a bound and
  overflowed the stack, which no handler catches, and a long crafted signature blob drove
  the signature readers just as deep. The scope walk is iterative with a seen-set and the
  nesting bound the qualified-name walks use, the signature readers cap their depth, and a
  state-machine attribute row that does not decode skips its method instead of taking the
  run down. A crafted assembly now scans with exit 0 and keeps its application flows.
- When a facade swap puts a forwarding copy of a referenced assembly beside the app
  (`[assembly: TypeForwardedTo]`, the real type in the implementing assembly), the
  interprocedural summary of a callee in the forwarded type was missed and its sink
  disappeared from the report; a field of the forwarded type was keyed differently by its
  writer and its reader the same way. Summary lookup and field-taint keys now follow the
  forwarder chain, bounded, to the assembly that holds the body, so the report matches the
  binary before the swap.
- The summary pass rewrote any `Invoke` whose receiver carried no parameter taint into a
  call to the method's `ldftn` target, so a delegate read from a static field, one returned
  by another call, and `MethodInfo.Invoke` were analyzed as calling that target and
  reported flows the program cannot make. Only a delegate the method itself constructs
  (`newobj` over its own `ldftn`) is rewritten now; the state tracks the instruction that
  produced each stack value, so the rewrite fires on the delegate object the call built.
- The open-symbol fallback of the summary lookup opened the whole method symbol, generic
  arguments in the parameter types included, so two overloads over different `Tuple<T>`
  arguments claimed one key and a call could answer with the other overload's summary, the
  winner depending on which assembly settled first. The open key keeps the parameter list
  and return type closed, a key claimed by two distinct symbols answers nothing, and only a
  closed-generic call site takes the open path at all.
- Body-mode `Invoke` on a delegate dropped the bound receiver, the display class or object
  an instance target closes over, so a captured variable's taint never reached the lambda
  body's sink. The `Invoke` site now binds the target's receiver facts against the state
  the caller stored in the delegate object, so a lambda that sinks a captured
  `Console.ReadLine` result reports that flow; a static target is unchanged.

## Minimal-API flows name their own route, and package reachability lists entry points (issue #140, behavioral)

Two changes to the derived facts of `dataflows` (and the same facts wherever `agent-context`
and `crypto` reuse them), plus one to `methods`.

- A flow whose source sits inside a minimal-API route handler used to resolve its exploit chain
  to the program's Cli entry point: the data-flow nodes of a lambda body carried the enclosing
  top-level method's id, which is the Cli entry point's own `MethodId`, so the reverse-walk
  resolution landed there and overwrote the line heuristic that had named the route. This is
  the defect behind the migration-5.0 note's promise that handler flows attribute to their
  route: they now do for handlers written in source. Nodes
  created inside an anonymous or local function now carry the innermost function's id in a
  `functionId` property beside the enclosing method's `methodId`. When that function is nested
  in further anonymous or local functions, `enclosingFunctionIds` lists their ids, nearest
  first, as a JSON array in a string (the `Properties` values are strings). The chain resolves
  to the nearest of these functions that is itself an entry point, so a sink in a lambda or
  local function inside a route lambda belongs to the route. The plain reproducer of the issue now reports the chain
  and both weaknesses (the source pass's and the IL pass's) on
  `ep:op:svc:minimal-api:_/Program.cs#POST:/import` with exposure `anonymous-http`, or
  `authenticated-http` when the route requires authorization; `GET /health` keeps nothing and
  the Cli entry point owns no flow out of a route lambda. A lambda that is no entry point (a
  query projection, a `Task.Run` body) keeps the enclosing method's chain as before.
- `PackageReachability[].EntryPointIds`, empty since the field was introduced, is now filled.
  In `dataflows` it lists the entry points whose exploit chains reach the purl (the slice's
  purls joined to their resolved chains). In `methods`, which has no chains, it lists the entry
  points the purl's call-graph nodes are reachable from; that list is bounded to the 16 entry
  points `Reachability[].ReachableEntryPoints` records per node, while `Reachable` stays the
  exact flag.
- A minimal-API handler written as a local function (`app.MapPost("/x", Import)`) now has its
  handler named on the entry point: `MethodId` and `MethodName` carry the local function, where
  they were null before and the route's flows fell back to the file's line heuristic.

## Conventional MVC routes are scoped to the app that registers them (issue #173, behavioral)

With two ASP.NET Core MVC apps in one tree, every conventional controller was expanded under
the route patterns of both apps, and two same-named controllers in different projects merged
into one controller carrying both class routes. Registrations and controllers are now scoped
by project:

- A conventional pattern reaches the controllers of the project that registers it, of every
  project that project references through `ProjectReference`, transitively, and of every
  project that references it (a library whose extension method registers the routes of the
  app that calls it), never the controllers of a sibling app. A controller or a registration in a file no project owns (a
  file-based app) keeps the historical unscoped behaviour, so a bare-directory scan is
  unchanged.
- Two controllers with the same full name in different projects stay two controllers: their
  class attributes (`[Route]`, `[Area]`, `[ApiController]`, `[NonController]`, `[Authorize]`,
  `[AllowAnonymous]`) come from their own project's declarations, and their actions from their
  own projects' members (inherited actions still apply). Each keeps its own conventional row
  when both apps map the same path. A class `[Route]` is read whether its template is
  positional, named (`template:`) or written through an alias of `RouteAttribute`. They share one service id, the controller's full
  name, so the service is emitted once and carries the routes of both.
- One registration made twice by one app maps two endpoints, the way ASP.NET maps them, so the
  row appears twice; two different patterns that expand to the same verb and path still
  collapse to one row as before.
- The assembly-only pass names the assembly behind every conventional registration it reads
  from IL and expands a controller only under the registrations of its own assembly, of the
  assemblies that reference it and of the assemblies it references, so two apps' build outputs scanned side by side each keep
  their own routes.

## Record request types no longer classify through EqualityContract (issue #124, fix)

The data classifier walked every member of a request type, including the compiler-generated
`EqualityContract` property every record has, and followed that property's `System.Type` into
`Type.FullName`, which matches the `fullname` pii keyword: a `PaymentRequest(string
CardNumber, decimal Amount)` record was reported as carrying pii beside its financial entry.
Implicitly declared members are skipped now (`ISymbol.IsImplicitlyDeclared`), and the walk
does not enter the members of runtime types (metadata types under the `System` namespace),
which are runtime surface rather than request data. A generic runtime type such as `Task<T>`
or `List<T>` is walked through its type arguments, and source types are walked whatever their
namespace, so a record holding another record keeps that record's classifications.

## Analyst-named trusted package folders (issue #138, additive option)

A `packageFolders` entry outside the scan root was followed only when the machine configures
it through NuGet itself, and the only way to widen that was to change NuGet's configuration.
The repeatable `--trust-package-folder <dir>` option (`methods`, `dataflows`, `crypto`,
`agent-context`) and the `DOSAI_TRUSTED_PACKAGE_FOLDERS` environment variable (path-list
separated, for hosts such as the MCP server) name further trusted package folders for one
run. A named folder goes through the same checks as the configured ones (absolute, local,
never UNC, resolved before comparison) and must exist; a refused value is named in the
report's `Diagnostics`, and the skip diagnostic for an untrusted `packageFolders` entry now
names the option.

## JSON Schema for the methods and dataflows reports (issue #135, additive)

`schema/dosai-methods-5.1.0.schema.json` and `schema/dosai-dataflows-5.1.0.schema.json`
describe the two reports (JSON Schema draft 2020-12) and ship with every GitHub release. The
shapes are generated from the result types with the same serializer settings the writers use,
so nullability, optional properties and the enum values are exactly what the reports contain;
`Metadata.SchemaVersion` is constrained to major 5, and the closed string sets Dosai controls
(`EvidenceKind`, `Exposure`, `TrustZone`, severity, scope) are enums. The files are
regenerated with the maintainer `dosai schema` command, and a test fails when the checked-in
copy differs from what the generator produces. The reports themselves are unchanged: no
`$schema` property is written into the JSON.
