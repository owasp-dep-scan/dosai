# Supply-chain PURL Enrichment

Dosai now enriches source, call graph, and data-flow records with NuGet Package URL (PURL) metadata where it can infer package identity.

## NuGet PURL format

Dosai emits NuGet PURLs according to the package-url NuGet type rules:

```text
pkg:nuget/<PackageName>@<Version>
```

Example:

```text
pkg:nuget/EnterpriseLibrary.Common@6.0.1304
```

NuGet has no namespace component. Package names are case-preserving and generally case-insensitive in ecosystem tooling; Dosai preserves the package casing from lock/deps files.

## Data sources

`PackageUrlResolver` reads sources in order of trust:

1. `packages.lock.json` (NuGet lock file, schema 4.1.0)
2. `paket.lock` (Paket lock file, schema 4.1.0)
3. `packages.config` (legacy packages config, schema 4.1.0)
4. `project.assets.json` (restore output)
5. `*.deps.json` (build output)
6. direct `.csproj` `<PackageReference>` entries (schema 4.1.0), and `<Reference>` hint paths into a `packages.config` repository folder (`packages/Newtonsoft.Json.13.0.3/lib/...`), which name their package and version exactly

Lock files are reproducible, so they outrank everything else. Restore and build output contain package libraries plus compile/runtime assets, and the lock, config and project-file sources let unrestored trees, source-only checkouts, and CI caches that skip restore still resolve packages. Direct `<PackageReference>` parsing is the lowest-confidence source because floating versions and Directory.Build.props indirection are invisible to it. Files of one kind are read in path order, so the result never depends on the file system's enumeration order.

### One version per project

Every source belongs to a project: the project its restore output names (`project.restore.projectPath`, which also covers artifacts layouts that move `obj/` out of the project, and their `bin/<project>/` build output beside it), otherwise the nearest directory at or above the source that holds a `.csproj`, `.vbproj` or `.fsproj`. A `paket.lock`, and any source outside every project, applies to the whole tree. A record with a file - a method, call site, `using` directive, member, call-graph edge or data-flow node - resolves against its own project's packages first, at every resolution step, so two projects that restore two versions of one package each report their own version (issue #72). Records without a project of their own, and call-graph nodes, which are shared by every project that calls them, carry the tree-wide answer: the first source read. A project whose package closure is known - it has restore output (`project.assets.json`, `*.deps.json`), a `packages.lock.json` or a `packages.config` - never falls through to the tree-wide answer: a package missing from that closure is not one the project uses, and taking another project's would give a framework call the purl of an old package of the same assembly name (issue #82: `Microsoft.AspNetCore.Http.Abstractions` 2.1.1, or `System.Runtime` 4.3.1, restored by a sibling library). Such a record resolves in its project alone and then takes the versionless `System.*` fallback, the same answer the project gets scanned on its own. A project with only `<PackageReference>` items lists its direct references, not its closure, so it keeps the tree-wide fallback. An assembly a closed project references by file - a `<Reference>` with a `<HintPath>`, or a path as the item, outside a `packages.config` repository folder: a checked-in or vendored DLL - is not in any closure either, so its name keeps the tree-wide fallback in that project, and a diagnostic names each such reference and the purl it took, whose version comes from another project rather than from the file. A `<Reference>` with no file (`System.Net.Http` in a legacy project), or one into the .NET Framework reference assemblies, is the framework's and keeps the closure rule. A call-graph node whose every call site sits in such a project, and whose sites agree, carries their answer instead of the tree-wide one. Call-graph edges sit at one call site and resolve both endpoints in that site's project, so `PackageReachability` lists one entry per version, each with only its own project's locations.

Both reports (`methods` and `dataflows`) say where versions split, in `Diagnostics`:

```text
Package Moq resolves to 2 versions across projects: 4.15.1 (ProjA), 4.18.0 (ProjB). Each project's records carry its own version; records outside those projects carry 4.15.1, and so does a call-graph node shared by them, unless every call site of the node sits in a project with a known package closure and those sites agree (the node then carries their answer).
```

When two sources of the same project disagree on a version, the resolver keeps the most-trusted answer for that project and records the disagreement:

```text
PURL version ambiguity for Moq in ProjB: csproj says 4.17.6; keeping 4.18.0 from project.assets.json.
```

The resolver's `ResolutionFacts` (a library API, not part of either report) lists every fact it read: name, version, purl, source kind, confidence, and the project it belongs to.

### Restore output as a source of reference assemblies

`project.assets.json` does double duty for unbuilt trees. Beyond purl facts, `packageFolders` plus each target's `compile` entries name the same package DLLs the compiler would reference, inside the NuGet packages cache. `NuGetRestoreCache` resolves those paths and every metadata-reference builder adds them, so a restored checkout without `bin/` output still gets full Roslyn binding: call edges keep `SourceRoslynDirect` evidence, and package reachability stays at `ExternalCallGraphNode`/High instead of collapsing to the dependency-only fallback. Cache assemblies load from bytes (`MetadataReference.CreateFromImage`), so nothing in the shared packages folder is locked for the process lifetime. Trees without restore output can opt into `--restore` (or `--build`), which runs the corresponding `dotnet` command before analysis; see `docs/commands.md`.

The restore output of a scan is the `project.assets.json` files under `--path`, plus the ones the caller names with `--restore-output <file>` for projects whose build writes them elsewhere (the artifacts output layout, a redirected obj folder). A named file counts for the project it records in `project.restore.projectPath`, which must be a project of the scanned tree, so its packages, versions and purls belong to that project like those of a file in `obj/`.

When neither build output nor cache assemblies are available, call sites that fail to bind are recorded with `SourceUnresolved` evidence instead of silently disappearing. A package purl is attributed only when the receiver's own qualification states the namespace (`Newtonsoft.Json.JsonConvert.SerializeObject`); namespaces are never guessed from the file's `using` directives, because attributing an unresolved call to whatever package the file imports would fabricate reachability for innocent packages. Affected packages get a `ConfidenceReasons` entry explaining that semantic binding was unavailable, and `Diagnostics` names how many call sites failed to bind and what the restore output resolved.

```mermaid
flowchart LR
    Assets[project.assets.json] --> Resolver[PackageUrlResolver]
    Deps[*.deps.json] --> Resolver
    Locks[packages.lock.json / paket.lock] --> Resolver
    Config[packages.config] --> Resolver
    Csproj[csproj PackageReference] --> Resolver
    Resolver --> AssemblyMap[assembly -> purl]
    Resolver --> PackageMap[package -> purl]
    Resolver --> NamespacePrefix[namespace prefix -> purl]
    Resolver --> Facts[ResolutionFacts + version diagnostics]
```

## Resolution order

Given an assembly/module/symbol/type, Dosai tries, in the record's own project first and then across the tree (the tree step is skipped for a project whose package closure is known; see above):

1. assembly name, e.g. `Microsoft.Data.SqlClient` from `Microsoft.Data.SqlClient, Version=5.2.0.0, ...`, matched against the assemblies packages ship, then against package names
2. module/DLL name, e.g. `Microsoft.Data.SqlClient.dll` (only an assembly file extension is dropped; `Castle.Core` stays `Castle.Core`)
3. the longest package (or packaged assembly) name that the symbol, else the type name, else the namespace equals or continues with a dot: `Serilog.Sinks.Console.ConsoleSink` belongs to `Serilog.Sinks.Console`, not `Serilog`
4. best-effort framework symbol fallback for common `System.*` APIs

The first three steps consult the package tables by name alone, so they answer even when the record's code is not the package's. A record whose bound assembly is one the compilation did not keep from the tree (the framework references, not build output or the restore cache) keeps only two answers: the restore output's own assembly evidence of step 1, when a package of the record's project really ships that assembly for the target, and the versionless fallback of step 4. The package-name fallback of steps 1 and 2 and the qualified-name match of step 3 are closed to it. A `System.Net.Http` 4.3.0 reference beside a net11.0 app contributes no code (restore lists `_._` placeholders for the target), and its `HttpClient` calls carry `pkg:nuget/System.Net.Http` rather than the referenced version; the same rule keeps a forwarding package's purl off a call that bound to the framework assembly the package forwards to. The restore output's evidence counts only when its asset would have won the binding. The compiler takes the higher assembly version of a name offered twice, so a package asset whose assembly version is lower than the bound one loses: `System.Net.Http` 4.3.0 lists a 4.1.1.0 asset, which loses to the 8.0.0.0 copy of net8.0 and the 4.2.0.0 copy of net48, and the transitive packages of `NETStandard.Library` 1.6.1 lose the same way. An asset of the same or a higher version supplies the bound assembly, so `System.Text.Json` 8.0.3 on net8.0 keeps its versioned purl. The asset's version is read from the file in the package folder (or from the `assemblyVersion` of a `*.deps.json` entry). When the file is not on the machine that scans, as in a tree restored in a container or on a CI worker whose `packageFolders` entry names another machine's cache, the answer does not change with the cache: the target framework's own list decides. A reference pack carries `data/PackageOverrides.txt` (`PackageId|Version` per line), the package versions the SDK drops because the framework supplies them. A package listed at its version or higher (System.Net.Http 4.3.0 on net11.0, where the list names 4.3.4) is superseded and its asset loses; a package the list does not cover (System.Text.Json 99.0.0 beside a list that stops at 11.0.0) stays the evidence. The lists of every shared framework the project uses are asked, not only Microsoft.NETCore.App's: the project's `frameworkReferences` in `project.assets.json` (which restore writes for the SDK-implied ones too) add the `Microsoft.AspNetCore.App.Ref` list for a Web project and the `Microsoft.WindowsDesktop.App.Ref` list for a Windows Forms or WPF one, and a package any of them lists at its version or higher is superseded. `Microsoft.Extensions.Logging.Abstractions` 8.0.2 in a net9.0 Web project is superseded by the ASP.NET Core pack's 9.0.0 even though the Microsoft.NETCore.App list does not name it, so a tree restored on another machine answers as it does with the local cache. Each list is read from the highest installed pack of the target's major version, or, when that major has no pack of that framework on the scanning machine, from the nearest installed major (a higher one before a lower one), so a net8.0 tree scanned on a host with only the .NET 9 to 11 packs gets the same answer on every such host. The answer depends on the host only where a framework has no installed pack of any major: that framework's list is then skipped (a Web project on a machine with no ASP.NET Core pack is judged by the Microsoft.NETCore.App list alone), and a target with no list to ask at all (a .NET Framework or .NET Standard target, or a machine with no Microsoft.NETCore.App.Ref pack) does not credit the package, because nothing shows its asset beat the bound copy. A record whose bound version is unknown is judged the same way. Only the target that the project's representative target framework selects contributes assets, so in a `net11.0;net48` project the net48 assets never answer for the net11.0 binding; the targets key and the project's framework name are matched in their long and short forms (`.NETCoreApp,Version=v3.1` and `netcoreapp3.1`) and without a platform version (`net8.0-windows` and `net8.0-windows7.0`). Whether a record bound the tree's copy or the framework's is decided by name and assembly version: the compilations keep one copy of each name per target family, and a record counts as tree-bound only when the version it bound is the version one of those copies has, so a package copy that one family kept (System.Memory 4.0.1.2 for net48) does not make another family's calls into the framework's System.Memory 8.0.0.0 tree-bound. The copies are keyed by the family too: a record is judged against the references of the family its file compiles in, so a netstandard2.0 library's restored System.Text.Json of the same version as the net11.0 framework copy does not make a net11.0 project's framework-bound call tree-bound. `dataflows` takes the same decision for its source nodes and its assembly-level nodes. An assembly-level node names the assembly its callee was compiled against, but the version it binds is that of the reference the compilations kept for the name, so a dependency's old AssemblyRef (System.Net.Http 4.1.1.0 in a netstandard1.6 package) never lets the restored 4.1.1.0 asset win over the framework copy. A project that restores a package whose assembly the framework also provides keeps its own version on the records that bind through the framework copy, which is the union-binding contract above and what `VersionDiagnostics` and the union-binding diagnostic disclose.

Matching is by whole names only. A package's last name segment is not an alias for it: `System.Console` code is not `Serilog.Sinks.Console`'s, and `Azure.*` SDK code is not `Microsoft.Data.SqlClient.Extensions.Azure`'s. Restore placeholders such as `_._` are not assemblies.

An assembly file that sits under a package repository folder takes that folder's package and version when the restore tables of its project name none (issue #160): a `packages/<id>.<version>/` folder of a `packages.config` restore, a `packages/<lowercased id>/<version>/` pair of a restore into that folder, or a folder that a `project.assets.json` `packageFolders` entry declares. A package's own tools, which no table lists, carry its purl, and `methods` scopes them as the package's dependency instead of the application's own code, also when a project of the tree builds an assembly of the same simple name. A real call into the package's `lib` assembly keeps its binding and its purl.

Resolution is best-effort. Missing PURLs do not fail analysis.

The `System.*` fallback is intentionally versionless because framework APIs often come from the target framework or shared framework rather than a restored NuGet package. Examples include:

| Symbol prefix                         | Emitted PURL                                        |
| ------------------------------------- | --------------------------------------------------- |
| `System.Diagnostics.Process`          | `pkg:nuget/System.Diagnostics.Process`              |
| `System.IO.File`, `Directory`, `Path` | `pkg:nuget/System.IO.FileSystem`                    |
| `System.Net.Http`                     | `pkg:nuget/System.Net.Http`                         |
| `System.Text.Json`                    | `pkg:nuget/System.Text.Json`                        |
| `System.Security.Cryptography`        | `pkg:nuget/System.Security.Cryptography.Algorithms` |
| `System.Type`, `System.String`        | `pkg:nuget/System.Runtime`                          |

Package metadata from `project.assets.json` or `*.deps.json` still takes precedence when a concrete restored package is known.

## Where PURLs appear

### Default `methods` JSON

- `Methods[].Purl`
- `MethodCalls[].Purl`
- `Dependencies[].Purl`
- `AssemblyInformation[].Purl`
- `Properties[].Purl`
- `Fields[].Purl`
- `Events[].Purl`
- `Constructors[].Purl`
- `SourceAssemblyMapping[].Purl`

### Call graph

- `CallGraph.Nodes[].Purl`
- `CallGraph.Edges[].SourcePurl`
- `CallGraph.Edges[].TargetPurl`

### Data flows

- `Nodes[].Purl`
- `Edges[].SourcePurl`
- `Edges[].TargetPurl`
- `Slices[].SourcePurl`
- `Slices[].SinkPurl`
- `Slices[].Purls[]`

### Graph exports

GraphML/GEXF exports include PURL node/edge attributes for both call graphs and data-flow graphs.

### Reachable package occurrence locations

`methods` and `dataflows` also emit `PackageReachability[]` facts. Each fact can include `SourceLocations[]` entries that help SBOM and vulnerability tools correlate a reachable PURL to concrete source evidence:

```json
{
  "Purl": "pkg:nuget/System.Diagnostics.Process",
  "Reachable": true,
  "ReachabilityKind": "CallGraphEdge",
  "SourceLocations": [
    {
      "Path": "src/Program.cs",
      "FileName": "Program.cs",
      "LineNumber": 10,
      "ColumnNumber": 9,
      "Kind": "CallGraphEdge"
    }
  ]
}
```

Dosai only emits source-file locations for package reachability occurrences (`.cs`, `.csx`, `.vb`, `.fs`, `.fsx`, `.r`, `.rmd`, `.qmd`). Assembly-only fallback paths such as `Package.dll` are suppressed because they are usually poor occurrence evidence for source-oriented SBOMs. For `methods`, dependency/import records with `Dependencies[].Purl` produce low-confidence `Dependency` reachability facts when no stronger call graph evidence is available, covering C#/VB imports, F# `open`, and R `library`/`require` usage. For data-flow slices, locations are attached only when the node or edge carries the same PURL, with a source/sink fallback for pattern-provided PURLs. This keeps unrelated source nodes in the same slice from being reported as occurrences of a dependency package.

### Printed data-flow traces

When `dataflows --print` is used, PURLs are included inline on stack-trace-style frames and transitions, for example:

```text
via SinkArgument [dfe3] from dfn2 to dfn3 in Program.cs:7:23 label=fileName targetPurl=pkg:nuget/System.Diagnostics.Process
at Sink/command Start [dfn3] in Program.cs:7:9 [pkg:nuget/System.Diagnostics.Process]
```

## Pattern-provided PURLs

Custom data-flow source/sink patterns can specify `purl` directly:

```json
{
  "sources": [
    {
      "kind": "Method",
      "pattern": "Input.Get",
      "category": "custom-source",
      "purl": "pkg:nuget/Input.Package@1.0.0"
    }
  ],
  "sinks": [
    {
      "kind": "Method",
      "pattern": "Dangerous.Exec",
      "category": "custom-sink",
      "purl": "pkg:nuget/Dangerous.Package@2.0.0"
    }
  ]
}
```

Pattern-provided PURLs take precedence over resolver-derived PURLs for matching source/sink nodes.

## Analyst use cases

1. **Vulnerable package reachability**
   - Filter data-flow slices where `Slices[].Purls[]` contains a vulnerable package PURL.

2. **External attack surface to dependency sink**
   - Join `ApiEndpoints` with data-flow sources in the same file/method.
   - Inspect slices whose sink PURL maps to an affected NuGet package.

3. **Supply-chain blast-radius triage**
   - Use call graph `TargetPurl` to find direct call edges into a package.
   - Use data-flow `SinkPurl` to prioritize calls reached by untrusted input.

## ASCII data model

```text
project.assets.json / *.deps.json        (restore/build output)
packages.lock.json / paket.lock          (lock files)
packages.config / csproj references      (fallbacks)
        │
        ▼
  PackageUrlResolver
        │
        ├── Methods[].Purl
        ├── MethodCalls[].Purl
        ├── CallGraph.Nodes[].Purl
        ├── CallGraph.Edges[].TargetPurl
        ├── DataFlow.Slices[].Purls[]
        └── Diagnostics: versions split across projects, sources disagreeing in one
```

## Limitations

- Dependencies that appear in none of the readable sources (for example transitives in an unrestored tree with no lock file) may not resolve.
- Multiple packages can expose the same namespace prefix; Dosai chooses the longest prefix and the first source read. Version splits across projects and disagreements inside one project are reported as diagnostics.
- A call-graph node is shared by every project that calls it, so it carries one version (the tree-wide answer) even when projects restore different ones; the edges into it carry each call site's own version. Only a node whose call sites all sit in projects with a known closure and agree carries their answer instead.
- Runtime binding redirects and assembly unification are not modeled.
- PURL enrichment is not a vulnerability verdict; it is correlation metadata.
