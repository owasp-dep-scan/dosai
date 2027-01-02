# Dosai Compiler Engineering Notes

This document describes the Roslyn-based implementation details behind the call graph, data-flow, endpoint, crypto, reachability, and PURL analysis in Dosai. It is written for compiler engineers and maintainers who need to evolve Dosai's analysis pipeline.

## Architecture overview

```mermaid
flowchart TD
    CLI[System.CommandLine CLI] --> Methods[methods command]
    CLI --> Dataflows[dataflows command]
    CLI --> Crypto[crypto command]
    Methods --> Reflection[Assembly reflection]
    Methods --> Source[Roslyn source extraction]
    Methods --> Endpoints[Framework providers + endpoint extraction]
    Source --> Calls[Operation-based call capture]
    Calls --> CallGraph[Stable call graph]
    Dataflows --> Patterns[Default + user patterns]
    Dataflows --> DFRoslyn[Roslyn operation walker]
    DFRoslyn --> DFGraph[Data-flow graph]
    Crypto --> CryptoAnalyzer[Crypto assets, misuse, CBOM]
    CryptoAnalyzer --> CBOM[CycloneDX-style CBOM]
    CryptoAnalyzer --> DFGraph
    CallGraph --> Reach[ReachabilityAnalyzer<br/>entry-point facts, dead code]
    Reach --> Exploit[Exploit chains + attack surface]
    Endpoints --> SecFind[SecurityAnalyzer<br/>endpoint/MCP/config findings]
    PURL[PackageUrlResolver] --> Methods
    PURL --> CallGraph
    PURL --> DFGraph
    DFGraph --> Transparency[TransparencyBuilder]
    Transparency --> Weakness[Weakness candidates]
    Transparency --> Agent[Agent context/report/diff]
    CallGraph --> Exporters[Mermaid / GraphML / GEXF]
    DFGraph --> Exporters
```

## Transparency layer

`TransparencyBuilder` derives higher-level review facts from lower-level compiler artifacts:

- `EntryPoint` records from API endpoints and CLI sources, including the compiler-synthesized `<Main>$` of top-level-statement programs.
- `PackageReachability` facts from graph/data-flow PURLs.
- `DangerousApiReachability` facts from sink nodes, with entry-point ids attached by exploit chains.
- `WeaknessCandidate` records from source-to-sink slices, each with a severity.
- `ExploitChain` records linking an entry point through the call graph to a slice and sink, with a derived exposure class.
- `AttackSurface` groups of entry points by exposure with linked chains and weaknesses.
- `SanitizedFlow` records of flows suppressed by sanitizers or validator guards (negative evidence).
- `AgentContext` bundles for AI agents, including a bounded attack-surface view.

This layer intentionally remains deterministic. It does not query vulnerability databases and does not make exploitability claims. It converts semantic evidence into structured facts. Suppressions (`--suppress`) are applied here, with AND semantics per entry and `expires` resurfacing, so reportable findings reflect the post-suppression set.

```text
Roslyn operations -> nodes/edges/slices -> transparency facts -> reports/agent context/diff
```

## Tree framework references and global usings (issue #74)

`FrameworkReferences.ForTree(path)` (used by methods, dataflows and crypto) layers the analyzed
tree's own reference packs on the process-wide set: `TreeFrameworks.Detect` reads the SDK
attribute, explicit `<FrameworkReference>` items (in project files and everything they
`<Import>`, and in every Directory.Build.props/targets and its imports), `UseWindowsForms`/`UseWPF`
(resolved across the MSBuild evaluation order, so a value set only in an imported file counts),
project.assets.json's `frameworkReferences` - which restore writes under `project` (a root-level
`frameworks` is read as a fallback for older files) - and `*.runtimeconfig.json`, and each named
framework
resolves to `packs/<Name>.Ref/<version>/ref/<tfm>` or the NuGet cache copy (gathered together,
so a target-matched pack that only restore downloaded wins over an installed pack of another
major), or, when no pack of any major exists, the installed shared framework. The version is the
exact target major, else the nearest major above, else the nearest below, then the highest patch
with releases over prereleases; a non-exact major always names the version used. The base pack is
resolved for every tree with a detectable modern target, not only trees that declare a second
shared framework (issue #127): the root-wide representative target decides the
Microsoft.NETCore.App major, so a plain net9.0 tree on a machine with only 8.x and 10.x packs
binds against the 10.x base, a consistent pair, rather than the newest shared runtime, and every
command's report carries a diagnostic naming the base used. A base pack of Dosai's own major is
never added, since the process-wide set is of that major already.
Exactly one reference per assembly simple
name survives: the pack that matches the analyzed target claims shared names (this is what keeps
.NET 11's nine `Microsoft.Extensions.*` assemblies from colliding with an ASP.NET Core 8/9/10
pack), and every dropped duplicate is reported. The base pack claims its names first, then the
tree's other packs sorted by name, and the process-wide set fills the rest.
A base reference pack owns the corlib: the
process-wide fallback then skips its `System.Private.*` companions, because a second
`System.Private.CoreLib` of another major makes Roslyn report CS0518 for every predefined type.
Missing packs degrade to diagnostics, never failures, and the reference resolution is cached per
scan root so it is deterministic across the run. In tests, `FrameworkReferences.OverrideForTesting`
replaces the whole answer, the tree's packs included.

A net4x tree reads the .NET Framework reference assemblies from the NuGet cache (issue #127):
restore auto-fetches `microsoft.netframework.referenceassemblies.<tfm>`, and the exact package
(highest version, layout `build/.NETFramework/v<Major.Minor[.Patch]>/` plus its `Facades/`, no
a lower package version serves when the highest lacks the target's folder) owns the whole set the way a base reference pack owns the corlib, only
stronger: mscorlib is the corlib, the process-wide runtime set fills nothing beside it, and the
modern shared frameworks the tree declares (WindowsDesktop via `UseWindowsForms`) are not layered
either, because the net4x pack already carries their types and the skip is reported. The net461 to net471 packs ship no
`Facades/netstandard.dll`, so the SDK's `Microsoft.NET.Build.Extensions` netstandard facades
(or, without an SDK, the process-wide `netstandard` facade for that name alone) are added with a
diagnostic, and a call into a netstandard2.0 library binds. When the exact
package is not cached, the nearest cached net4x package stands in (the lowest version above the
target, so net462 serves net452, else the highest below it) and the diagnostic names both the
missing package and the substitute. With no net4x package at all, a net4x family of a mixed tree
binds the base of the tree's representative target, and a single-family net4x tree degrades to
the process-wide set; either way the diagnostic names the package and the base actually used. In a
mixed tree, a family's shared-framework notes (the "was not layered" lines) consider only the
projects that declare a target of that family. For the modern family, a netcoreapp target counts (a library that targets `netstandard2.0;netcoreapp3.1` keeps its ASP.NET Core `FrameworkReference` on the netcoreapp arm), and so does every netstandard, netcoreapp or modern project reached through `<ProjectReference>` items from a project of the family (`FrameworkReferences.ModernEvidenceProjects`: items read through `MsBuildImports`, inside the scan root, a visited set for cycles); a net4x project never joins that way. A netstandard2.0 tree reads the netstandard reference assemblies
the same way (issue #154): the NETStandard.Library package's `build/netstandard2.0/ref/` set
(highest version) owns the whole set, because binding a netstandard library against a modern
runtime shadows the package assemblies its build compiles against - System.Memory resolved
through a runtime facade, Microsoft.Bcl.AsyncInterfaces colliding with the runtime's own copy.
netstandard1.x binds the same 2.0 set (a 1.x library's surface fits within it, and a restored
package assembly then wins over a runtime assembly of the same name). netstandard2.1 binds its
own 2.1 contract set from the NETStandard.Library.Ref package (the NuGet cache, else the .NET
`packs` folder, layout `ref/netstandard2.1/`), because the 2.0 set lacks the types 2.1 code uses
(`IAsyncEnumerable<T>` and friends). netcoreapp and undetectable targets keep the process-wide set
with a diagnostic naming that base instead of silence. Without the NETStandard.Library package, or
the NETStandard.Library.Ref package for 2.1, a netstandard tree degrades to the process-wide set
under a diagnostic.

One consequence of the netstandard base to know about: an unrestored netstandard2.0 tree (no
`project.assets.json`, no build output) no longer gets the bindings the modern process-wide base
used to give for packages the project merely names. A `System.Text.Json` or `System.Memory`
call that bound through the runtime now stays `Unresolved:` with no package purl, because the
netstandard contract set carries neither and nothing was restored to supply them; the
"Semantic binding failed" diagnostic counts the sites. Restoring the tree (`dotnet restore`)
restores the bindings, and they then carry the package purls.

A mixed tree does not bind one base at all: it compiles one Roslyn compilation per
reference-pack family (issue #146). The files are partitioned by the family of the target each
file's nearest project builds (`SourceFamilies`), so a net48 project beside a net8.0 one gets
its own compilation against the .NET Framework reference assemblies while the net8.0 files
bind the modern packs, and each family's moniker is its own most modern target (the same
ranking that picks the tree-wide representative). netstandard files are their own family and
analyze against the netstandard reference assemblies, the base their own build binds (issue
#154), not the modern pack of an app beside them. A library several families can reference is
bridged: its trees also compile into the other families' compilations, without being analyzed
there, so calls into them bind. Which families those are comes from the targets its project
declares, not from its representative alone: a netstandard project bridges into every other
family, and a project that declares `net48;net8.0` (representative net8.0, so analyzed with the
modern packs) also compiles into the net48 family that a net48 project referencing it needs. A
modern-only or net4x-only project is never bridged, since a modern project cannot reference a
net4x one. Files whose target classifies to no family (netcoreapp, an unreadable or
property-referenced target) follow the scan root's representative, exactly as the single
compilation resolved them. A family compiles against the build output and the
`project.assets.json` package assemblies of its own projects only (`NuGetRestoreCache.
GetReferenceOffersByProject`, `PartitionPlan.Offers`/`OffersProject`), plus any assembly that
sits under no project: the net8.0 build of a package that a modern project restores must not
stand in for the netstandard2.0 build of a library, and two families on two versions of a
package each keep theirs. The exception is an assembly that one of the family's projects
references by a hint path whose file is absent: when the family has no copy of it, another
family's restore copy is lent to it (`PartitionPlan.RestoreOffersFor`, issue #181). The
binding-union note is written per family for that family's projects and reported once. Every
family's compilation carries the same assembly name
(`Dosai.SourceAnalysis.CSharp`, and the equivalent for data flow and crypto), so the assembly
and module on a record do not depend on which family analyzed or bridged the file. Call sites
in a bridged file also look for implementers in the families it is bridged into
(`SourceIndex.LookupAcross`: the target and receiver are carried into each sibling index by
source declaration, as the trees are shared, or by metadata name), so a netstandard interface
implemented in a net48 and a net8.0 project reaches both. On a mixed tree a call that fails
overload resolution against methods that exist (a bridged signature needing a package no
restore output supplies) is kept as a `SourceUnresolved` site rather than dropped, and the
family note says to restore. Framework providers see every family's compilation, and a tree's
semantic model comes from the family that analyzes it (`SourceCompilations.CSharpHomeByPath`).
A tree whose files all classify to one family keeps exactly the single compilation it always
had, with the root-wide reference set and the same tree order, so its output is byte-identical
to what one compilation produced. A mixed tree's diagnostics name the families, where the
bridged files compile, and `Metadata.ProjectGuardTargetFrameworks` still lists every
project's target.

The tree's own assemblies (build output under the scan root) and the restore output's package
assemblies join those framework references through `CompilationReferenceSet`, still one reference
per simple name (issue #81). A built tree routinely holds a second copy of a name: a package that
ships a newer copy of a framework assembly (`Microsoft.Extensions.Logging.Abstractions` 9.0.10 in
a net8.0 web app's `bin/`) beside the reference pack's, or two projects' outputs at two versions of
one package. Two references of one name leave every call into it unbound, so the highest assembly
version wins - what the SDK's conflict resolution compiles the project against - and equal
versions keep the earlier claim (framework, then build output, then restore output; the ordinally
smaller path between two build-output copies). Versions are read from the assembly header only
when a name is claimed twice, and a losing candidate never becomes a reference. A framework
reference a newer tree copy replaced, and an older build-output copy that was left out, each get a
slice diagnostic. The methods, data-flow, crypto and standalone framework compilations all build
their references this way.

An assembly that the tree also builds from source (`TreeFrameworks.IsBuiltFromSource`: a project's
`<AssemblyName>`, else its file name) is not referenced from a framework pack, the tree's build
output or the restore cache. With both copies in the compilation some calls were ambiguous, and
Roslyn settled them differently from run to run and between worker counts (issue #65). The
Microsoft.NETCore.App pack is exempt, because the process-wide set would supply the same names.
`Diagnostics` counts the pack copies that were left out, and in `methods` also those from build
output and the restore cache.

The runtime's own implementation assemblies never reach the compilation from the tree (issue
#113). A built Blazor WebAssembly client or a self-contained publish carries
`System.Private.CoreLib` and its facades, and beside a base reference pack, which has no core
library of its own, that copy made Roslyn report CS0518 for every predefined type. Build and
restore output named `System.Private.*` is skipped, and a copy whose metadata references
`System.Private.CoreLib` (the runtime's facades forward there; compiled packages reference
`System.Runtime`) never replaces a reference that does not. The SDK compiles against reference
packs, so the corlib always comes from the framework references; the skipped files are counted
in a slice diagnostic.

`GlobalUsings` resolves the synthetic implicit-usings tree per scan root: the SDK lists verified
from the SDKs' own .props files (base C#, Web's nine, Worker's four, Blazor WebAssembly's three,
Windows Forms' two, none for Razor and WPF; the
11 SDKs add `System.Net.Http.Json` for .NET 11+ targets, and .NET Framework targets drop
`System.Net.Http`), `<Using>` items with `Remove`/`Static`/`Alias`, and MSBuild's generated
`GlobalUsings.g.cs` as the authoritative set when it matches the resolved target and is no older
than the project. Properties and items are read through `MsBuildImports`: the nearest
Directory.Build.props, the project file and its `<Import>` targets, and the nearest
Directory.Build.targets are seen in MSBuild evaluation order, and a single property resolves by
last definition wins, so a `test/Directory.Build.props` that imports the root one keeps the test
project's implicit usings (issue #117). Import paths resolve the way MSBuild resolves them:
relative to the importing file's directory, with both separators on every OS, the reserved
`MSBuildThisFile*`/`MSBuildProjectDirectory` properties expanded, and the two directory-chaining
property functions (`GetPathOfFileAbove`, `GetDirectoryNameOfFileAbove`) walking up from the
given directory. Only files inside the scan root and outside build-output directories are
followed; an unresolved property, a wildcard, or a path outside the tree is skipped with a
diagnostic, import cycles and chains deeper than 32 are cut with one, and a missing file is
silent exactly when the import's own `Exists(...)` condition already decided. An SDK import, an
import rooted in an MSBuild toolset property (`$(MSBuildToolsPath)`, `$(MSBuildExtensionsPath)`
and the like) and an import into build output (a `packages.config` package's `build/` targets)
are skipped silently: none of them is a file of the tree, and every legacy project has them. The
diagnostics are collected from every project and Directory.Build file of the tree rather than
from whichever reader ran first, so the list does not depend on read order or worker timing. An `Exists(...)`
condition is evaluated; any other condition is followed but marks what it brings as conditioned,
so a property defined only there is unknown and items from there are applied with a note.
Condition-carrying items are applied unconditionally with a note - a using that resolves nowhere
errors alone and never blocks other bindings.

### Per-project usings in one compilation (issue #110)

A `global using` applies to every tree of a compilation, and a family's compilation is one
compilation (a single-family tree's the only one), so a single tree holding the union of every
project's usings gave a class library the Web SDK's
`Microsoft.Extensions.Logging`: `ILogger` became CS0104-ambiguous with Serilog's and the library's
calls stayed `SourceUnresolved` (79 CS0104 errors and 86 lost Serilog calls on
modular-monolith-with-ddd). Each file now compiles with the usings of its own project:

- **Projects that agree** (one project, or every project resolving to the same set) keep the
  single synthetic global-usings tree, and the output is byte-identical to before.
- **Projects that disagree** (a Web SDK project beside a class library, or a classic project
  beside an implicit-usings one) keep the usings every project shares in the global tree.
  `GlobalUsings.Resolve` also returns a `PerFileUsings` map of the rest (project directory to
  set, file-based app file to set, and the union for files outside every project), and
  `CSharpSourceParser.Parse` writes the file's part into its own tree as file-local `using`
  directives (`GlobalUsings.WithFileUsings`, an incremental `WithChangedText`). A directive the
  file already declares is not repeated. The directives go right after the last `extern alias`
  or `using` of the compilation unit, on that same line; else at the start of a blank or `//`
  comment line before the first attribute or member (a line that begins in plain trivia, never
  inside a block comment, disabled text or a directive); else before the first attribute or
  member. Only that last case, a file with no using whose code starts on its first line (a
  template `Program.cs`), moves code columns, and only on that line. Lines never move. The
  inserted span is kept per tree (`GlobalUsings.InsertedSpan`, a `ConditionalWeakTable`), and the
  `Dependencies` of `methods` leave out the directives inside it. A hand-written `global using`
  in one project's source still applies tree-wide: only the implicit and `<Using>` sets are
  scoped.

The alternatives were weighed against symbol identity. One compilation per distinct set, each
holding every tree, was rejected: a declaration binds with the usings of the compilation it is
read in, so a class library's `ILogger` property would bind as an error type from the Web
project's compilation and calls through it would still fail, and every symbol-keyed structure
(the render cache, the dispatch index and its instantiation evidence, `memberFacts`, the
framework providers' semantic models) would have had to canonicalise symbols across
compilations to keep method ids and dispatch candidates stable. Resolving ambiguity per file
inside one global set has no Roslyn mechanism. File-local directives keep exactly one
compilation, so none of that changes, and a declaration binds with the usings of the file that
declares it everywhere it is used. Methods, data-flow and crypto all parse through
`CSharpSourceParser.Parse(text, file, root)`, so all three get the fix, and parsing does not
depend on the worker count or directory order (the map is read-only after resolution). The
compilations are dropped before the IL phase as before, since nothing extra is held. The
resolution diagnostic names the projects whose sets differ.

Assembly inspection's shared-framework probing reads the tree's runtimeconfig files: frameworks
they name (ASP.NET Core, Windows Desktop) are probed at their exact named version, then
newest-first, and only `Microsoft.NETCore.App` directories are filtered by the running-version
floor (their `System.Runtime` can shadow the host's; the other frameworks carry none).

## Source compilation model

Dosai now creates per-language compilations from all source files in the inspected tree:

- C#: `CSharpCompilation.Create("Dosai.SourceAnalysis.CSharp", ...)`
- VB.NET: `VisualBasicCompilation.Create("Dosai.SourceAnalysis.VisualBasic", ...)`

All C# parsing goes through one helper (`CSharpSourceParser`), which parses at the language
version the analyzed project builds with - its `<LangVersion>` when set (read through the
project's imports and the nearest `Directory.Build.props`/`targets`), else the target
framework's documented default (net8.0 builds C# 12, netstandard2.0 C# 7.3, net4x C# 7.3; see
`LanguageVersionDetection`) - plus the
`FileBasedProgram` parser feature, so the `#:` directives of file-based apps
(`dotnet run app.cs`) parse as trivia instead of reporting CS9298 on every directive line.
The parse options also define the preprocessor symbols of the file's target framework (see the
nearest-project rule below), so `#if NET8_0_OR_GREATER`-style multi-target guards analyze as
visible code instead of becoming disabled text. A modern target also gets the `NETCOREAPP` symbols
that its build defines. With no detectable target the symbols fall back to
`FrameworkPreprocessorDefines.ModernNet` (`NET`, `NET11_0`, and the `NETx_0_OR_GREATER` chain),
where the legacy `NETFRAMEWORK`/`NETSTANDARD` families stay undefined; `DEBUG`/`TRACE` are never
defined, matching a Release-shaped build. The F# line frontend's conditional-region tracking resolves conditions
against the same set, so both pipelines select the same branches.
Analyzed source is not ours to constrain: a project can target a language version newer than the
compiler Dosai references, and source that fails to parse disappears from the inventory, call
graph, and data-flow results without an error. C# 15 syntax - union declarations, `closed`
hierarchies, extension indexers, collection expression arguments, labeled `break`/`continue`,
the `unsafe(...)`/pointer-relaxation shapes, and the `safe` modifier on extern members and
explicit-layout fields - is the current example; the Roslyn 5.9.0 line parses it only under
`Preview`, because it names no CSharp15 value. A target whose default the compiler cannot name
(net11.0's C# 15) therefore parses at `Preview`, and so does a tree where no project names a
version. Parsing newer than the project builds with is not a pure widening: a construct that
binds differently under the newer rules binds the newer way, which is why the per-target default
matters (issue #149: a net8.0 project parsed at C# 14 bound `names.Reverse()` to the span
extension and read a `field` identifier in an accessor as the synthesized backing field). One
compilation cannot hold two language versions, so the trees of a compilation parse at one
version, chosen per compilation plan (see "Per-version compilations" below). A diagnostic names
the projects that build lower than the version their plan parses at.

### Per-version compilations

`SourceFamilies.PartitionSources` makes one compilation plan per target family, as it did before
language versions mattered, plus at most one plan for file-based apps. Every tree of a family's
plan parses at one language version: the highest over the projects whose files the plan analyzes
and the projects whose files are bridged into it (`LanguageVersionDetection.OwnVersion` gives each
file's own project version; the callers parse with `PartitionPlan.ParseVersion`). A net8.0 project
(C# 12) beside a net10.0 one (C# 14) in the modern family therefore both parse at C# 14, and a
net48 project (C# 7.3) that references a netstandard2.0 library built at C# 14 sits in a family
that parses at C# 14. The rule that matters is that a tree never parses below its own project's
version: below C# 9 `record` is an identifier and below C# 14 an `extension(...)` block is no
declaration, so a lower parse changes the shape of the tree, moves later declarations out of
their namespace and loses every call into the library.

A bridged file (a library that several families reference, see the family section above) whose
receiving plan parses at the version of its home tree reuses that tree. Any other is parsed
again at the receiving version (`CSharpSourceParser.AtLanguageVersion`, from the tree's own text,
so file-local usings and reference-source trimming carry over), on the worker team
(`SourceFamilies.CompilationTrees`, results by index) and once per version. The analyzed tree of
a file is the one in its home compilation (`CSharpHomeByPath`); other copies share its path,
which is the identity the framework context (`FrameworkContext.CSharpTrees`) and the dispatch
lookup across compilations (`SourceIndex.LookupAcross`, mapping a declaration by path and span)
use. A tree of one family keeps its single compilation, byte-identical to before.

A file-based app, and a loose `.cs` file with top-level statements even without `#!` or `#:`
lines (documentation snippets, test inputs), is built on its own and no project references it.
These files form one plan of their own in the modern family, bound against the modern base of
their `#:property TargetFramework` or else the SDK's own target (as `GlobalUsings` treats them),
with that target's preprocessor symbols, at their own language version (preview, C# 15, unless
`#:property LangVersion` says otherwise). The projects an app names with `#:project`, and only
those, are bridged into the plan (the plan's version is then at least the project's). The plan
never raises a family's version, nothing of it is bridged elsewhere, and Visual Basic files never
join it. A loose file without top-level statements is no entry point and follows the family of
the root. The note on a plan says which version it parses at and names the projects that build
lower; there is no note when every file of a plan already builds at its version.

### Projects with extern aliases (issue #157)

A reference's extern aliases belong to the project that gives them, not to the assembly: one
project can reference NodaTime as `Time` and another without an alias, and a third can alias a
vendored `FakeNoda.dll` because it declares `NodaTime.Instant` too. Roslyn merges references of
one identity and unions their aliases, so one compilation per family cannot give each project
its own. `ExternAliases.ForTree` reads, per C# project, the `aliases` its
`project.assets.json` writes on a package's compile assets (only the direct package's assets
carry them; `NuGetRestoreCache.GetCompileAliasesByProject` parses only an assets file that holds
the text `"aliases"`), and the `Aliases`, attribute or child element, of its
`<PackageReference>`, `<Reference>` and
`<ProjectReference>` items through `MsBuildImports`, so items from imported files and
`Directory.Build` files count. A project expansion without the word `Aliases` is not scanned
for items.

`SourceFamilies.PartitionSources` then makes an `AliasPlan` for each project whose references
carry an alias other than `global`. The family plans do not change: their compilations keep
every tree, the aliased projects' included, so the other projects' calls into an aliased
project bind exactly as before. `AliasCompilations.Add` builds, after the family compilations,
one compilation per plan, with the pipeline's own compilation name. It holds the
implicit-usings tree and the project's own trees (the same instances the family compilation
holds), the family's references with the project's aliases applied by assembly simple name
(`CompilationReferenceSet.References(aliases)`, so the kept copy of a name takes them whichever
origin supplied it), and the rest of the family as one compilation reference: the family
compilation with the project's trees removed, so no type is declared twice. The plan's files
move to that compilation in the home map (`CSharpHomeByPath`), so they are analyzed there
only; their copies in the family compilation bind other projects' calls and are never read.
A `<ProjectReference Aliases>` gets its target project's trees as a compilation of its own,
named as that project builds, bound against the family's references and the rest of the
family, referenced under the aliases; those trees leave the rest's compilation reference. That
compilation only binds. Because a call into it binds a symbol of another assembly, its row's
`Assembly` is the referenced project's name, while its `TargetId` is the referenced method's
id, so the edge reaches the analyzed node.

Assemblies follow their owner. A DLL under an aliased project's directory (its `lib/`, its
build output) is offered to that project's compilation. The family's takes it too only when another
project references that very file and the owner gives it no alias (`OffersShared`), which keeps a
vendored `FakeNoda.dll` out of the plain projects' compilation where it made `NodaTime.Instant`
ambiguous. Every other offer reaches the aliased project's compilation as it reaches its
family's. A tree without aliases has no alias plan, its family compilations take exactly the
offers they took before, and its output is byte-identical. The dispatch lookup of an aliased
project's call sites also asks the family compilation's index (`SourceIndex.LookupAcross`),
which knows the implementers in the rest of the family. An `extern alias` directive whose
alias no reference of its compilation carries is reported by a syntactic check against the
compilation's reference aliases (`ExternAliases.UnappliedDiagnostic`, nothing is bound);
aliases that a custom target sets on `ReferencePath` are named there and nowhere else, because
Dosai does not run targets.

Known limitation: inside one family the lower-version projects parse at the family's version, so
a construct that binds differently under the newer rules (a `field` identifier in an accessor, an
array's `Reverse()` where the span extension applies) binds the newer way in them. Exact
per-project versions would need one binding-only compilation per version, passed to the others as
`CompilationReference`s so that no compilation holds two versions; that is future work.

The `Directory.Build.props`/`targets` lookup above the scan root (a scan of one project
directory builds with the repository's files) stops at the confined root while a confinement
scope is active, as the MCP server's `--mcp-root` sets one: a directory above it is neither
probed nor named, and cannot change a version.

File-based apps are analyzed like any other C# file: the `#:` directives become trivia, the
top-level statements report the compiler-synthesized `<Main>$` entry point, and a `#:package
Id@Version` directive surfaces in `Dependencies[]` (namespace `nuget`, module `FileBasedApp`)
the way `#r "nuget: ..."` does for F# scripts, because a file-based app declares its NuGet
references nowhere else. An exact version in either gives the purl, ahead of the restore tables, since
a script restores outside the tree.

Parsing runs on the same dedicated large-stack worker team as the per-file symbol loop
(`DedicatedStack.ForEach`), one file per index, results stored by index: the tree order every
downstream phase relies on stays the file order of a sequential parse. Each file's preprocessor
symbols are those of its **nearest project** at or above it within the scan root
(`TargetFrameworkDetection.ForFile`): the project's own target framework, else the nearest
`Directory.Build.props`, else `Directory.Build.targets` (each read with its `<Import>` targets
through `MsBuildImports`), reduced to the most modern target it
declares. One compilation holds every file, but parse options are per tree, so a net48 project
beside a net8.0 one keeps its `#if NETFRAMEWORK` code while the net8.0 project keeps its
`#if NET8_0` code. The walk is one non-recursive directory listing per directory, memoized, in
place of the earlier one recursive enumeration per distinct source directory (which also got a
project's subdirectories wrong). A file outside every project, or under one whose target is an
MSBuild property reference (`$(NetCoreAppCurrent)`), uses the scan root's detection; a
single-file scan reads its project context from the file's directory. The data-flow and crypto
pipelines and the F# frontend (nearest `.fsproj`) resolve the same way.

Before the compilation is created, reference-assembly source is partitioned out
(`ReferenceSources`): GenAPI API-surface stubs - every member body `throw null`, empty, or
returning `null`/`default`, or a file carrying the `aka.ms/api-review` header - lose their
declarations of types some non-stub file of the tree also declares. dotnet/runtime keeps a
library's API surface under `ref/` beside its implementation under `src/`; compiled together, the
merged type declared every member twice, calls on those members bound ambiguously (CS0229), and
Roslyn resolved the ambiguity differently between runs, so the call graph changed from run to run
(issue #69). A stub that declares nothing else is dropped. One that also declares types nothing
else does is trimmed: the redeclarations' tokens are blanked to spaces with line breaks, comments
and directives kept, so the directive structure is untouched and the types left keep their line
numbers (crypto's line fallback reads the same compiled text). A stub with no implementation
beside it is kept whole. The same syntactic pass reports types still declared
non-partially by more than one file (per-platform or per-target variants that no single build
compiles together). Under `--debug` the compiler's declaration errors are logged as a histogram
by id per run; that pass costs more than half again of the symbol loop, so it is not run
otherwise.

References are populated from:

1. framework references (`FrameworkReferences`, resolved once per process): the host's
   `TRUSTED_PLATFORM_ASSEMBLIES` for a framework-dependent Dosai, kept to the framework's own
   assembly names (a non-bundled host also lists Dosai's own dependencies, which no released build
   references);
   for a self-contained single-file Dosai, which has no framework files on disk (issue #67), the
   bundled runtime's own assemblies, loaded by the names the build embedded from its reference
   pack plus the `System.Private.*` implementations those facades forward to, and referenced
   through their in-memory metadata (the `smoke-self-contained` job in CI runs such a build in a
   container without .NET); otherwise the newest installed
   `Microsoft.NETCore.App` shared framework of any version. With none, a `Diagnostics` entry
   says so, and the unresolved-call diagnostic stops recommending a restore
2. managed assemblies under the inspected tree
3. package assemblies from NuGet restore output (`project.assets.json`)

This improves cross-file symbol resolution compared with one-file compilations. It also lets the data-flow walker observe method calls, constructor calls, property references, field references, and invalid operations with better context.

Top-level statements (the default `dotnet new console` template) have no declared `Main`, so the method inventory reports the compiler-synthesized `<Main>$` like any method, the entry-point list carries a `Cli` entry whose `MethodId` matches the call graph node, and `args` is seeded as a taint source. Declared `Main` variants (`async Task`, `Task<int>`, `int`) follow the same path.

When enumerating source files from a directory, Dosai excludes `bin` and `obj` directories relative to the inspected root. Source-mode checks use the same C#, VB, and F# source enumeration rules so VB-only and F#-only trees are treated as source analysis. Assembly discovery keeps app output directories valid because binary-only users often point directly at `bin/Debug/...` or publish directories.

Members declared in a C# 14+ `extension` block are contained in a compiler-synthesized nested type whose metadata name is empty, so the inventory, the method-call records, and the call graph all walk outward to the nearest named type and attribute them to the enclosing static class. Extension indexer accessors are not declared members of the inventory (indexers are absent from `Methods[]` and `Properties[]` in source mode generally), so their call graph node is created from the use site; the outward walk is what keeps its class name populated.

All recursive discovery enumerations (sources, assemblies, framework files, metadata references) share `SafeFileRead.EnumerateAllFilesSafe`: a lazy per-directory recursive walker that skips an unreadable or over-long subtree, keeps enumerating its siblings, and reports the skip through the caller's diagnostics channel where one exists (`Diagnostics[]` for the metadata reference sweep and assembly discovery) or a stderr warning otherwise. Warnings never go to stdout, which the MCP server reserves for its JSON-RPC stream, and repeats of the same message are suppressed. Symbolic links and junctions are followed, because linked source and dependency directories are a normal repository layout; a link that re-enters an already visited directory is skipped, so cycles terminate, and a depth ceiling bounds pathological nesting. Enumeration stays lazy so callers filter as they stream, and each analysis makes one pass per tree rather than one per requested extension. The tree readers go through `SafeFileRead.EnumerateTreeFiles`, which remembers the walk per (root, pattern) for the running command: the first reader of a pair lists the tree and the rest read that frozen list, where a methods run used to start one full walk per reader per pattern - 46 walks of a two-file app beside a node_modules of a thousand packages (issue #152), now thirteen, one per distinct pattern. The remembered answer is the real walk's, never a reimplementation of its matching, so exclusion scopes, confinement and the sorted order hold exactly; a command entry resets the memory, so a fixture a test rebuilds between two scans is seen fresh.

## Stable method identities

Call graph node IDs are stable signatures rather than lossy `Namespace.Class.Method` strings:

```text
Namespace.Type.Method(ParameterType1,ParameterType2):ReturnType
Namespace.Type.Method`Arity(ParamType,ByRefParamType&):ReturnType
Namespace.Type<T>..ctor(T)
```

A generic method's name carries the metadata arity marker (`Method`1`), and a `ref`, `out` or
`in` parameter's type carries the byref suffix (`int&`) the IL signature decoder spells, so two
overloads that differ only in the passing convention or in the number of type parameters get
two ids (issue #164). `GraphIdNormalizer.SignatureKey` strips the arity marker and normalizes
the predefined type names where an IL id is matched against source ones, and keeps the byref
suffix so the two spellings of a by-ref member still meet. The assembly inventory spells the
marker on its ids too (the reflection inventory appends a generic method's arity to its name),
so an assembly-only scan keeps the arity overloads apart; instantiated call ids still spell
arity only through their instantiation, which is what `MethodIdentityKey` below reads.

Reasons:

- overload-safe, by-ref and generic-arity overloads included
- generic-aware enough for source and callgraph use
- can map Roslyn calls to declared methods
- can be used as graph node IDs in GraphML/GEXF

## Call graph operation walker

Call graph capture uses Roslyn `IOperation` APIs rather than raw invocation syntax.

Supported operation kinds include:

- `IInvocationOperation`
- `IObjectCreationOperation`
- `IPropertyReferenceOperation`
- assignment context for property set/get detection

Every block, initializer, constructor initializer and top-level statement (every statement in VB) is handed to the walker as a root. Nested roots already sit inside their parent's operation tree, so the walker visits each operation once per file; a call is recorded once, not once per enclosing block.

Every string rendered from a symbol during source analysis - method signatures, containing
assembly/module/namespace displays, argument-type displays, error-format method names,
interface-name lists - goes through one per-run `SourceRenderCache`. A method's signature was
previously rendered once per call site it contains, its containing-assembly display once per
member of its type; the cache renders each distinct symbol once and returns the same string
instance everywhere, so a graph holding millions of call records keeps one string per distinct
member instead of one per mention. The cache is keyed by symbol **reference** through a
`ConditionalWeakTable`: Roslyn's symbol hash code is not cached on the symbol (each hash walks
the containing-symbol chain), so a hash-keyed table slowed the worker loop, and a strong table
would pin every symbol - and through constructed generics, per-callsite instantiations - for
the whole run; weak reference keys cost nothing to drop and still dedup everything, because
one compilation hands out one instance per source and metadata symbol (a bridge tree's symbols
exist in two family compilations, but the cache is keyed by symbol and either instance renders
the same text). The per-file relative
path is likewise computed once per file, not per record.

Deep nesting has two limits. All Roslyn operation work runs on a `DedicatedStack` thread (256 MB reserved on 64-bit), and walkers stop descending at a depth budget or when the stack runs low. The call-graph walker's budget follows the stack, so every call of a long fluent chain, head included, reaches the graph. The data-flow and crypto walkers render each visited call's source text and stop at 1,024 levels. Separately, the Roslyn operation factory builds a member's whole operation tree with unguarded recursion, so `OperationDepthGuard` keeps any member nesting deeper than the stack can carry (about 131,000 syntax levels on 64-bit) away from `GetOperation`. That member is skipped and its file is named in `Diagnostics`, instead of the process terminating with no output. Files shorter than the limit cannot exceed it and are never walked for the check.

The graph builder guarantees that every edge endpoint exists as a node. External targets become external nodes when no source declaration exists. Repeated call sites of the same `(source, target, callType, evidence)` pair collapse into one counted edge (`CallSiteCount`) whose argument and evidence annotations are merged. Assembly call graph edge de-duplication includes evidence kind so direct IL, generated-state, delegate-target, and inferred candidate edges are not accidentally collapsed into one classification. Source and assembly call graphs are merged with dictionary-backed node lookups so duplicate node evidence can be combined without repeatedly scanning large node lists.

Source and binary call graph extraction share a small CHA/RTA-style dispatch resolver. For source, it indexes concrete application types, interface implementations, overrides, and instantiated types observed from object creations. Instantiation evidence is **symbol-exact**: the created type's symbol (and, for a constructed generic, its original definition) marks exactly that type instantiated, because every symbol below the scan resolves through its family's compilation (issue #146; before that, through the one compilation of the whole tree). The string aliases this replaced also matched any same-named type in another namespace, which promoted unrelated types to RTA rank (`My.Own.Task` marking `System.Threading.Tasks.Task` instantiated). The index is built once per Roslyn compilation (its object-creation scan runs per syntax tree on the worker team and reads the created type with `GetTypeInfo` rather than building an operation tree; that still binds the creation's enclosing statement - for a creation heading a fluent chain, the whole chain, which is super-linear to bind - so creations inside members `OperationDepthGuard` skips are skipped here too. `GetTypeInfo` also knows the created type when the constructor call fails to bind, where the operation form was an `IInvalidOperation`, so `new T(unresolvedArgument)` - routine in unrestored trees - counts as instantiating `T`), buckets concrete types by interface and base-type original definition, and memoizes each (target, receiver) lookup for the per-file walkers. Only virtual invocations get candidates - `base.M()` runs exactly the bound method - and a call site keeps at most 16, instantiated types first. Interface implementations resolve through `FindImplementationForInterfaceMember` with the member as the interface declares it (`ConstructedFrom`): handed a generic method constructed with a call's type arguments, Roslyn throws. For assemblies, it matches known methods against decoded type metadata, base types, implemented interfaces, and instantiated IL types. Inferred virtual and interface edges carry a dispatch confidence tier: `exact` when the static receiver type is sealed or a struct, `rta-candidate` when the implementing type is instantiated in the compilation, or `cha-candidate`.

Calls that do not bind cleanly keep their rows (issue #144). The source walker visits every `IInvalidOperation`, `IDynamicInvocationOperation` and `IDynamicObjectCreationOperation` whose syntax is a call (an invocation, an object creation, a constructor initializer or a primary-constructor base) and asks `GetSymbolInfo` what Roslyn knows (`UnboundCalls.Classify`). A call with candidates gives a `SourceCandidate` row: the candidates are those Roslyn names for `OverloadResolutionFailure`, `Ambiguous`, `Inaccessible`, `NotInvocable` and `LateBound`, narrowed to the ones each argument whose type is known converts to (`ClassifyConversion`; an argument of an error, `dynamic` or type-parameter type admits every candidate). When every narrowed candidate lies in one assembly the row targets the first by rendered signature, which is a member of that assembly, so package reachability is credited as surely as for a bound call. Candidates in several assemblies give a `Candidates:<name>` target with no purl, and a call on a `dynamic` receiver, which has no candidates, gives `Dynamic:<name>`. A late-bound call (a `dynamic` argument) gives one row per narrowed candidate, up to 64, since the runtime binder may pick any of them; this is what lets a projector's `When((dynamic)@event)` reach every `When` overload. When every candidate is declared in source, the ones in the caller's own project are preferred, so two projects declaring the same type each keep their own target. A call with no symbol and no candidates is `SourceUnresolved` (`Unresolved:<name>`), now also when the receiver's type resolved but has no member of that name the compilation can see, as for an extension method of a package that was not restored; a call on the result of an inner call that itself failed gives no row, because the inner call has one. Every source method named as a candidate, kept or not, is left out of `DeadCode`. Single-target candidate rows do not use up the per-file cap for unresolved sites; a dynamic receiver and a late-bound call with several candidates do. A slice diagnostic counts the kept and dropped sites by reason. The data-flow and crypto walkers read the same classification: data flow matches sinks over the candidates, and crypto records the call and runs its argument checks when every candidate is the same API and each argument passes to a parameter of the same name in all of them (a `Pbkdf2` overload set). All three commands select source files by one rule (`PathSegments.IsBuildOutputOrGeneratedSource`), so crypto no longer reads `obj/` copies that the others skip. Source generators are not run, so a call into generated code (System.Text.Json's `JsonSerializerContext`, `[LibraryImport]`) still fails to bind; the classification above is what keeps its row.

Instantiated-generic IL ids (`Method<args>`) never match a source id exactly because the instantiation rewrites parameter types too, so the merged graph normalizes them onto the source original-definition node keyed by `GraphIdNormalizer.MethodIdentityKey`, an identity that keeps what distinguishes overloads (the member path, and the parameter list with the spellings the renderers choose differently made alike, substituted type arguments included) while leaving the declaring type's and the member's own arities out of the key itself (the fallback guards the member's arity separately, through the instantiation's argument count): two overloads that differ only by an arity the key leaves out therefore refuse to resolve rather than guess. An identity that several mapped methods share stays unmapped, and so does a call whose member name instantiates an arity the mapped member does not carry; the id then keeps its original instantiated form in `MethodNode.GenericInstantiation` (issue #168).

Source-to-assembly mapping prefers exact stable signatures. If a fallback name match is needed, it only maps methods when parameter count, available parameter types, and available return type leave a single unambiguous assembly candidate. Mapped assembly name and module metadata come from the matched on-disk method, not the synthetic Roslyn compilation. This avoids corrupting mappings for overloads and keeps PURL enrichment tied to the compiled representation.

Package reachability is built after method identities and call graph evidence are attached, so evidence kinds and confidence reflect source, IL, inferred, and external-summary observations on nodes as well as edges.

Anonymous and local functions are call-graph nodes of their own: the enclosing member has a `DelegateInvoke` edge to each lambda it creates, and the lambda's calls come from the lambda. Their ids are named after the member that declares them (`Dosai.NestedFunctionName`): `Ns.Type.<Run>lambda2():void` for the second anonymous function in the type's members named `Run` (all overloads and partial parts, in source order), `Ns.Type.<Run>Helper():int` for a local function, `Ns.Type.<Run>query1(...)` for the implicit lambdas of a query expression's clauses (located by the clause, since Visual Basic gives them no declaring syntax). The ordinals come from syntax, indexed once per (type, member name), so the id is the same in every run and for every worker count; a lambda's own symbol name is empty, and without this every same-shaped lambda of a type was one node.

The source walker also emits explicit inferred evidence for common callback and framework patterns. Delegate creation, event subscription, lambda callbacks, DI registrations such as `AddSingleton`, service resolution helpers such as `GetRequiredService`, and simple reflection forms such as `Activator.CreateInstance<T>()` or `typeof(T).GetMethod("Name")` are represented as `FrameworkModel` or `ReflectionHeuristic` edges rather than folded into direct Roslyn calls.

The calls the compiler adds have rows of their own (issue #176): `ImplicitCalls` asks Roslyn which methods a `using`, `foreach`, `await`, operator, conversion, deconstruction, pattern, collection expression or implicit base constructor call binds to. The source walker lists those declared in source or in a package, and every implicit base constructor call; the reach seeds of `--dependency-flows reachable` read the same list.

```text
Invocation Operation
        │
        ├── caller symbol ──► SourceId
        ├── target symbol ──► TargetId
        ├── arguments ─────► edge argument metadata
        └── source span ───► CallLocation
```

## Data-flow operation walker

`DataFlowAnalyzer` builds a lightweight taint graph. It is not a full interprocedural SSA engine; it is a pragmatic, symbol-aware slicer designed for security triage.

### Taint state

The walker maintains:

```csharp
Dictionary<string, TaintTrace> _taintedSymbols
```

Keys are normalized Roslyn symbol display strings. Values are ordered node traces.

### Supported propagation

- parameter sources, including `args` of the synthesized `<Main>$` for top-level statements
- local variable initializers
- simple assignments
- compound assignments, which keep what the variable held
- invocation return propagation for passthrough/system/source methods, except boolean-returning validators, which carry decisions rather than payloads
- object creation argument propagation
- binary/interpolated/coalesce/array expression propagation
- lambda parameter seeding when the lambda is passed over a tainted receiver or argument; delegate invocations propagate argument taint; `await` of a tainted task yields the taint of its result
- `ref`/`out` write-back: a call with tainted arguments or receiver taints its out/ref locals, and callee summaries record which parameter indexes are written and which source categories flow into each index. An assignment through a by-ref parameter replaces the value for later reads on that path of the same method; the caller's variable keeps what it held before the call
- collection taint: `foreach` loop variables inherit the collection's taint. Element or indexer stores (`arr[i] = tainted`, `dict[k] = tainted`) and the calls of .NET's builders and collections that keep their arguments (`made.Append(tainted)`, `parts.Add(tainted)`, listed in `StoringCalls`) taint the container beside what it held, while ordinary property stores stay field-sensitive (`obj.Tag = tainted` leaves `obj.Other` clean). The method summaries follow a value into a container too, one that is a field of the method's own object or one that the caller passed included. `Clear()` takes nothing away from the container, and in the graph walk the value of the chain `made.Clear().Append("ls")` is clean
- return edges
- sink argument flows
- sink receiver flows, e.g. `model.File.CopyTo(stream)`
- sink matching for calls that did not bind cleanly: when Roslyn names candidates (an argument the compilation cannot type, or a `dynamic` call), the sink patterns are matched against the candidates' qualified names and an argument is a sink argument when it passes to a sink parameter of any admitted candidate; the text match on the call's code remains the fallback for calls with no candidates (projects with unresolved legacy frameworks)
- paths: each branch starts from what held before it, and where paths meet a variable holds what it had on any of them. See below
- property accessors, which are treated as calls: a getter or setter that only uses another accessor passes on what that one does
- branch-aware sanitizer guards for validators such as `Regex.IsMatch`, recorded as sanitized flows (negative evidence)

Summaries iterate to a fixpoint, so wrapper-to-wrapper-to-sink chains of any length attribute to the outermost method, and `TaintKinds` survive across summary hops. After the first walk of every body, only the callers of a summary that grew and the readers of a member that took a new source are walked again (`SourceSummaryRounds.cs`). A loop is also walked again when a value grew in it after it was read, and so is a whole body with a jump, a lambda or a local function. When assignments hand such a value on through further variables, only those assignments run again (`SummaryBodyValues.cs`). Which members of other objects an argument ends up in is no part of a summary: it is followed through the calls once, after the summaries have settled (`StoredArguments.cs`). A method has room there for one value for each of its characters, and for 10,000 at least, and `Diagnostics` counts the methods that need more. A method may need one visit for each fact it reads, so `RevisitLimit` counts the work of the visits and not their number, for each method apart, and `Diagnostics` says when a method was stopped.

The graph walk of a method follows its paths (`SourceFlowPaths.cs`). An assignment replaces what the variable held on that path only, so `if (text == "") text = "ls";` keeps the flow and an unconditional `text = "ls";` ends it. `FlowState` keeps a log of its changes and goes back to a fork by undoing them, so a branch costs what it changes. Jumps carry their values to the label, loop end or `finally` block they go to, a handler starts with every value the `try` block passed, and a `finally` block is walked for each way out of its `try` block. Jumps to one place join only what was written since the last of them. The right side of `&&`, `||`, `??` and `?.` may be skipped. An object is not followed into a collection or to another name. What a scope leaves in the members of a variable therefore stays there for a later variable of that name, until that one is assigned: two loops over the same rows mostly give their variables one name. What went into a list, an array or a builder in an object outlives an assignment as well, until the member gets another value, so a variable that is given a new object still shows it (`SourceReusedObjects.cs`). A loop, a lambda and code behind a label that is jumped back to are walked again while their end brings a source to their start that was not there before, within `RevisitLimit`; a repeated walk reuses the nodes of the first one. A source node is reused in the first walk too, since each sink check of a call reads its arguments again. A call is judged where the walk visits it, so the text of an assigned value is a sink only for a pattern that matches no call in the value (`SourceValueTextSinks.cs`). A value that has different sources on different paths gives one slice for each, up to 8 for a sink. When more than 8 steps can be the last one of a joined value, a node of kind `Join` takes their place, so the edges do not grow with the square of the branches.

### Performance-sensitive implementation details

The data-flow path is expected to run against the full `./Dosai` source tree in CI. Keep these optimizations intact when extending the walker:

- `DataFlowPatternIndex` pre-splits patterns by source/sink/sanitizer role and hot lookup kind so tight loops do not repeatedly filter the full pattern lists.
- `DataFlowOperationWalker.SyntaxText` caches `SyntaxNode.ToString()` results and code text is only requested for code-like pattern kinds.
- `DataFlowGraphBuilder` de-duplicates edges and maintains outgoing edges by source node, allowing `AddSlice` to collect in-slice edge IDs from the trace nodes instead of scanning all graph edges.
- An edge leads to a step only from the steps a value can have passed last (`LastSteps` of a trace), in both passes. An edge from every earlier step made the edges grow with the square of a flow's length. `BuildPackageReachability` follows the edges to find what a value passed before.
- Graph edge endpoint validity remains by construction: nodes are registered before edges, and slice edges are selected from the indexed graph.

### Why invalid-operation support exists

Older ASP.NET/WebForms projects often do not compile cleanly in isolated analysis because framework assemblies are unavailable or target older TFMs. Roslyn still creates `IInvalidOperation` trees. Dosai uses syntax-based sink matching on those invalid operations so high-value flows are not missed.

```mermaid
flowchart LR
    Source[HTTP/model source] --> Assign[assignment]
    Assign --> Invalid[unresolved invocation]
    Invalid -->|syntax matches CopyTo/SaveAs/etc| Sink[file sink]
```

## Assembly IL analysis

Assembly analysis reads managed method bodies without intentionally executing target code. The methods command uses IL call instructions, constructor calls, delegate target loads, event accessors, generated async/iterator state-machine mappings, and the shared dispatch resolver to add binary call graph evidence. Unknown or malformed IL opcodes stop decoding the current method body safely instead of desynchronizing later instruction reads. `switch` operands validate and bound their target count before allocation so malformed IL cannot force large arrays or out-of-range reads. Re-added call graph nodes merge evidence and missing identity fields into existing nodes so generated-state, delegate, source signature, and assembly signature observations are preserved through combined source and binary enrichment. External member-reference nodes use module/file metadata derived from the referenced assembly name instead of the caller assembly path. Portable PDB sequence points are resolved with raw zero-based IL offsets, with display-safe fallback line numbers when no sequence point is available. An async or iterator method compiles to a stub that starts its state machine and carries no sequence point of its own; the PDB names each `MoveNext`'s kickoff method, and the stub resolves to its `MoveNext`'s first sequence point (the method's opening brace in a Debug build, its first statement in Release), so its parameter sources in `dataflows` and the call-graph node its state machine's calls are attributed to sit in the source rather than at the assembly's line 1 (issue #84).

The assembly data-flow pass uses a bounded worklist over decoded IL. It follows branch, switch, fallthrough, and exception-region successors. Catch and filter handlers receive exception-object stack state when it is available, while finally and fault handlers preserve local and argument state with handler stack semantics. This lets taint reach sinks that run from exception paths without treating those edges as direct source syntax.

Opcode-level taint semantics mirror the source walker's expression rules. Value-re-packaging conversions preserve their operand's taint: `castclass`, `isinst`, `box`, `unbox`/`unbox.any`, `ldlen` (the length derives from the array), the unary `neg`/`not`, and the `conv.*` family. The `add`-family arithmetic and bitwise opcodes combine their operands' taint, matching source-mode binary expressions; comparisons do not, because a bool result does not carry the operand value. `ldloca`/`ldarga` push an address marker instead of taint - a call sees the pointee's taint for that argument or receiver position, `ldind`/`ldobj` read the pointee, `stind`/`stobj` write it, and a by-ref/out parameter writes the callee-side combined taint back into the addressed local or argument slot. That write-back is what makes compiler-lowered positional patterns visible: `state is GateOpen(var cmd)` and every union or closed-hierarchy switch arm become `isinst` followed by a `Deconstruct` call taking `ldloca cmd`. It also over-approximates by design: IL does not say which parameter a callee copied into which `out` slot, so every by-ref slot receives the union of the arguments and receiver. The sources and fields a callee writes to a parameter are known for each parameter: its summary records them (`RefSources`, `RefFields`), and the slot of that parameter also gets the source, or what the field holds at the call, whichever method stored it. `ldelema` is treated as an element load rather than an address, because an array element has no slot to write back into; the array's taint is forwarded as the element's value instead.

Binary signatures are decoded from metadata blobs for method identity, summary replay, and dispatch matching. The decoder handles common constructed generic types and method specifications, arrays, byrefs, pointers, generic type and method parameters, nested type specifications, and custom modifier wrappers. Assembly data-flow summaries include decoded parameter types in method symbols so overloads with the same arity do not merge, and those symbols are parsed back into namespace, class, and method fields for `MethodIdentity`. IL local and argument operands are normalized so both short and two-byte InlineVar forms participate in delegate tracking and data-flow propagation. Sink slices use stable tainted argument labels such as `arg0` or `receiver` when source expressions are unavailable from IL. Assembly-derived data-flow node de-duplication is scoped by assembly path because metadata tokens and IL offsets are only unique within one binary. The output remains best-effort because some runtime substitutions are not available from IL alone.

The interpreters model the stack effect of every opcode they do not handle explicitly from `OpCode.StackBehaviourPop`/`Push`, plus the call-site signature for `calli`. A wrong count is not local: the abstract stack drifts by that much on each pass round a loop, every pass becomes a new state, and the method exhausts its state budget. It is then run again with the states joined where paths meet (`IlStateJoin.cs`). Up to 8 states are kept apart at a join point when they refer to different variables, fields or delegates; further ones are joined, and `Diagnostics` then says that the method joined references to different places. The run ends because the joined sets only grow. It is also bounded by work (20,000,000 steps plus slots held), and a method cut short by that bound gets a `joined-run limit` line. The generic `stelem <T>` (`Popref_popi_pop1`) and `calli` were both counted as popping nothing until issue #78, and typed-array loops in packages exhausted the budget with stacks thousands deep. The summary interpreter also models array stores: `newarr` pushes an untainted taint object that gives the new array an identity, and a store of a tainted value replaces every copy of that array reference in the state (stack, locals, arguments) with the combined taint, so `return new[] { arg }` summarizes as returning `arg`. Each dequeued state belongs to its step alone, so successors are copied for all but the last, which takes the state over.

Data-flow IL nodes from dependency assemblies carry `Properties["scope"] = "dependency"` (`DependencyAssemblies`: built from source or a `project` library in the nearest `.deps.json` is application code, anything else in that build output is a dependency, restore metadata by whole assembly name or a project's `HintPath` to the file decides when no `.deps.json` exists, and a single-file target is always the application). A slice whose every node has it is `Scope: dependency` with severity capped at low, and package and dangerous-API reachability built only from such evidence is Low confidence. Package reachability is Medium when the calls of the application lead to the package method that holds the evidence (`AnalyzedAssembly.CalledMethods`), which tells a package used through another package from an unused one. A controller of a package keeps application scope when the application serves it (`ServedPackages`): the SDK's `ApplicationPartAttribute` names the package and the application calls `MapControllers` or one of its relatives.

A built tree holds a copy of every referenced project's assembly, and in test and executable outputs of every package's, in the output of each project that references it. Both IL passes, data flow and the `methods` call graph, analyze each distinct file once (`AssemblyCopies`, issue #83), so a flow through a library that an app and its test project reference is one slice, not three, and a binaries-only scan lists each call site once. Candidates that share a length and a module version id (read from the metadata the managed-assembly probe opens anyway) are hashed, and only files whose SHA-256 also matches are byte-identical copies: the id alone would let a patched file hide behind a clean one, and Debug and Release or per-target builds are distinct files that are all analyzed. A ReadyToRun image keeps its build's metadata and IL, module version id included, in a file of other bytes, so distinct files that share an id and are IL-only or ReadyToRun (the `RTR` signature in the managed native header) are compared by IL content: the metadata with the RVA columns of `MethodDef` and `FieldRVA` zeroed (the only metadata a ReadyToRun compiler rewrites), each method body in metadata order, the data of every field with an RVA (sized from its type; an unsized one disables the comparison), the managed resources and the entry point token. A mixed-mode file's native code is its own and never takes part. The analyzed copy is the one with a PDB beside it, then one inside the directory of a project that builds it (its own output, whose packages its purls resolve in), then an IL-only file over a ReadyToRun image, then the first in tree order, so the choice never depends on the order the file system lists files in. Copies are classified together: the application's when any copy is, else a dependency when any copy's output or the restore metadata names one. A diagnostic lists the copies and the file analyzed for each. The methods inventory keeps one copy per assembly identity, the first it meets; the call graph maps its methods onto the analyzed copy (same metadata, same tokens) so call records keep their known identities.

The data-flow IL pass is independent of the order it reads files and methods in. Every assembly is opened once for the pass. Method summaries are built for every assembly before any body is analyzed, in callee-first order (a depth-first post-order over the assemblies' `AssemblyReference` names, ties and cycles broken by input order), and a method is summarized again when a summary it asked for, found or not, was added or changed (`RevisitQueue`, `AssemblyRounds.cs`). After every body was analyzed once, a body is analyzed again when a field it read became tainted since, lost a sanitizer or gained a kind of taint; another source or path does not bring it back, because a flow is reported from the first source of its value. Methods come back in assembly and token order, sweep after sweep, until nothing they read changes, and `RevisitLimit` leaves a method alone once its visits have cost a fixed amount of work, which `Diagnostics` then says. A stored field is a step of its own, a node of kind `Field`, so its stores and its readers need one edge each and not one for every pair, and a store analyzed after a reader still shows in what the reader's value has passed (`AssemblyFieldTaints.cs`). A local that is assigned on many paths has no such step: it has an edge from each assignment to each use. Field taints are keyed by the declaring assembly's simple name and the field symbol: the assembly of a `FieldDefinition` is the analyzed one, and a `MemberReference`'s is its parent type's resolution scope (through nested types and generic instantiations). The symbol alone named a compiler-generated field such as `<>c.<>9__0_0` in every assembly, and a taint stored in one package's lambda cache reached readers in another.

Assembly application scoping from `.deps.json` is best-effort. Malformed library entries, including null `type` values, should not fail analysis. Reachability confidence treats generated-state-machine and delegate-target evidence as direct observations because they are derived from IL or Roslyn semantics even though the edge is normalized to user code or callback targets.

The methods inventory (`AssemblyInventory`) reads each assembly identity once, but not from whichever copy a directory walk meets first (issue #111): the runtime type loader resolves a type's references from the copy's own directory, a class library's `bin/` lacks its packages, and the types that need one fail to load there. A copy that cannot give every member is compared with the other files of the identity in `AssemblyCopies` order: the first complete copy wins, and otherwise a copy replaces the first one only when it reads more. Each member is read on its own, and every file left out or read in part is named in a `Diagnostics` line that starts with `Assembly inventory:` (issue #196). Only copies whose directory holds a reference the first load could not find are read again, so a missing shared framework costs no extra reads, so the method set depends on the files and not on directory names. Alternatives were rejected: resolving missing references from other directories of the tree or from the NuGet cache would make the loaded version depend on which directory is probed first and could load a package version the output never shipped, and ranking by 'the copy beside a deps.json' alone cannot know that a type loads. Load contexts stay per directory (issue #76), created on demand for an alternative copy and released with the rest, and the probe root is the scanned directory (not its parent, which was the current directory for `--path .`).

Assembly file discovery and application scoping are centralized in `AssemblyScope`, which asks the same `DependencyAssemblies` classification the data-flow pass uses (nearest `.deps.json` at or above the assembly, else restore metadata, else the package repository folder the file sits in, issue #160, else a project's `HintPath` to it, and a project built from source is always the application's) and falls back to the application-name heuristic only for an assembly nothing names (issue #107; a root `.deps.json` is no longer required, and a copy of one changes nothing). Methods and the assembly call graph drop dependency assemblies; the data-flow pass keeps them (`includeDependencies`) and tags their nodes. `DependencyFlowScope` (`--dependency-flows all|reachable`, `DOSAI_DEPENDENCY_FLOWS`) lets the data-flow pass interpret only the dependency methods that application code reaches (`MarkReachedDependencyMethods`: call, `newobj` and `ldftn` targets matched by open member name, static constructors of reached types, and the stores of fields that reached code reads; overrides are not followed because the interpreter's summary lookup never is; no pruning when no application assembly is among the files). A built source tree defaults to `all`, which keeps every package flow as issue #78 specified, and an assembly-only input defaults to `reachable` (`DependencyFlowScope.For`). The assembly call graph path folds source-file detection into the same recursive enumeration used to collect candidate assemblies, and methods identity enrichment reuses the source-mode result from source enumeration instead of walking the filesystem again.

Assembly inspection loads the files of each inspected directory through one shared `InspectionAssemblyLoadContext`, released after that directory's last file rather than per assembly (issue #76). Loading stays by value — `LoadFromStream` under `FileShare.ReadWrite | FileShare.Delete` with the stream closed as soon as the load returns — so inspected files remain deletable and replaceable during and after the scan on every OS. An assembly loaded by path would stay locked on Windows until its context has been collected, and `Unload` only starts that. A context keeps everything it loaded in memory until it is unloaded, so the contexts that are left when the inspection ends or fails are unloaded in a `finally`: the MCP server scans many trees in one process. Sharing removes the redundant dependency loads: a per-assembly context reloaded every shared dependency once per inspected file, and on Windows each in-memory load pays an `AmsiScanBuffer` scan (on the OrchardCore web-app corpus this phase loaded 6,048 assemblies per run where 542 suffice, and warm inspection dropped by the difference). Sharing is keyed by directory on purpose: a dependency reference probes its own directory first, so two directories that each carry a private build of the same dependency still resolve to their own copy, exactly as a per-assembly context would. `System.Reflection.MetadataLoadContext` was evaluated for the same problem and rejected: its metadata-only loading needs no AMSI scan, but it renders `Type.FullName` as null where the runtime loader returns a name, orders `GetInterfaces` and named attribute arguments differently, surfaces pseudo-custom attributes the runtime hides, and measured slower than the runtime loader on the same corpus — five byte-identity rewrites for a performance loss.

## Endpoint extraction

Endpoints come from the framework providers, which read them from the compilation's symbols. For C# and Visual Basic MVC controllers alike, the MVC provider (`aspnetcore-mvc`) reads the class `[Route]`, the verb attributes (`HttpGet`, `HttpPost`, `HttpPut`, `HttpDelete`, `HttpPatch`, `HttpHead`, `HttpOptions`, `AcceptVerbs`) and the actions a controller inherits from its base (issue #170), and a tree whose compilation binds nothing still gets its controllers by the `*Controller` name rule. The minimal API provider reads the `Map*` registrations of C# (`MapGet`, `MapPost`, `MapPut`, `MapDelete`, `MapPatch`, `MapMethods`).

`ApiEndpointAnalyzer` is the syntax-only remainder. It needs no semantic binding and keeps the rows no provider owns: a Visual Basic route or HTTP attribute on a type that is no controller, and every attribute row of a tree for which the providers emit no endpoint. Where a provider endpoint names the same method on the same type in the same file, the provider's row replaces the syntax-only one (`ApiEndpointAnalyzer.WithoutFrameworkCoverage`), so a controller's action is never listed twice.

The conventional route registrations (`MapControllerRoute`, `MapRoute`, `MapDefaultControllerRoute`, `MapAreaControllerRoute`) are read from C# only. A Visual Basic project that registers them in VB gets its attribute-routed actions and no rows for its conventional ones.

Endpoint entries are emitted in the default `methods` JSON under `ApiEndpoints`, each with `RawUrls`, the absolute URLs found in its file. The provider models and their best-effort areas are described in [frameworks](frameworks.md).

## Graph exporters

Call graph and data-flow graph exporters produce:

- Mermaid: human-readable quick diagrams
- GraphML: yEd/Gephi/NetworkX-friendly XML
- GEXF: Gephi-friendly XML

GraphML/GEXF include PURL metadata where available.

All six exporter formats (`CallGraphExporter`/`DataFlowExporter` x mermaid/graphml/gexf) render into a `TextWriter`; the historical string overloads wrap a `StringWriter` and stay for tests and in-memory callers. The CLI writes every graph sidecar and graph export through a `StreamWriter` over the target file, and the crypto command serializes both its formats straight to a `FileStream` - none of these outputs is ever materialised as one contiguous string anymore. That mattered twice (issue #75): the crypto JSON of a large tree passed the .NET array limit inside `System.Text.Json`'s pooled buffer and crashed the command with `OutOfMemoryException`, and multi-hundred-megabyte graph strings needlessly bounded peak memory. The writer path produces byte-identical files to `File.WriteAllText(Export(...))` (same UTF-8 no-BOM encoding, same newlines); `GraphExporters_TextWriterOverloads_WriteTheStringOverloadsBytesExactly` and `CryptoExport_StreamPathIsByteIdenticalToTheStringPath` guard that equivalence.

The crypto output's size is bounded further by `--crypto-dataflows full|slices|none` (default `full`): the correlation that stamps `DataFlowSliceIds` onto materials, operations, and findings always runs, and the detail level then decides how much of the data-flow graph is retained on the result for serialization - `slices` keeps only slice-referenced nodes and edges (with the nested statistics recomputed over what is retained) and prunes every other id list inside `CryptoDataFlows` to the retained graph (`PackageReachability`/`DangerousApiReachability` entries left with no id evidence are dropped; weakness and exploit-chain node refs are nulled, findings kept; `SanitizedFlows` keep retained sources), `none` drops `CryptoDataFlows` entirely while keeping the slice-id properties and `Statistics.CryptoDataFlowSliceCount` (captured before the drop). Consumers that read only `Assets`/`Operations`/`Materials` - cdxgen - should pass `none`; their Node-side reader cannot parse files past the ~512 MB string limit, which used to silently discard every dosai crypto component on large trees. The detail applies to the JSON only: `CryptoAnalyzer.ApplyDataFlowDetail` is a separate step the CLI runs after writing graph sidecars, so sidecars always carry the full graph.

The methods output has the same shape of bound in `--sections` (issue #96), implemented at the serializer contract instead of on the result: `MethodsSections` reads the valid section names from the `MethodsSlice` contract itself, and a copy of the methods options removes the omitted properties through a `JsonTypeInfo` modifier. Removing properties keeps `ParallelJsonWriter`'s plain-object fast path (a `ShouldSerialize` predicate would route the whole document through the single-threaded serializer), and the slice `WriteMethods` returns stays complete so `--callgraph-format` exports the full graph whatever the selection. `Metadata.OmittedSections` carries the omission to consumers; its property-level ignore condition makes `AnalysisMetadata` a non-plain object for the writer, which sends that one (small) object through the serializer whole - `ParallelJsonWriter_FilteredMethodsSectionsContract_IsByteIdenticalToTheSerializerForEveryWorkerCount` guards both paths.

Two independent guards keep the streaming writers honest (a dropped closing quote in the data-flow Mermaid labels survived the first version, which had compared the new code with itself): `Dosai.Tests/GraphExportReference.cs` is a verbatim copy of the 7292446 exporter implementations compared byte-for-byte over nasty labels, dangling endpoints and reachability facts, and `Dosai.Tests/Goldens/` holds CLI-produced bytes from the 7292446 build for all six formats plus the CycloneDX golden (per-run values masked).

## Reachability and dead code

The reachability analyzer runs once over the merged call graph. It performs a bounded forward BFS per entry point (every visited node records which entry points reached it, capped at 16 with an exact `Reachable` flag that never saturates), computes minimum depth, fan-in and fan-out, and Tarjan strongly-connected components for recursion clusters. Bucketed forward-reachable sizes are computed on the SCC condensation in reverse topological order so large graphs stay cheap: a bucket only distinguishes counts up to 1,000, so each component keeps the components it reaches only until their node count passes that cap. Graphs too large for the per-component bitsets the condensation used to allocate keep the budgeted per-node walk and its diagnostics.

Every one of these walks runs over a dense integer graph built once from the sorted edge list (ids mapped to ints, forward rows in edge order), with per-walk stamps instead of id-keyed hash sets; the entry-point walks run on the worker team and fold into the facts in entry-point order, so the result is the same for any worker count. On a full `dotnet/runtime` scan (768k nodes, 2.36M collapsed edges, 1,521 entry points) this took the computation from about 44 s to 1.5 s with byte-identical output.

The dead-code report lists source-declared methods and constructors that no entry point reaches and that no keep-alive evidence protects. Keep-alive evidence is reflection or DI/framework-model usage that proves runtime callability: an `AddSingleton<Foo>()` registration, an `Activator.CreateInstance` target, or a `typeof(T).GetMethod(...)` receiver. The report is empty for assembly-only inputs and is suppressed entirely, with a diagnostic, when the reachability budget was exhausted, because an unvisited node is then unknown rather than unreachable.

Crypto analysis consumes the same index: a reachability claim requires a graph path, and the older whole-file fallback is gated off with a diagnostic naming the file.

## PURL enrichment

`PackageUrlResolver` reads, in order of trust:

- `project.assets.json` and `*.deps.json` (restore/build output)
- `packages.lock.json` and `paket.lock` (lock files)
- `packages.config` (legacy)
- direct `.csproj` `<PackageReference>` entries (unrestored trees, lowest confidence)

It maps package libraries and compile/runtime assets to NuGet PURLs such as:

```text
pkg:nuget/Microsoft.Data.SqlClient@5.1.1
```

Resolution uses:

1. assembly/module name
2. compile/runtime DLL asset name
3. package name
4. namespace/type/symbol prefix matching

Every record resolves in its own project (the project its file belongs to), so projects that restore different versions of a package each keep theirs; version splits across projects and disagreements between one project's sources are reported in the output's `Diagnostics`, and `ResolutionFacts` exposes which source and project produced each purl (name, version, purl, source, confidence, project). PURLs are best-effort and never fail analysis.

## Weakness candidate model

Weakness candidates are generated from sink categories. Each candidate includes:

- kind and CWE mapping where applicable;
- severity (`info`, `low`, `medium`, `high`) and confidence with confidence reasons;
- source/sink location;
- slice id;
- route/entrypoint when known;
- PURLs and evidence strings.

Severity defaults by sink category (injection primitives are `high`, exposure classes are `medium`, log and ReDoS are `low`); a sink pattern's optional `Severity` field overrides the default, and a slice whose source's or whose sink's pattern is Low-confidence carries that `Low` confidence and is demoted one rank (issue #167), so heuristic matches cannot trip a high-severity gate on their own. Confidence remains deliberately simple and explainable:

- `High` when the flow is tied to an entrypoint and a sink node.
- `Medium` when the sink is clear but entrypoint correlation is absent.
- `Low` for weaker evidence.

Catastrophically-backtracking literal regexes (`new Regex("(a+)*$")`, `[GeneratedRegex("literal")]`) are additionally detected statically as ReDoS candidates (CWE-1333); `RegexOptions.NonBacktracking` and an explicit match timeout suppress the finding, and overlong patterns get a review-needed diagnostic instead of a silent skip.

Switches over C# 15 unions get two review findings, recorded by the source data-flow walker as it visits each switch, so no extra pass over the trees is needed. A union is a struct, so `default`, an uninitialized field or array element, or a deserialized empty value is a union whose `Value` is null. A switch expression that names every case type compiles without warning, yet that empty union matches none of its arms and throws `SwitchExpressionException`.

`UnionSwitchWithoutNullArm` (CWE-248) reports a switch expression with a union position where every unguarded arm rejects the empty union. The position is the switched value itself (`value` in the evidence) or a union inside it: a tuple or positional element (`#0`, `#1`, ...) or a member chain (`Owner.Pet`, the same for `{ Owner: { Pet: p } }` and `{ Owner.Pet: p }`). A pattern matches the empty union when it is a `null` constant, a discard, a `var` pattern or an empty property pattern `{ }`, and rejects it when it tests a case value (a type, declaration, relational, constant or list pattern); `not`, `or` and `and` combine those answers, so `not (Cat or null)` rejects it and `not Cat` matches it. An arm that does not test the position, or tests it with a pattern not listed here, counts as letting the empty union through, so every report is a value that does throw. The documented guard is a `null` arm (`(null, _)`, `{ Owner.Pet: null }` for an inner position) rather than a discard, because a discard also hides a case added to the union later.

Switch statements get no exhaustiveness check from the compiler, so `UnionSwitchMissingCase` (CWE-478) reports a switch statement over a union with no `default` clause where some case type is not accepted in full by the unguarded clauses; its evidence names those case types. A clause accepts a whole case type when it is a discard, `var`, `{ }` or `not null`, a type or declaration pattern for the case type or one of its base types or interfaces, a positional or property pattern whose every subpattern is a discard or `var`, or a negation of a pattern that accepts none of the case's values. For an integral, `char` or `bool` case type the values accepted by relational and constant patterns across all clauses are added up, so `case < 0:` with `case >= 0:` covers `int` and `case true:` with `case false:` covers `bool`, while `< 0` with `> 0` leaves out zero. A union nested inside the switched value is not checked in a statement: a statement that skips it does nothing rather than throwing.

Case types are read the way the compiler reads them (`UnionShapes.CaseTypes`): public single-parameter constructors, then the static `Create` methods of an implemented `IUnionMembers` interface. Both findings are `low` severity in category `union-switch`; confidence is `Medium` when the switched value carries data from a source (the source's category is the finding's `SourceCategory`) and `Low` otherwise. Locations carry the scan-relative path (`src/Program.cs:12:9`; the file name alone when the scan root is the file), so two files of one name stay apart in `diff`, and a suppression `file` matches either the path or the bare file name. Ids are content-derived like the framework findings below (`union-switch-<kind>-<path>-<line>`, with a counter only for a second switch of one kind on one line), and the text report lists these findings, like ReDoS candidates, under "Other weakness candidates". Compiled code is not checked: in IL a union switch is a chain of type tests with no record of which arms the source declared. Security findings derived from framework metadata (endpoint security, MCP transport integrity, configuration security) use content-derived ids (kind, file, and line) so they stay stable across diffs.

## Scaling and memory

The phases below order how a `methods` run spends time and memory on very large trees
(issue #65 measured `dotnet/runtime`-scale scans; the numbers there: parsing 1/6 of the run,
the dispatch index and the per-file symbol loop most of the rest, and a long graph-assembly
tail after symbol analysis had finished during which the heap kept climbing):

- **Graph assembly allocates no key strings.** Call-site de-duplication and the canonical
  edge/node orderings run through `GraphAssembly`: an `EdgeSiteKey` struct (source, target,
  file, line, column, call-type tag, evidence-kind tag) replaces one concatenated
  ~200-byte string per edge, and stable in-place sorts (runs sorted on the worker team, then
  merged along merge paths with the left run first on ties, so the order is the sequential
  stable sort's) replace `OrderBy` chains. At millions of edges the old key
  strings alone were gigabytes of garbage allocated exactly in the tail, and duplicate call
  sites used to allocate their edge object before the de-duplication discarded it - dedup now
  happens on the call record before the edge exists. String legs compare by reference first
  (ids rendered through the `SourceRenderCache` and per-file names are single instances) and
  fall back to ordinal comparison, so keys built from non-pooled strings behave exactly like
  the concatenated form.
- **The compilations are released before the IL phase.** Framework analysis and the security
  analyzer - the only compilation consumers - run immediately after source analysis, inside
  one helper (`AnalyzeSourcesAndFrameworks`) that returns only their results; the syntax trees
  (the largest object the pipeline ever holds) and the framework context's per-file text cache
  are unreachable once it returns, before the assembly call graph, enrichment, reachability
  and serialization, instead of surviving behind those phases. The helper frame is the
  mechanism: a local in the once-run slice builder stays reported live until it returns (it
  runs at Tier-0, and the security-analysis lambda captured the context into a closure), so
  reassigning one did not free anything. `GetMethodsSlice_ReleasesSourceCompilationsBeforeTheIlPhase`
  checks the compilations themselves through weak references. On the issue's
  112k-file tree this is what moves the memory wall out of the run's way: the death happened
  entering `assembly-call-graph` with tens of GB still pinned by trees.
- **Per-file collectors and dispatch indexes are dropped as soon as they are merged**, so the
  per-file list backing arrays - a near-copy of every record collected - do not sit next to
  the merged graph until the method returns.
- **Server GC.** Parse, the dispatch index and the symbol loop all run on a worker team; with
  the previous workstation-GC default a single GC thread fell behind a dozen allocating
  workers (visible as CPU collapsing to one core "while the GC was under pressure"). Server
  GC keeps reclamation parallel to allocation. On .NET 9 and later it runs with dynamic heap
  count adaptation (DATAS) by default, so small scans do not pay for one heap per core;
  `DOTNET_gcServer=0` restores workstation GC for a host that needs it. The peak working set
  is set during symbol analysis, where a large share of the heap is garbage the server GC has
  not yet collected; a host short on memory can trade time for it with
  `DOTNET_GCConserveMemory=7` (on `dotnet/runtime`: 20.8 GB peak to 17.0 GB, about 7% more
  time; lower levels made no difference there).
- `DOSAI_DEBUG_GC=1` forces a full compacting collection before each `--debug` phase-end heap
  read, so heap figures compare runs without GC-timing noise.
- **No phase after source analysis runs a per-item loop on one thread.** Package-URL
  enrichment resolves its lists in chunks on the worker team (the resolver only reads its
  tables and probes them by span), the F#, R and C/C++ frontends analyze files on the team
  and append results in file order, and the framework providers no longer walk every syntax
  tree per node kind: declarations come from a walk that skips statements and expressions,
  and invocation loops skip trees whose invocations carry none of the names they act on. On
  `dotnet/runtime` these took enrichment from 4.8 s to 0.9 s, the frontends from 7.3 s to
  2.6 s and framework analysis from 44 s to 11 s, with byte-identical output.
- **The output is serialized on the worker team.** One serializer call over the whole slice
  ran on one core for the entire phase. `ParallelJsonWriter` writes the slice's top levels from
  the serializer's own contract and hands each large list to the workers in chunks, appending
  the chunks in order straight to the file; the bytes are identical to the single call's, and
  memory stays at a few chunks per worker.

## Current limitations

- Data-flow is intraprocedural with fixpoint summaries for parameter-to-return, parameter-to-sink, and ref/out callees; deep object graphs and unmodeled helpers can still hide flows.
- Generic type flow is decoded for common metadata signatures; instantiated-generic call graph nodes are normalized onto source original definitions, but taint is not substituted through every runtime construction.
- Sanitizers are pattern-driven and can stop propagation or suppress validated branches, but custom validation logic may require project-specific patterns.
- Endpoint extraction is intentionally syntax-based and may capture routes from non-runtime code.
- PURL attribution is package-asset and lock/config based; projects whose dependencies appear in no readable source cannot always be attributed.

## Recommended engineering next steps

1. Cache Roslyn compilations and PURL resolver indexes for large monorepos.
2. Extend alias modeling for complex object graphs beyond collections and indexer stores.
3. Extend the CycloneDX CBOM surface with PURL-linked slice properties and SARIF export.
