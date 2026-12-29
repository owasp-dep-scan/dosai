# Dosai command reference

This guide documents each Dosai command from an implementation and security analysis perspective. It explains the command purpose, inputs, output artifacts, core algorithm, strengths, and known limits.

## `--debug` (all commands)

`--debug` (or `DOSAI_DEBUG=1` / `DOSAI_DEBUG=true` in the environment, for callers such as cdxgen that cannot change arguments) turns on phase-granularity progress logging on stderr: resolved input path and runtime facts at startup, file-discovery counts per extension taken from the analyzers' own tree walk (with how many directories and files `--exclude` pruned), assembly scoping (kept/dropped and why), slow (> 1 s) assembly loads and load failures with the reason, Roslyn tree and reference counts per language, the dispatch-index build and the parallel symbol-analysis worker count, call graph node/edge counts after each build stage, the reachability bucketing path taken (condensed bitsets vs the budgeted walk fallback) with elapsed time, framework analyzer result counts, the framework-reference source (`trusted-platform-assemblies`, `bundled-runtime` or `installed-shared-framework`), reference-assembly sources skipped and trimmed, the compiler's declaration errors as a histogram by id (computed only under `--debug`), and output bytes written. While any phase runs longer than 30 seconds, a heartbeat names the innermost running phase with heap and working-set size, so a long run says where it is instead of appearing hung.

The log is designed to be pasted into an issue: it contains paths, counts, assembly and phase names, and timings only - never file contents, source text, string literals, secret or environment variable values, or child-process command lines (`--restore`/`--build` report the dotnet verb and exit code only). All output goes to stderr, so JSON artifacts and the `mcp` JSON-RPC stream on stdout are unaffected, and results are identical with and without the flag. When `--debug` is off (the default) each debug call is a single flag check and no messages are constructed.

## Command map

```mermaid
flowchart TD
    CLI[Dosai CLI] --> Methods[methods]
    CLI --> Dataflows[dataflows]
    CLI --> Crypto[crypto]
    CLI --> Agent[agent-context]
    CLI --> Report[report]
    CLI --> Diff[diff]
    CLI --> Query[query]
    CLI --> MCP[mcp]

    Methods --> MethodsJson[MethodsSlice JSON]
    Methods --> CallGraph[Call graph export]
    Dataflows --> DataflowJson[DataFlowResult JSON]
    Dataflows --> DataflowGraph[Data-flow graph export]
    Crypto --> CryptoJson[Crypto analysis JSON]
    Crypto --> CBOM[Combined CycloneDX CBOM]
    Agent --> AgentJson[Agent context JSON]
    Report --> Markdown[Markdown report]
    Diff --> DiffJson[Diff JSON]
    Query --> QueryJson[Filtered JSON]
    MCP --> JsonRpc[Line-delimited JSON-RPC]
```

The CLI is implemented in `Dosai/CommandLine.cs` with `System.CommandLine`. Commands share a small set of options where possible. `--path` points at a source tree, source file, assembly, executable, or NuGet package where supported. `--o` writes the primary output file and defaults to `dosai.json`.

## `methods`

`methods` builds the structural inventory used by most other analysis features.

```bash
dotnet run --project ./Dosai/Dosai.csproj -- methods \
  --path ./Dosai \
  --o /tmp/dosai-methods.json \
  --callgraph-format graphml \
  --callgraph-out /tmp/dosai-callgraph.graphml
```

Supported call graph formats are `mermaid`, `graphml`, and `gexf`. If `--callgraph-out` is omitted, Dosai derives the output name from `--o` and the selected format.

Calls made directly in field, auto-property and event initializers are recorded under the
constructor the compiler runs them in (issue #130): the static constructor (`.cctor`) for
static members, every declared instance constructor for instance members (one row each, at the
initializer's own line), the generated parameterless one when a reference type declares none,
and declared constructors only for structs, because a struct's implicit parameterless
constructor never runs initializers. A declared static constructor's node id is `Ns.T..cctor()`
with no return-type suffix, matching the IL passes. Attribute arguments stay out of scope, and
Visual Basic initializer calls are recorded nowhere yet, with a diagnostic saying so.

Framework-analysis options:

| Flag                          | Effect                                                                                                                                |
| ----------------------------- | ------------------------------------------------------------------------------------------------------------------------------------- |
| `--classify-data`             | Classify request/response DTO members as pii/credential/financial/health (default)                                                    |
| `--no-classify-data`          | Disable data classification                                                                                                           |
| `--max-conventional-routes N` | Cap conventional routing expansion, default 500                                                                                       |
| `--include-prompt-text`       | Emit full system prompt text in `AiComponents` (default: SHA-256 prefix + first 200 chars; secret-shaped prompts are always withheld) |

Output-shaping option:

| Flag                 | Effect                                                                                                                       |
| -------------------- | ---------------------------------------------------------------------------------------------------------------------------- |
| `--sections <names>` | Comma-separated top-level sections to write in the JSON, e.g. `Metadata,Dependencies,MethodCalls`; see [Output size](#output-size) |

Build-preparation options (also accepted by `dataflows`, `crypto`, and `agent-context`):

| Flag        | Effect                                                                                                                                               |
| ----------- | ---------------------------------------------------------------------------------------------------------------------------------------------------- |
| `--restore` | Run `dotnet restore` on the discovered solution or projects before analysis, so package assemblies resolve from the NuGet cache without build output |
| `--build`   | Run `dotnet build` before analysis (implies restore); produces `bin/` output the assembly pipeline can also use                                      |

Both flags are opt-in because they execute MSBuild from the target repository (props/targets imports, source generators); see `docs/THREAT_MODEL.md`. Analysis continues as-is when the invocation fails or times out. Trees that carry `obj/project.assets.json` but no build output do not need either flag: the analysis resolves package assemblies from the NuGet packages cache named by the assets file.

Restore-output option (also accepted by `dataflows`, `crypto`, and `agent-context`):

| Flag                      | Effect                                                                                                          |
| ------------------------- | --------------------------------------------------------------------------------------------------------------- |
| `--restore-output <file>` | A `project.assets.json` that belongs to a project under `--path` and lies wherever the build put it (repeatable) |

With the artifacts output layout (`UseArtifactsOutput`, `ArtifactsPath`) or a redirected `BaseIntermediateOutputPath`, restore writes a project's `project.assets.json` outside the project folder. A scan of that folder then finds no package assemblies and no package versions. Dosai does not read outside `--path` on its own, so the caller names the file:

```shell
dosai methods --path <repo>/App --restore-output <repo>/artifacts/obj/App/project.assets.json --o methods.json
```

The file must be a regular file named `project.assets.json`, and its `project.restore.projectPath` must be a project file of the scanned tree: under `--path`, not excluded and not under `node_modules`. The two paths are compared with links resolved. Any other file is skipped with a `--restore-output` line in `Diagnostics` that says why (`agent-context` output carries no `Diagnostics`). Nothing else beside the file is read, and its `packageFolders` entries follow the same trust rule as those of a file in the tree. `--exclude` does not hide a named file. A named file that the scan finds anyway is read once. Where a named file and a file of the tree describe the same project, such as a leftover `obj/` folder, the named one answers first.

The recorded project path is the location of the restore, so a file restored in another checkout or on another machine is skipped. The `mcp` command does not take the option, because a restore output belongs to the project of one scan and the server scans whatever path each request names.

Trust option (also accepted by `dataflows`, `crypto`, and `agent-context`):

| Flag                        | Effect                                                                                                                                                                             |
| --------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `--trust-package-folder <dir>` | An extra package folder to trust for reading restored package assemblies (repeatable). Absolute, local, never UNC, and it must exist; a refused value is named in `Diagnostics` |

The restore reader follows a `packageFolders` entry from `project.assets.json` only when it sits under the scan root or matches a packages folder the machine configures through NuGet itself (`NUGET_PACKAGES`, `NUGET_FALLBACK_PACKAGES`, the default global packages folder, the user-level `NuGet.Config`, the Visual Studio shared offline folder on Windows). This option names further folders for the one run: a cache another account or environment restored (a CI service under `SYSTEM` on Windows, a read-only cache mounted from a build container). Hosts that cannot pass options, such as the MCP server, name the same folders with `DOSAI_TRUSTED_PACKAGE_FOLDERS` (separated by the platform path separator). The named folders go through the same checks as the configured ones (absolute, local, never a network or device path) and are compared with the `packageFolders` entry by full path, so name each folder the way the assets file spells it. Naming a folder is an explicit trust decision by the analyst and re-opens the dependency load confusion the default rule closes; see `docs/THREAT_MODEL.md`.

```shell
dosai methods --path <repo> --trust-package-folder 'C:\WINDOWS\system32\config\systemprofile\.nuget\packages' --o methods.json
```

Exclusion option (also accepted by `dataflows`, `crypto`, and `agent-context`):

| Flag               | Effect                                                                                             |
| ------------------ | -------------------------------------------------------------------------------------------------- |
| `--exclude <glob>` | Skip matching files and directories under `--path`; repeat the flag or pass several globs after it |

Globs are relative to `--path` and follow gitignore/fast-glob conventions: `*` and `?` stay within one path segment, `**` spans segments, a glob without a slash matches a name at any depth (`node_modules`, `*.Designer.cs`), a glob with a slash is anchored at the root (`BuildOutput/**`), and a trailing `/` matches directories only. An excluded directory is pruned, so nothing beneath it is read - useful for build-output trees with partial dependencies, or for forwarding a caller's own excludes (for example cdxgen's `--exclude`). Negated globs (`!pattern`) are rejected. Matching ignores case except on Linux.

```shell
dosai methods --path <repo> --exclude 'BuildOutput/**' '**/*.Designer.cs' --o methods.json
```

### Implementation flow

```text
input path
  ├─ .nupkg? extract relevant entries to temp directory
  ├─ assemblies: Reflection and MetadataLoadContext-style inspection
  ├─ C# and VB source: Roslyn syntax trees and semantic models
  ├─ F# source: language frontend with FSharp.Compiler.Service availability marker
  ├─ R source: Rscript getParseData parser when DOSAI_RSCRIPT names an absolute Rscript outside the scanned tree, managed fallback otherwise
  ├─ VC++/C/C++ source: conservative frontend extraction
  ├─ API endpoint extraction
  ├─ call capture through IOperation where Roslyn is available
  ├─ call graph node and edge normalization
  └─ package URL enrichment
```

```mermaid
flowchart LR
    Source[Source files] --> Roslyn[Roslyn C# and VB]
    Source --> Lang[Language frontends]
    Assemblies[Assemblies] --> Reflection[Reflection]
    Nupkg[NuGet package] --> Extract[Temporary extraction]
    Extract --> Source
    Extract --> Assemblies
    Roslyn --> Calls[MethodCalls]
    Lang --> Calls
    Reflection --> Methods[Methods]
    Roslyn --> Methods
    Lang --> Methods
    Calls --> Graph[CallGraph]
    Methods --> Slice[MethodsSlice]
    Graph --> Slice
```

### Algorithm and logic

For C# and VB, Dosai creates a compilation across the inspected source set. It adds the .NET shared framework's assemblies and managed assemblies found under the inspected root as metadata references. This improves cross-file symbol binding compared with one-file parsing. Method and constructor symbols are converted into stable IDs that include containing type, method name, parameter types, generic type information where available, and return type for non-constructors. A generic method's name carries its arity marker (`Run`1`) and the type of a `ref`, `out` or `in` parameter carries the byref suffix (`int&`), so overloads that differ only by the passing convention or by the number of type parameters have ids of their own (issue #164).

Call graph capture prefers Roslyn `IOperation` rather than syntax-only invocation matching. The operation walker records method calls, constructor calls, property gets and sets, delegate-style calls where represented by operations, and source spans. It also adds inferred evidence for virtual/interface dispatch, delegate and event callbacks, selected DI/framework registrations, service resolution, and simple reflection patterns. Every call graph edge is normalized so both endpoints exist as nodes. External calls become external nodes when Dosai cannot map them to a source declaration. API endpoints come from the framework providers, for C# and Visual Basic MVC controllers alike (issue #170): the MVC provider reads the class route, the verb attributes and the actions a controller inherits from the compilation's symbols. The syntax-only `ApiEndpointAnalyzer` keeps only the Visual Basic rows no provider owns, such as a verb attribute on a type that is no controller. Conventional route registrations (`MapControllerRoute` and the like) are read from C# only, so a Visual Basic project that registers them in VB gets its attribute-routed actions and no rows for its conventional ones.

An assembly that sits under a package repository folder of the tree is the package's own content, tools included: a `packages/<id>.<version>/` folder of a `packages.config` restore, a `packages/<lowercased id>/<version>/` pair, or a folder that a `project.assets.json` `packageFolders` entry declares. Its methods stay out of `Methods` and out of the call graph, and a call into the package's `lib` assembly keeps its binding and its purl, so the package is reachable only through such a call (issue #160). The rule stops at the scan root: a scan whose root is itself a package repository folder, in either layout, answers that package's own content as the application, and so does a root at the repository folder itself or at one package's id folder of all its versions, when nothing else under the root is application code.

Directory source enumeration excludes `bin` and `obj` source files relative to the inspected root. Assembly enumeration remains valid for build and publish output directories, so binary-only use cases can still pass a `bin/Debug/...` path directly. For assembly rows the CLI entry point comes from the assembly itself (the method `Assembly.EntryPoint` names, often private or the compiler's `<Main>` wrapper of an `async Task Main` build), the `Main`/`<Main>$` name match decides only source rows, an assembly row folds onto the source row of the member it names only when the assembly is the build of that source, and two applications in one scan root keep their own Cli entry points with ids that carry the file (global-namespace `Program.<Main>$` spells alike).

Symbol analysis runs in two stages, both spread across one worker per processor, each on a dedicated large-stack thread. First a dispatch index is built once per compilation: interface and base-type buckets over the concrete types, plus the object-creation evidence used for RTA ranking, collected per syntax tree in parallel. Then the per-file Roslyn analysis runs, with workers claiming the next file as they free up. Virtual/interface dispatch lookups go through the index and are memoized per (target, receiver) pair, so a call site pays the hierarchy walk once per distinct pair instead of once per site. Per-file results merge in file order, so the output is byte-identical regardless of the worker count. `DOSAI_SYMBOL_ANALYSIS_WORKERS=<n>` caps the worker count for memory-constrained hosts (each worker holds one file's semantic model at a time), `DOTNET_gcServer=0` switches the process from its default server GC back to workstation GC, and `DOTNET_GCConserveMemory=7` lowers the peak working set (about a fifth on `dotnet/runtime`) for a few percent more time; with `--debug` the log reports the effective count, the dispatch-index phase, and the number of call sites whose dispatch resolution failed.

Dispatch candidates are synthesized only for virtual invocations: `base.M()` (VB `MyBase.M()`/`MyClass.M()`) runs exactly the bound method and gets no candidate edges. A call site keeps at most 16 candidate edges, instantiated (`rta-candidate`) types first, then the others in declaration order.

On very large roots (hundreds of thousands of files across many unrelated solutions), prefer pointing `--path` at one solution or project directory per scan: `methods` builds a single whole-program graph over everything it is given, so a repository root costs more than the sum of per-solution scans and produces one combined graph rather than per-product graphs.

F#, R, and VC++ frontends are intentionally tolerant of incomplete project metadata. F# evidence is marked with `FSharp.Compiler.Service` when the compiler service can be loaded. R uses `Rscript` and `getParseData` when the environment sets `DOSAI_RSCRIPT` to an absolute Rscript executable outside the scanned tree, which gives parser-level tokens and source locations. PATH is never searched for Rscript, because every PATH entry a scan can influence (an ancestor's `node_modules/.bin` that npm or npx put on PATH included) could make the tree run its own executable; the managed fallback parses the file when the variable is unset or the named file is refused. VC++ extraction does not require `compile_commands.json`, so it can still produce inventory and call evidence for partial native projects.

### Output

The primary output is `MethodsSlice`. Important collections include `Methods`, `MethodCalls`, `Properties`, `Fields`, `Events`, `Constructors`, `CallGraph`, `ApiEndpoints`, `EntryPoints`, `Reachability`, `RecursionClusters`, `DeadCode`, `SecurityFindings`, `PackageReachability`, `AssemblyInformation`, and `SourceAssemblyMapping`. `PackageReachability[].SourceLocations` records source-file-backed call graph nodes or edges that support each reachable PURL, and `PackageReachability[].EdgeIds` name edges of the final `CallGraph`, where same-site collapsing has merged duplicate call sites into one counted edge (`CallSiteCount`), each merged group appearing as its surviving edge's id. If a project has dependency/import PURLs but no package-attributed call graph edge, Dosai also emits low-confidence dependency-backed reachability facts from `Dependencies[]`; this keeps VB `Imports`, F# `open`, and R `library`/`require` evidence available to SBOM occurrence matching. Assembly DLL fallback locations are filtered out so downstream tools can prefer actionable source files. `methods` lists every member of an assembly that can be read, and `Diagnostics` names each dll that is left out or read in part.

`DeadCode[]` (schema 4.1.0) lists source-declared methods and constructors that no entry point reaches and no reflection/DI evidence keeps alive. It is the inverse of the reachability index, capped at 500 entries. Only reviewable targets are listed: entries must resolve to a `.cs`/`.vb`/`.fs` source location (so binaries pulled into a source scan are skipped), and compiler-synthesized members (lambdas, local functions, closures, iterator and async state machines, identified by their `<`-prefixed names: `<Run>b__0_0` in IL, `<Run>lambda1` and `<Run>Helper` in source) are excluded. Members of generic types are included; their node ids embed the type arguments (`Box<T>..ctor(T)`). The report is suppressed entirely when the reachability budget was exhausted, because an unvisited node is then unknown rather than unreachable. `Reachability[].KeepAlive`/`KeepAliveReasons` explain why an unreachable node was still retained (for example an `AddSingleton<T>()` registration or `Activator.CreateInstance` target). Top-level-statement programs (the default `dotnet new console` template) report their synthesized `<Main>$` like any declared `Main`, so a modern CLI keeps its entry point, reachability facts, and exploit chains.

### Output size

`--sections <names>` bounds the JSON the same way `--crypto-dataflows` bounds the crypto output. The value is one comma-separated list of top-level section names, matched case-insensitively with duplicates collapsed, and a typo fails before any analysis runs. The valid names, in the order they are written, are `Metadata`, `Dependencies`, `Methods`, `MethodCalls`, `AssemblyInformation`, `Properties`, `Fields`, `Events`, `Constructors`, `CallGraph`, `ApiEndpoints`, `EntryPoints`, `Reachability`, `RecursionClusters`, `DeadCode`, `SecurityFindings`, `PackageReachability`, `SourceAssemblyMapping`, `Services`, `AiComponents`, `Frameworks` and `Diagnostics`; the error message for an unknown name lists them too. `Metadata` is always written, whatever the list says: a report without it cannot be identified (Tool, SchemaVersion, AnalyzerVersion). Written sections keep contract order whatever order the list gives, and `Metadata.OmittedSections` names what was left out, in contract order. The option applies to the JSON only: analysis, `Diagnostics` and every kept section are exactly what an unfiltered run produces, and `--callgraph-format` exports the full graph whatever the selection.

On the issue-#96 generated tree (400 files of 25 methods each) the report shrinks from 25,821,600 bytes to 10,277,337 (60.2% less) with the nine sections cdxgen reads: `Methods` alone is roughly half of the full report. On real trees the same selection cuts a similar share: `eShopOnWeb` 93,471,329 to 39,238,191 bytes (58.0%), `CleanArchitecture` 483,773,109 to 186,396,366 (61.5%).

```shell
dosai methods --path <repo> --o methods.json \
  --sections Metadata,Dependencies,MethodCalls,AssemblyInformation,CallGraph,PackageReachability,Services,ApiEndpoints,AiComponents
```

Omitting a section drops its data but not the ids other sections carry, so a consumer that needs those references should keep the sections they point into. The cross-section id references are:

- `PackageReachability[].NodeIds`/`EdgeIds` → `CallGraph.Nodes[].Id`/`CallGraph.Edges[].Id`, and `PackageReachability[].EntryPointIds` → `EntryPoints[].Id`
- `Reachability[].NodeId` → `CallGraph.Nodes[].Id`, and `Reachability[].ReachableEntryPoints` → `EntryPoints[].Id`
- `RecursionClusters[].MemberIds` → `CallGraph.Nodes[].Id`; a non-negative `Reachability[].SccId` n is the cluster `RecursionClusters[].Id` `scc<n>`, while a self-recursive method has its own negative `SccId` and the cluster `scc-self-<node id>`
- `DeadCode[].NodeId` → `CallGraph.Nodes[].Id`
- `EntryPoints[].MethodId` → `CallGraph.Nodes[].Id` (an entry point whose method has no node, or no `MethodId`, reaches nothing)
- `MethodCalls[].SourceId`/`TargetId` → `CallGraph.Nodes[].Id`

The MCP `dosai.methods` tool takes the same list as an optional `sections` argument (default: every section); unknown values are rejected in both the CLI (parse error) and the MCP tool (JSON-RPC error).

### Strengths

`methods` is the best starting point for repository inventory. It gives stable graph IDs, API endpoint metadata, package URL enrichment, and language frontend evidence from a single command. It is robust against missing references and partial source trees.

### Weaknesses and edge cases

Reflection-based assembly inventory is enriched with IL method-body call graph extraction for managed binaries. Portable PDBs improve call locations: an IL call record and its edge carry the source file relative to `--path` like source rows do, a tree-built assembly's deterministic (`/_/`) or foreign build paths are placed in the tree, and a file with no place in the tree leaves `Path` out with `FileName` still set (issue #79). The binary call graph includes direct calls, constructor calls, generated async/iterator call collapse, delegate/event callback targets, and shared CHA/RTA-style virtual candidates for instantiated application types. Roslyn semantic quality depends on available references. F#, R, and VC++ frontends are conservative and may over-approximate calls when full project metadata is absent. VC++ extraction does not yet perform full libclang semantic analysis. Should Roslyn throw while resolving an implementing member for a dispatch candidate, Dosai abandons that one candidate, keeps the direct edge and the call's other candidates, and appends `Dispatch resolution failed at N call site(s), first <file>:<line> (...)` to `Diagnostics` instead of aborting the scan. (A call to a generic method declared on a generic interface used to hit this and abort `methods`; it now resolves, issue #64.)

Two diagnostics explain degraded call binding. When call sites could not bind because an
assembly was missing, `Diagnostics` carries the `Semantic binding failed for N call sites ...`
line, which names the reason (no framework references, missing reference packs, or missing
target assemblies). When a file holds more than 512 distinct call sites that did not bind (a
missing target, or candidates Roslyn named but could not choose between), the sites past the
cap are not recorded, though their in-source candidates still stay out of `DeadCode`, and one
further line names the cap, the files that reached it, the sites not recorded, and the first
few files in file order. Call sites past the cap whose namespace qualification resolves to a
package the run knows are kept as rows, one per resolved purl per file, and the same line names
how many such sites each capped file kept and the first purl: where no site resolved, nothing
was kept and no package call hides in the padding. Only sites that give a row count against the
cap, and every call of one chain counts on its own: the site id is the statement's start plus
where the callee's own spelling ends, so a file of chained calls is bounded like any other. An
unresolved call whose callee spelling passes 256 characters is recorded by the dotted name its
left spine spells; a receiver that is itself a value (the end of a long call chain) is recorded
under its member name alone, with no namespace. Calls a file reaches only through a `using`
directive have no qualification of their own, so a site past the cap with no qualification in
the callee is not kept. Restore-output refusals are also per-root diagnostics: a
`packageFolders` entry that is a UNC path, not absolute, unresolvable, outside every trusted
root, or naming an in-tree folder that resolves outside the scanned tree is skipped with a line
naming the entry and the reason, and a library path or compile asset whose segments are not
plain path segments (or whose resolved location leaves an in-tree package folder) is skipped
with a line naming the assets file, the package, and the refused value.

`methods` also accepts `--mcp-allowlist <file>` (schema 4.1.0): a policy file of approved MCP
stdio transport commands (one per line, `#` comments). Commands on the list are not flagged by the
MCP transport security assessment that runs with the endpoint security findings.

## `dataflows`

`dataflows` builds source-to-sink slices for security triage from source trees, managed assemblies, or combined source/assembly directories.

```bash
dotnet run --project ./Dosai/Dosai.csproj -- dataflows \
  --path ./Dosai \
  --o /tmp/dosai-dataflows.json \
  --pattern-packs all \
  --graph-format gexf \
  --graph-out /tmp/dosai-dataflows.gexf
```

Field and property initializers, expression-bodied properties and indexers, and a primary constructor's base arguments are analyzed on unbuilt trees, so a flow that only lives in a member initializer (`private static readonly string c = Console.ReadLine()!;` read later by `Process.Start`) is reported without a build; a static field initializer's taint reaches the methods that read the field, with the source node placed at the initializer under the synthesized constructor's method id. On a built tree each flow is reported once: the source pass claims its flows and the assembly pass drops its duplicates.

Common options are `--patterns`, `--pattern-packs`, `--dependency-flows` (`all` or `reachable`: analyze only the package methods application code reaches, following interface and virtual dispatch to the types reached code instantiates; much faster when packages are large, with flows through package bodies no reachable path executes left out; `all` is the default for a built source tree and `reachable` for an assembly-only input such as a publish directory), `--graph-format`, `--graph-out`, `--print`, `--print-sources-sinks`, and `--suppress`. Supported graph formats are `mermaid`, `graphml`, and `gexf`. By default, `dataflows` writes the JSON and optional graph artifacts without printing flow details to stdout. Use `--print` for a human-readable path view, and use `--print-sources-sinks` only for source/sink pattern diagnostics.

Use `--patterns` to merge project-specific source, sink, passthrough, and sanitizer patterns with Dosai's built-in patterns:

Use `--suppress suppressions.json` to filter known-accepted findings (schema 4.1.0). The file is a JSON array of `{ "file", "line", "sliceKey", "weaknessId", "category", "expires", "reason" }` entries. An entry matches only when **every** field present in it matches, so `file`+`line` cannot over-suppress other files and `file`+`category` cannot suppress a whole category repo-wide. `file` and `line` must both hold for the _same_ location (the flow's source or its sink), so a `file` taken from one end of a flow never pairs with a `line` from the other. Matching, non-expired entries remove the corresponding slices and weakness candidates (with a `Suppressed ...` diagnostic); expired entries let the findings resurface, so suppressions double as a review backlog.

```bash
dotnet run --project ./Dosai/Dosai.csproj -- dataflows \
  --path ./src \
  --patterns ./dataflow-patterns.json \
  --pattern-packs all \
  --o /tmp/dosai-dataflows.json \
  --print-sources-sinks
```

For the JSON schema and examples, see [Data-flow custom patterns](./dataflow-patterns.md). For built-in pack contents, see [Built-in data-flow pattern pack catalog](./pattern-packs.md).

Print stack-trace-style flow paths during local triage:

```bash
dotnet run --project ./Dosai/Dosai.csproj -- dataflows \
  --path ./src \
  --o /tmp/dosai-dataflows.json \
  --print
```

Example `--print` output:

```text
Dosai Data-flow Analysis
Summary: 1 flow, 1 source, 1 sink, 1 file analyzed, 1 weakness candidate
Output: /tmp/dosai-dataflows.json
Data-flow stack traces:
└─ DataFlow dfs1: cli → command (Medium)
   Summary: cli data reaches command sink Start.
   Argument[0]: command
   PURLs: pkg:nuget/System.Diagnostics.Process
   Stack (3 frames, 3 transitions):
     at Source/cli args [dfn1] in Program.cs:5:5
        code: args
        symbol: string[] args
     via VariableAssignment [dfe1] from dfn1 to dfn2 in Program.cs:6:13 label=command
     at Assignment command [dfn2] in Program.cs:6:13
        code: command = args[0]
     via SinkArgument [dfe3] from dfn2 to dfn3 in Program.cs:7:23 label=fileName targetPurl=pkg:nuget/System.Diagnostics.Process
     at Sink/command Start [dfn3] in Program.cs:7:9 [pkg:nuget/System.Diagnostics.Process]
        code: Process.Start(command)
        symbol: System.Diagnostics.Process.Start(string)
```

The stack trace is a presentation of `Slices[].NodeIds` and `Slices[].EdgeIds`; the JSON remains the canonical machine-readable artifact.

### Implementation flow

```text
load default patterns
  ├─ apply requested pattern packs
  ├─ merge user patterns
  ├─ build C# and VB compilations
  ├─ collect method summaries
  ├─ walk operations for sources, assignments, calls, sinks, returns
  ├─ reconstruct managed assembly IL data flow and summaries
  ├─ add frontend data-flow evidence for F#, R, and VC++
  ├─ derive slices from source traces to sink nodes
  ├─ validate graph-style edge endpoint consistency by construction
  └─ derive transparency facts and weakness candidates
```

```mermaid
flowchart TD
    Patterns[Patterns and packs] --> Walker[Operation walker]
    Source[Source nodes] --> Trace[Taint trace]
    Assign[Assignments and expressions] --> Trace
    Summary[Method summaries] --> Trace
    Trace --> Sink[Sink node]
    Sink --> Slice[Data-flow slice]
    Slice --> Weakness[Weakness candidate]
    Slice --> Reach[Package and dangerous API reachability]
```

### Algorithm and logic

The analyzer uses pattern objects with target, kind, match mode, category, description, taint kinds, sanitizer effects, and confidence. Pattern kinds include symbol, method, type, namespace, name, parameter, attribute, and code. Match modes include contains, exact, prefix, suffix, and regex. User pattern files are deserialized as `DataFlowPatternSet` and merged into the selected built-in pattern packs.

The C# and VB path is operation based. `DataFlowOperationWalker` seeds taint from matched parameters, attributes, request objects, CLI arguments, and source expressions. It propagates taint through local variables, field and property assignments, receiver-sensitive member keys, common expressions, passthrough calls, object creation, return values, and simple interprocedural summaries. Sanitizer patterns stop or suppress taint, and validator guards can suppress taint on validated branches while preserving the unvalidated branch. Slices contain node IDs, edge IDs, source and sink categories, PURLs, taint kinds, field paths, confidence, and sink argument metadata. A slice's `Confidence` is the lower of its source's and its sink's pattern confidence, and a `Low` on either end demotes the severity one rank (issue #167).

The method summary pass records parameter-to-return and parameter-to-sink relationships. These summaries allow calls to local helper methods to preserve taint without inlining the callee body every time. Assembly-only analysis performs a parallel IL pass over managed method bodies: it decodes opcodes and richer metadata signatures, follows branch, switch, fallthrough, and exception-region successors with a bounded worklist, summarizes callees, replays parameter-to-return and parameter-to-sink summaries at call sites, resolves metadata symbols for pattern matching, scopes application assemblies with `.deps.json`, applies external passthrough summaries, recovers local names from portable PDB scopes, pre-seeds compiler-generated async/iterator/display-class fields, matches emitted framework attributes, and maps IL offsets to source lines through portable PDB sequence points when available. Frontend analysis for F#, R, and VC++ adds conservative source-to-sink evidence for common script and native patterns.

The hot path is optimized for full source-tree CI runs. Pattern lists are pre-indexed by commonly queried kind, syntax text is cached and only materialized for code-like matches, duplicate edges are suppressed, and slice edge collection uses an outgoing-edge index instead of scanning every graph edge for every slice. The repository CI smoke test runs `dataflows --path ./Dosai` to catch regressions in this path.

### Output

The primary output is `DataFlowResult`. It contains `Nodes`, `Edges`, `Slices`, `EntryPoints`, `ExploitChains`, `AttackSurface`, `SanitizedFlows`, `PackageReachability`, `DangerousApiReachability`, `WeaknessCandidates`, `Patterns`, `MethodSummaries`, `Statistics`, and `Diagnostics`. `PackageReachability[].SourceLocations` is populated from matching PURL-bearing data-flow nodes and edges, with a sink/source fallback for pattern-provided slice PURLs. Locations are deduplicated, sorted, and limited to source files (`.cs`, `.csx`, `.vb`, `.fs`, `.fsx`, `.r`, `.rmd`, `.qmd`) to keep package occurrence evidence precise. In a built source tree the IL pass also reads the package assemblies under `bin/`: a slice whose every node lies in a dependency assembly has `Scope: dependency` and at most `low` severity, `Statistics.DependencySliceCount` counts those slices, and a package seen only from inside its own IL has `Low` data-flow reachability confidence, or `Medium` when calls from application code lead to the method with the flow, directly or through another package (see the [5.1.0 migration notes](migration-5.1.0.md)).

`AttackSurface[]` (schema 4.1.0) groups entry points by exposure (`anonymous-http` first, then `anonymous-rpc`, `anonymous`, `mcp`, `queue`, `cli`, `authenticated-http`, `authenticated-rpc`, `internal`) with the exploit chains, weakness candidates, CWEs, and sink categories linked to each. The same view appears in `report` Markdown and `agent-context`, and behind the `dosai.attack_surface` MCP tool. Within a group, entry points sort by high-severity weakness count, then total weaknesses, then exploit chains, all descending. Each group's rollup counts cover every entry point in it, while the `EntryPoints` rows are capped at 50; `EntryPointsTruncated` marks the difference.

Method inventory, call graph, and data-flow records carry shared source/binary evidence metadata. `MethodIdentity` links source signatures, assembly signatures, metadata tokens, package identity, and symbol names where known. `AnalysisEvidenceKind` distinguishes `SourceRoslynDirect`, `SourceRoslynSummary`, `SourceRoslynVirtualCandidate`, `SourceRoslynDelegateTarget`, `AssemblyReflection`, `AssemblyIlDirect`, `AssemblyIlSummary`, `AssemblyIlVirtualCandidate`, `AssemblyIlDelegateTarget`, `AssemblyIlGeneratedState`, `ExternalSummary`, `FrameworkModel`, `ReflectionHeuristic`, `LanguageFrontend`, `SourceUnresolved` (a call whose target is missing from the compilation, with an `Unresolved:<name>` target), and `SourceCandidate` (a call that did not bind cleanly but for which Roslyn named candidates: an argument the compilation cannot type, an ambiguity, an inaccessible member, or a `dynamic` call; the target is a narrowed candidate when all of them lie in one assembly, else `Candidates:<name>` or, for a `dynamic` receiver, `Dynamic:<name>` with no purl; source `roslyn-source-candidate`) facts so combined analysis can merge and prioritize evidence instead of treating source and binary outputs as unrelated modes.

### Strengths

`dataflows` is practical for CI and security triage. It handles missing references, legacy frameworks, route and CLI entry points, PURL enrichment, graph exports, sanitizer stop-flow, field-sensitive taint where receiver identity is available, assembly-only IL slicing, PDB local/source locations, async and closure captured fields, and basic interprocedural flow.

### Weaknesses and edge cases

This is not a full SSA or path-sensitive theorem prover. Complex aliasing, reflection, dynamic dispatch, deep collection modeling, and framework-specific lifecycle edges may require conservative approximations. Assembly-only analysis cannot recover source syntax that was not emitted to IL/PDB and therefore prefers semantic metadata patterns over source `Code` patterns. Sanitizers are pattern-driven, so custom validation logic may need project-specific patterns.

### Framework reference resolution (issue #74)

Web, worker-adjacent and desktop trees reference shared frameworks beyond the base
(`Microsoft.AspNetCore.App`, `Microsoft.WindowsDesktop.App`). Dosai detects them from the SDK
attribute, `<FrameworkReference>` items, `UseWindowsForms`/`UseWPF`, restore output
(project.assets.json) and `*.runtimeconfig.json`, and references the matching reference packs -
exact target-framework version preferred, the closest installed version used otherwise and
named in a diagnostic. Missing packs (for example WindowsDesktop on Linux/macOS) produce a
diagnostic, never a failure; the binding-failure diagnostic distinguishes pack problems (install
the SDK/runtime) from package problems (restore/build the tree). `--debug` prints every pack,
its version, and the duplicates it dropped. Implicit usings follow the SDKs' own lists (Web adds
nine namespaces, Worker four, Windows Forms two), plus the project's `<Using>` items and
MSBuild's generated `GlobalUsings.g.cs` when it is current.

## `crypto`

`crypto` detects cryptographic components and emits native Dosai JSON or combined CycloneDX-style CBOM JSON.

```bash
dotnet run --project ./Dosai/Dosai.csproj -- crypto \
  --path ./Dosai \
  --o /tmp/dosai-crypto.json \
  --format dosai
```

```bash
dotnet run --project ./Dosai/Dosai.csproj -- crypto \
  --path ./Dosai \
  --o /tmp/dosai-cbom.json \
  --format cyclonedx
```

```bash
dotnet run --project ./Dosai/Dosai.csproj -- crypto \
  --path ./Dosai \
  --o /tmp/dosai-cbom.json \
  --format cyclonedx \
  --graph-format graphml,gexf
```

`--graph-format` exports crypto data-flow sidecars in `mermaid`, `graphml`, and/or `gexf` format. Multiple formats can be comma-separated. With the command above, Dosai writes `/tmp/dosai-cbom-dataflows.graphml` and `/tmp/dosai-cbom-dataflows.gexf`. Use `--graph-out` with a single graph format for an explicit sidecar path.

`--crypto-dataflows` controls how much of the crypto data-flow graph rides along in the `dosai`-format output (it has no effect on `cyclonedx`, which never embeds the graph):

| Value | Behavior |
| --- | --- |
| `full` (default) | The whole `CryptoDataFlows` result, exactly as before the option existed. |
| `slices` | Keeps the slices and only the nodes and edges they reference, so every `dosai:crypto:dataFlowSliceIds` reference still resolves. `CryptoDataFlows.Statistics` is recomputed over the retained nodes and edges, and every other id list inside `CryptoDataFlows` (`PackageReachability`, `DangerousApiReachability`, weakness/exploit-chain node refs, `SanitizedFlows`) is pruned to the retained graph so no reference dangles. |
| `none` | Omits `CryptoDataFlows` entirely. The `DataFlowSliceIds` lists, the `dosai:crypto:dataFlowSliceIds` properties, and the statistics (including `CryptoDataFlowSliceCount`) are kept. |

The option applies to the JSON only. Crypto graph sidecars (`--graph-format`) always carry the full graph - they are written before the trim - so `none` plus `--graph-format` writes complete sidecars and a graph-less JSON instead of failing after doing all the work.

The graph is the bulk of the output on large trees: on the issue-#75 corpus a 47 MB `dosai` report is roughly 90% `CryptoDataFlows`, and past 2 GB the whole-document string the exporter used to build exceeded the .NET array limit and crashed with `OutOfMemoryException`. Both formats are now streamed straight to the output file. Large consumers that only read `Assets`, `Operations`, and `Materials` - such as cdxgen with `--include-crypto` - should pass `--crypto-dataflows none`; that keeps the file well under the ~512 MB string limit of Node's `readFileSync`/`JSON.parse` path and loses nothing those consumers read.

```bash
dotnet run --project ./Dosai/Dosai.csproj -- crypto \
  --path ./big-tree \
  --o /tmp/dosai-crypto.json \
  --format dosai \
  --crypto-dataflows none
```

## Reusing the methods and dataflows reports (`--methods-report`, `--dataflows-report`)

A caller that runs `methods`, `dataflows` and `crypto` on one tree (cdxgen's research profile does) pays for the same analysis twice: `crypto` builds the methods slice and then walks the data flows again with the crypto pack. Two options let it use the reports already written:

```bash
dosai methods   --path ./tree --o methods.json
dosai dataflows --path ./tree --o dataflows.json
dosai crypto    --path ./tree --o crypto.json --crypto-dataflows none \
  --methods-report methods.json --dataflows-report dataflows.json
```

- `--methods-report <file>` replaces building the methods slice. The report must parse, carry a schema version of the major this build writes, have been written by this exact build (`Metadata.AnalyzerBuild`, the informational version with its commit), and have been written for the same `--path` (`Metadata.InputFullPath`, the full path recorded when the report was written; reports from earlier builds lack both and are refused), and keep the sections crypto reads (`Methods`, `CallGraph`, `EntryPoints`, `Reachability`; a report written with `--sections` that keeps them is fine).
- `--dataflows-report <file>` replaces the second walk. The report must pass the same checks, record the `crypto` pack in `Patterns.PatternPacks` (the default `--pattern-packs all` does) with patterns that carry their `Pack`, and carry no custom (`--patterns`) sanitizer or passthrough, which could change the crypto flows; custom sources and sinks only add slices the view leaves out. Each slice and pattern in a data-flow report records its pack: `Slices[].Packs` lists the packs the slice needs (the packs of the patterns its nodes matched, leaving out every node a base pattern also matched; absent when the base patterns alone produce it) and `Patterns.*[].Pack` names the pack of each pattern (absent for the base set, `custom` for a `--patterns` file). The crypto view keeps the slices every matched node of which a base or crypto pattern matched (a crypto-only walk matches those nodes too), the nodes those slices use, the nodes a base or crypto pattern matched, what flows forward from a source a crypto-only walk seeds, and the edges between kept nodes, with the base and crypto patterns and the statistics recounted. Ids are the report's own, so `dataFlowSliceIds` on crypto evidence names the same slice in the report the caller holds. The derived lists of a data-flow result (weaknesses, package and dangerous-API reachability, exploit chains, attack surface) belong to the full pattern set and are left empty in the crypto view.

A report that fails a check is not used: `Diagnostics` carries a line starting `Methods report ... was not reused` or `Data-flow report ... was not reused` with the reason, and crypto builds the slice or walks the flows itself, so the output is the one a run without the option gives. A used report adds one line, `The methods slice was taken from the report ...` or `The crypto data flows were taken from the data-flow report ...`. Apart from those lines and the per-run timestamp, a run with a methods report is byte-identical to one without. A run with a data-flow report gives the same crypto evidence on the trees checked (assets, operations, materials, protocols, findings), but its embedded graph is a view of the report rather than a crypto-only walk: ids follow the report, and a sanitizer of another pack can stop a flow that a crypto-only walk keeps.

The reports do not record `--exclude`, `--dependency-flows`, `--restore-output` or `--restore`/`--build`, so the checks cannot compare them: pass `crypto` the same options the reports were written with, and do not reuse a report after the tree has changed.

On this repository's `Dosai` source tree `crypto` took 14.3 s from scratch and 5.2 s with both reports (a debug build; the report of a small tree is quick to build, so on trees where `methods` takes a few seconds alone the methods report saves less than the data-flow report does).

### Implementation flow

```text
source discovery
  ├─ build methods and callgraph for reachability context
  ├─ Roslyn operation scan for C# and VB crypto APIs
  ├─ text and frontend scan for F#, R, and VC++ crypto indicators
  ├─ classify algorithm, family, strength, and operation type
  ├─ detect hardcoded key/cert/IV/secret material with redaction and fingerprinting
  ├─ detect misuse rules such as MD5, SHA1, DES, ECB, TLS bypass, low PBKDF2
  ├─ associate findings with method IDs and entry points where possible
  ├─ run crypto-specific source-to-sink data-flow slicing
  ├─ attach data-flow slice IDs to matching materials, operations, and findings
  └─ export native JSON or combined CycloneDX CBOM evidence
```

```mermaid
flowchart LR
    Code[Code and assemblies] --> Inventory[Method and callgraph context]
    Code --> Scan[Crypto scan]
    Scan --> Assets[Crypto assets]
    Scan --> Ops[Operations]
    Scan --> Materials[Materials]
    Scan --> Findings[Findings]
    Inventory --> Reach[Reachability correlation]
    Code --> Flow[Crypto data-flow slices]
    Flow --> Materials
    Flow --> Ops
    Flow --> Findings
    Reach --> Findings
    Assets --> Export[Dosai JSON / combined CycloneDX]
    Findings --> Export
```

### Algorithm and logic

The analyzer classifies crypto symbols and source text into families such as hash, symmetric encryption, asymmetric encryption, MAC, KDF, RNG, certificate, TLS, and JWT signing. It assigns strength values such as weak, acceptable, strong, or unknown. Known weak or risky patterns create findings with rule IDs, severity, confidence, CWE, recommendation, source location, affected assets, affected operations, and material IDs.

Material detection looks for quoted base64-like, hex-like, PEM-like, key-like, secret-like, IV, nonce, token, and certificate values. Values are not emitted directly. Dosai emits redacted values and SHA-256 fingerprints.

Reachability is best effort. Dosai reuses method extraction, entry point discovery, and callgraph data. It resolves methods by stable ID, file/class/method keys, method-name fallback, and file-level entry point correlation. It also walks callgraph edges forward and uses bounded reverse proximity to catch helper and framework/lambda cases. Crypto analysis continues even if reachability fails.

### Output

Native JSON includes `CryptoDataFlows`, `Assets`, `Operations`, `Materials`, `Protocols`, `Findings`, `Statistics`, and `Diagnostics`. Matching source-to-sink slices are attached to crypto evidence using `DataFlowSliceIds`; findings also include `SourceMaterialIds` and `SinkOperationIds` when the correlation is available. CycloneDX output represents crypto assets, operations, materials, and protocols as components and findings as vulnerability-like entries with Dosai properties, keeping CBOM data and code-level evidence in one artifact. CBOM properties include `dosai:crypto:dataFlowSliceIds`, `dosai:crypto:sourceMaterialIds`, and `dosai:crypto:sinkOperationIds`; component dependencies link crypto operations to source materials when data-flow slices establish that relationship.

### Strengths

`crypto` gives code-level CBOM evidence that package scanners cannot infer from dependency metadata alone. It can show actual algorithm use, source locations, hardcoded material fingerprints, weak crypto findings, and reachability from known entry points.

### Weaknesses and edge cases

Some crypto decisions are data-dependent and cannot be proven from syntax alone. Reflection, generated code, configuration-driven algorithms, native wrapper libraries, and external key stores can hide relevant evidence. The CBOM export is intentionally evidence-oriented and may need downstream normalization for strict organizational CBOM profiles.

## `agent-context`

`agent-context` runs data-flow analysis and emits compact context for AI agents or review automation.

```bash
dotnet run --project ./Dosai/Dosai.csproj -- agent-context \
  --path ./Dosai \
  --o /tmp/dosai-agent-context.json \
  --pattern-packs all
```

### Implementation flow

```text
DataFlowAnalyzer.Analyze
  └─ TransparencyBuilder.BuildAgentContext
      ├─ summary
      ├─ entry points
      ├─ high-risk weaknesses
      ├─ high-risk slices
      ├─ reachable packages
      ├─ relevant files
      └─ suggested next commands
```

### Algorithm and logic

The command builds a full `DataFlowResult`, then condenses it through `TransparencyBuilder`. It keeps review-oriented facts rather than full graph detail. This is intended for agents that need a compact representation before choosing where to inspect code.

### Strengths

The output is small enough for automated triage and can point reviewers toward relevant files, entry points, and high-risk flows.

### Weaknesses and edge cases

This command intentionally drops detail. Use `dataflows` when exact node and edge paths matter.

## `report`

`report` converts data-flow JSON into a Markdown report.

```bash
dotnet run --project ./Dosai/Dosai.csproj -- report \
  --input /tmp/dosai-dataflows.json \
  --o /tmp/dosai-report.md
```

### Implementation flow

```text
DataFlowResult JSON -> TransparencyBuilder.ToMarkdownReport -> Markdown file
```

### Algorithm and logic

The command deserializes `DataFlowResult` with enum support and renders a deterministic Markdown summary. It focuses on counts, entry points, weakness candidates, package reachability, and notable slices.

### Strengths

The report is easy to attach to CI runs, pull requests, or manual review tickets.

### Weaknesses and edge cases

Markdown is a presentation artifact. It should not be treated as the canonical machine-readable record. Keep the original JSON for automation.

## `diff`

`diff` compares two data-flow JSON files. It is a Dosai data-flow diff, not a generic JSON patch/diff tool.

```bash
dotnet run --project ./Dosai/Dosai.csproj -- diff \
  --old /tmp/old-dataflows.json \
  --new /tmp/new-dataflows.json \
  --o /tmp/dosai-diff.json
```

### Implementation flow

```text
old DataFlowResult + new DataFlowResult -> TransparencyBuilder.DiffJson -> diff JSON
```

### Algorithm and logic

The command deserializes two `DataFlowResult` objects and computes a deterministic JSON diff using transparency-layer comparison logic. It is designed for CI trend checks and review of analysis changes between commits.

Because it deserializes typed Dosai data-flow output before comparing, it normalizes away JSON object property ordering and ignores unknown added properties. Slice ordering is ignored by converting slices to keyed sets; slice identity uses `SourceCategory`, `SinkCategory`, and `SinkArgument` and is severity-aware (schema 4.1.0).

Since schema 4.1.0 the diff also compares beyond slices, with keyed per-section deltas:

- `AddedSlices` / `RemovedSlices` (severity-aware),
- `AddedEntryPoints` / `RemovedEntryPoints` (kind + verb + route + target method),
- `AddedWeaknesses` / `RemovedWeaknesses` (kind + CWE + locations + severity),
- `AddedPackages` / `RemovedPackages` (purls),
- `RiskDelta`, a single CI-decidable summary: `NewHighSeveritySlices`, `NewMediumSeveritySlices`, `NewLowSeveritySlices`, `NewAnonymousEndpoints`, `NewWeaknessKinds`, `NewlyReachablePackages`.

It does not produce a generic tree edit script and does not compare arbitrary node, edge, metadata, or property additions/removals.

### Strengths

`diff` helps separate new data-flow classes from existing backlog without the noise produced by raw JSON array ordering or formatting changes.

### Weaknesses and edge cases

Stable diffs depend on stable source/sink categorization and sink argument labels. Large heuristic changes can still produce noisy diffs because the tool is comparing Dosai analysis facts, not raw JSON text.

## `query`

`query` filters Dosai JSON with compact collection filters.

```bash
dotnet run --project ./Dosai/Dosai.csproj -- query \
  --input /tmp/dosai-dataflows.json \
  --query 'slices[sinkCategory=sql]' \
  --o /tmp/sql-slices.json
```

Crypto output can be queried with the same engine:

```bash
dotnet run --project ./Dosai/Dosai.csproj -- query \
  --input /tmp/dosai-crypto.json \
  --query 'findings[ruleId~=MD5]' \
  --o /tmp/md5-findings.json
```

### Query grammar

```text
collection
collection[property=value]
collection[property~=substring]
collection[property!=value]
collection[number>=10]
collection[a=b && c~=d]
```

Collection aliases include `nodes`, `edges`, `slices`, `weaknesses`, `entrypoints`, `packages`, `dangerous`, `summaries`, `assets`, `operations`, `materials`, `protocols`, and `findings`.

For a complete operator, alias, and example reference, see [Dosai query language](./query-language.md).

### Algorithm and logic

`DosaiQueryEngine` parses the collection name and optional bracketed filters. It resolves case-insensitive JSON property paths, supports nested paths with dot notation, compares arrays by checking whether any element matches, and supports string and numeric comparisons. The result is a JSON array of matching elements.

### Strengths

The engine is small, dependency-free, and useful in shell scripts or CI jobs.

### Weaknesses and edge cases

The query language is intentionally compact. It does not support arbitrary JSONPath, grouping, sorting, joins, or computed expressions.

## `mcp`

`mcp` runs a line-delimited JSON-RPC server over stdin and stdout. It exposes Dosai commands as tools for local agents.

```bash
printf '{"jsonrpc":"2.0","id":1,"method":"tools/list"}\n' | \
  dotnet run --project ./Dosai/Dosai.csproj -- mcp --path ./Dosai
```

Call a tool:

```bash
printf '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"dosai.crypto","arguments":{"format":"cyclonedx"}}}\n' | \
  dotnet run --project ./Dosai/Dosai.csproj -- mcp --path ./Dosai
```

### Path confinement

Tool output carries source-derived text (code snippets, endpoints, raw URLs), so the server is a
read-capable channel into every directory it can access. When the server is exposed to external
MCP clients, confine it:

```bash
dotnet run --project ./Dosai/Dosai.csproj -- mcp --mcp-root /workspace/app --path /workspace/app
```

With `--mcp-root` set, every `path` (and `dosai.query`'s `input`) must resolve under that
directory or the tool call fails. See THREAT_MODEL.md for the full exposure model.

### Implementation flow

```mermaid
sequenceDiagram
    participant Agent
    participant MCP as Dosai mcp
    participant Analyzer as Analyzer APIs
    Agent->>MCP: initialize or tools/list
    MCP-->>Agent: server info or tool schema
    Agent->>MCP: tools/call with name and arguments
    MCP->>Analyzer: run Dosai API
    Analyzer-->>MCP: result object
    MCP-->>Agent: JSON-RPC response with text JSON
```

### Tools

```text
dosai.methods          -> Dosai.GetMethods
dosai.dataflows        -> DataFlowAnalyzer.Analyze
dosai.crypto           -> CryptoAnalyzer.GetCryptoAnalysis
dosai.agent_context    -> TransparencyBuilder.BuildAgentContext
dosai.services         -> FrameworkRegistry services/AI inventory payload
dosai.ai_components    -> AI component inventory payload
dosai.query            -> DosaiQueryEngine.QueryJson
dosai.exploit_chains   -> DataFlowAnalyzer.Analyze(...).ExploitChains
dosai.attack_surface   -> DataFlowAnalyzer.Analyze(...).AttackSurface
dosai.reachability     -> MethodsSlice reachability facts (optional nodeId argument)
```

### Algorithm and logic

The server reads one JSON-RPC request per line. It supports `initialize`, `tools/list`, and `tools/call`. Tool arguments can override the default `--path`, pattern file, pattern packs, query input, query expression, and crypto format. Results are serialized as MCP-style text content containing JSON.

For recommended agent loops, MCP tool examples, and prompt-size guidance, see [AI-agent and automation workflows](./agent-workflows.md).

### Strengths

`mcp` lets local agents call Dosai without shelling out for every subcommand. It also provides a stable tool list and schema surface.

### Weaknesses and edge cases

The server is intentionally simple. It is line-oriented, synchronous, and designed for local stdio use. It is not an authenticated network service and should not be exposed directly on a network boundary.

## Choosing the right command

```text
Need inventory or callgraph?                 methods
Need source-to-sink paths?                   dataflows
Need crypto or CBOM evidence?                crypto
Need compact AI-agent context?               agent-context
Need Markdown for humans?                    report
Need compare two analysis runs?              diff
Need filter JSON in scripts?                 query
Need agent tool access over stdio?           mcp
```

## Recommended CI sequence

```bash
dotnet test ./Dosai.sln

dotnet run --project ./Dosai -- methods \
  --path ./src \
  --o /tmp/dosai-methods.json \
  --callgraph-format graphml \
  --callgraph-out /tmp/dosai-callgraph.graphml

dotnet run --project ./Dosai -- dataflows \
  --path ./src \
  --o /tmp/dosai-dataflows.json \
  --graph-format gexf \
  --graph-out /tmp/dosai-dataflows.gexf

dotnet run --project ./Dosai -- crypto \
  --path ./src \
  --o /tmp/dosai-cbom.json \
  --format cyclonedx
```

This sequence validates compilation, method inventory, graph export integrity, data-flow analysis, and CBOM generation. CI smoke scripts should additionally validate graph edge endpoints and any project-specific slice-count expectations directly against the JSON output.

## Report schemas (issue #135)

The `methods` and `dataflows` reports have JSON Schema files checked in under `schema/`:
`dosai-methods-5.2.0.schema.json` and `dosai-dataflows-5.2.0.schema.json` (draft 2020-12),
also attached to every GitHub release. A consumer such as dep-scan can validate a report
before reading it and test its adapter against the schema instead of recorded samples:

```python
import jsonschema
schema = jsonschema.validators.validator_for(json.load(open("dosai-methods-5.2.0.schema.json")))
schema.validate(json.load(open("methods.json")))
```

The schemas are generated from the report types with the same serializer settings the writers
use, so nullability, optional properties and the enum values are what the reports actually
contain; `Metadata.SchemaVersion` is constrained to major 5, and the closed string sets Dosai
controls (`EvidenceKind`, `Exposure`, `TrustZone`, severity, scope) are enums. Regenerate the
files after changing a report type with the maintainer `schema` command, and the test suite
fails until the checked-in copy matches:

```shell
dotnet run --project ./Dosai -- schema --report methods --o schema/dosai-methods-5.2.0.schema.json
dotnet run --project ./Dosai -- schema --report dataflows --o schema/dosai-dataflows-5.2.0.schema.json
```

The schemas describe the reports; the reports do not reference them (no `$schema` property is
written into the JSON, and adding one would change every output byte).
