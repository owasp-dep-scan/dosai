# AGENTS.md

Guidance for AI coding agents working on Dosai.

## Project overview

Dosai is a .NET source and assembly inspection tool. The main project is `Dosai/Dosai.csproj`; tests live in `Dosai.Tests` and test fixtures in `Dosai.TestData`.

Primary commands:

```bash
dotnet build ./Dosai.sln

dotnet test ./Dosai.sln
```

## Important source files

| File                                            | Purpose                                                            |
| ----------------------------------------------- | ------------------------------------------------------------------ |
| `Dosai/Dosai.cs`                                | Main methods/source/callgraph extraction pipeline                  |
| `Dosai/DataFlow/DataFlow.cs`                    | Data-flow patterns, DTOs, Roslyn operation walker, slicing logic   |
| `Dosai/Reports/DataFlowExporter.cs`             | Mermaid/GraphML/GEXF data-flow export                              |
| `Dosai/Reports/CallGraphExporter.cs`            | Mermaid/GraphML/GEXF call graph export                             |
| `Dosai/Frameworks/ApiEndpoint.cs`               | API route and URL extraction                                       |
| `Dosai/References/PackageUrlResolver.cs`        | NuGet PURL enrichment from assets/deps files                       |
| `Dosai/Crypto/CryptoAnalysis.cs`                | Crypto assets, misuse, reachability, and CBOM evidence             |
| `Dosai/DataFlow/DataFlowAssembly.cs`            | IL-based data-flow reconstruction for assembly-only inputs         |
| `Dosai/DataFlow/OperandSafeMembers.cs`          | Calls whose exceptions cannot hold their operands, for both passes |
| `Dosai/Assemblies/AssemblyInventory.cs`         | Assembly inventory of `methods`, its choice of copy and its losses |
| `Dosai/CallGraphs/AssemblyCallGraphAnalyzer.cs` | IL call graph, delegate targets, dispatch resolution               |
| `Dosai/Source/LanguageFrontendAnalyzer.cs`      | F#, R, and VC++/C/C++ frontends                                    |
| `Dosai/Reports/Transparency.cs`                 | Derived review facts, agent context, reports, diffs                |
| `Dosai/CommandLine.cs`                          | CLI commands and options                                           |
| `Dosai.Tests/DosaiTests.cs`                     | Unit/integration tests                                             |
| `Dosai/Source/CSharpSourceParser.cs`            | Single C# parse entry point and language-version policy            |
| `Dosai/Source/UnionShapes.cs`                   | C# 15 union case types and union switch review checks              |

## Changing what a report says

- Fix a decision in every place that makes it. Search first for the other code that decides the
  same thing: the other commands (`methods`, `dataflows`, `crypto`), the source pass and the
  assembly passes, C#, Visual Basic and F#, a call record and its edge. Move the decision into one
  function that they all call, and give the reason in the commit message when one of them has to
  differ. The data-flow pass lacked the mapping from `MoveNext` to its async method that the call
  graph already had (issue #84).
- When a search of the source can find a second copy of such a decision, add a test that fails on
  one, as `ConfinedReadGuardTests` and `IlMethodBodyGuardTests` do.
- Decide from what the code binds to: the symbol, its metadata or the file it comes from. Let a
  name, a prefix or a regex over a line decide only where nothing binds, and give that result a
  lower confidence. An enum member named `Main` became the entry point (issue #166).
- Test a new key or id with two members it must keep apart, such as two overloads or two classes
  with the same name. `Run(int)` and `Run(ref int)` had one id (issue #164).
- Keep per project what the build decides per project: the target framework, the language version,
  usings, aliases, package versions and routes. Test with two projects that differ in it, and
  check that each gets the rows it gets when it is scanned alone. One project's implicit usings
  made a type name in another project ambiguous, and the calls on that type did not bind
  (issue #110).
- The projects of one target family share a compilation. When that gives a project another answer
  than it has alone, say so in a diagnostic.
- Run every case an issue names on `main` and on your branch, the variants in its text as well as
  its reproduction. Then try those of these that the change can affect and the issue leaves out:
  an unbuilt, a restored and a built tree, the build output alone, a second project with another
  target framework, C#, Visual Basic, F# and Razor files, both `--dependency-flows` modes, and
  other ways to write the same code.
- For each condition a fix adds or changes, run a case that was right before and that the
  condition now reaches.
- Compare the reports of `main` and of your branch on a built application, such as one that
  `Dosai.Tests/Corpus/setup.sh` fetches, and explain in the pull request each kind of row that is
  gone, new or changed. Ids such as `dfn1` come from a counter, so replace each with the path,
  line, column and symbol it points at before you compare.
- Before you remove or narrow a guard, a `catch` or a fallback, find the commit that added it with
  `git log -S` or `git blame`, and read why.
- Report what was left out. Code that skips a call, a type, a file or a flow of the scanned
  application, or stops at a limit, counts it in `Diagnostics` in every command it affects. A
  limit of 512 unresolved calls per file could hide a vulnerable package, and the diagnostic did
  not say that calls were dropped (GHSA-wchq-qmxx-w7c6).
- Before a diagnostic gives advice, follow the advice on the fixture and check that it helps
  (issue #146).
- Let a broken input cost only itself. Catch around the smallest part that can fail, such as one
  call, one method or one file that cannot be parsed. Test with a broken input beside a good one,
  whose rows must still be there (issue #64).

## Reading an untrusted tree

- Assume that any file in the scanned tree was written to attack or mislead the scan. Read
  docs/THREAT_MODEL.md before a change that reads a file of the tree, writes a file, starts a
  program or runs a regex over the tree's text.
- Start a child process only with a path from `SafeProcess`, and pass it the excluded roots, as
  `BuildPreparation` does (GHSA-8rm8-w5gm-mfc7, GHSA-vgqx-7wfc-vqv7).

## Testing a change

- See the test of a fix fail on the code without the fix, and read why it fails. A test that keeps
  a right case right passes there, so break the code it guards once and see it fail.
- Give a case that expects no row or no flow a twin that has one, in a tree of its own. A call
  that does not bind can give the same empty answer.
- Take what a report should say from the build, the running program or the framework's
  documentation, not from an earlier report.
- When a change affects which calls `methods` finds in the `.cs` files of a built project, add a
  case under `Dosai.Tests/BuildReference/Cases`. `Dosai.Tests/BuildReference/README.md` says which
  rows are compared.
- Use a file that the real tool wrote as the fixture for `project.assets.json`, `*.deps.json` or
  any other generated file, or copy its structure from one. A handwritten assets file had
  `frameworks` at the root, where restore does not write it, and the test passed without the file
  (issue #116).
- Give every fix a test that runs in CI. A test that reads the applications from
  `Dosai.Tests/Corpus/setup.sh` is skipped there, because no job runs that script.
- Test what the documentation and the comments promise, with the case most likely to break it
  (issue #162).
- Correct a comment, or a sentence in `docs/` or in this file, that the change makes false in the
  same commit.

## Keeping the code easy to read and change

People maintain this code too. Someone who sees a file for the first time should be able to read,
review and change it without an agent.

- Keep a new method short enough to read whole, about 50 lines at most. Move each step of a longer
  one to a method whose name says what the step does. Do the same with a step that you add
  to a method that is already too long, such as `GetSourceMethods`, and add only the call there.
- Name a type, method or variable for what it means to the code that uses it, and rename it in the
  same commit when that changes. Name a `bool` for what is true, as `IsSingleFamily` does.
- Write a comment only for what the code cannot show, such as a limit that Roslyn sets or why a
  simpler line would be wrong. A few lines are enough. How the problem was found, what was
  measured and what else was tried belong in the commit message or in `docs/`.
- Write the plain version first, within the limits of the data-flow performance notes below. When a
  measurement shows that it is too slow, put the faster one in a small type whose name says what
  it does, and test it against the plain version, as `ReachabilityEquivalenceTests.cs` does.
- Before you write a helper, search for code that already does the same, and share it.
- Put a new type that is not nested in a file named after it, and call a new analysis or provider
  from the pipeline. `DataFlow.cs`, `Dosai.cs` and `DataFlowAssembly.cs` are too long to read
  whole. Add to them only what cannot stand on its own.
- Group values that belong together in a record when a method would take more than seven parameters
  or return more than three values.
- Write the parameter's name at a literal `true` or `false` argument. When a `bool` parameter
  chooses between two behaviours, use an enum or two methods instead.
- Break a line before it passes 120 characters.
- Give each new kind of input one reader that every pass calls, the way method bodies have
  `IlMethodBody.Read`.
- Leave the rest of the structure as it is. The static classes stay static, and code that the
  change does not need stays where it is.

## Keeping the tests easy to read

- Let a person see the whole case in the test: the source it scans, the one call it tests and the
  result it expects. Keep only the lines of source that the case needs.
- Name a test file and its class for what they test, and write the issue number in a comment. Add a
  case to the file that already tests the same thing, whichever issue or review it comes from.
- Make a temporary tree with `TempTree` and a build with `EmitFixture`. Put what a second test
  class needs in such a shared file instead of copying it.
- Test one thing in each test, and compare values with `Assert.Equal`, `Assert.Single` or
  `Assert.Contains`. A failed `Assert.True` does not show what the report held. Give it a message
  when none of the others fits.
- Test a pass through its own entry point and assert on what it returns. Run a whole command in a
  test only when the command is what the test is about.

## Coding expectations

- Prefer Roslyn `IOperation` over syntax-only analysis when semantic accuracy matters.
- Parse C# only through `CSharpSourceParser.Parse`. Analyzed source may use a newer language
  version than the referenced compiler's default, and a parse error silently drops the file from
  every result, so the accepted language version stays a single decision per compilation plan.
  Roslyn rejects one compilation whose trees carry different language versions, so
  `SourceFamilies.PartitionSources` makes one plan per target family (plus one for file-based
  apps and loose top-level-statements snippets) and every tree of a plan parses at one version:
  the highest over the projects whose files the plan analyzes and the projects bridged into it
  (`LanguageVersionDetection.OwnVersion` per file; callers parse with
  `PartitionPlan.ParseVersion`). A tree never parses below its own project's version, because
  below C# 9 `record` is an identifier and below C# 14 an `extension` block is no declaration, so
  a lower parse changes the tree's shape and loses the calls into it. A bridged file whose
  receiving version equals its home tree's reuses that tree, any other is parsed again on the
  worker team (`SourceFamilies.CompilationTrees`, `CSharpSourceParser.AtLanguageVersion`), and
  bridged trees are never analyzed there. The app plan binds the modern base of its own target,
  bridges only the projects its `#:project` directives name, never raises a family's version and
  takes no Visual Basic. A path can name several tree instances: identify a file by path, never
  by tree reference, and read the analyzed tree from the file's home compilation
  (`CSharpHomeByPath`). Under a confinement scope the above-root `Directory.Build` lookup stops
  at the confined root. The parser also
  enables the `FileBasedProgram` feature so file-based app `#:` directives parse as trivia;
  `#:package` lines surface as dependencies in `GetSourceMethods`, and an exact
  `#:package Id@Version` (or F# `#r "nuget: Id, Version"`) pins its purl through
  `Dependency.DeclaredPurl`, ahead of the restore tables: a script restores outside the tree.
- Conditional compilation resolves against preprocessor symbols derived from the analyzed
  project's detected target framework (`TargetFrameworkDetection.ForFile` feeding the per-file
  `CSharpSourceParser` parse options and the F# line frontend's `#if`/`#elif` tracking). A file
  resolves against its nearest project (`.csproj` for C#, `.fsproj` for F#) at or above it
  within the scan root - that project's own target, else the nearest `Directory.Build.props`,
  else `Directory.Build.targets` - and against the scan root's detection when it sits outside
  every project or its project's target is an MSBuild property reference. MSBuild files are
  read through `MsBuildImports` (issue #117): `<Import Project="...">` is followed wherever a
  property or item is read, so a `TargetFramework` set only in an imported file is seen.
  Relative import paths resolve against the importing file's directory (both separators on
  every OS), the reserved `MSBuildThisFile*`/`MSBuildProjectDirectory` properties and the two
  directory-chaining property functions (`GetPathOfFileAbove`, `GetDirectoryNameOfFileAbove`)
  are expanded, and imports are followed only inside the scan root and outside build-output
  directories - anything else, and any unresolved property or wildcard, is skipped with a
  diagnostic (SDK, MSBuild-toolset and build-output imports are skipped silently). Import
  diagnostics come from `MsBuildImports.DiagnosticsFor`, a pass over every project and
  Directory.Build file of the tree, never from a list the readers fill as they run: readers
  expand on the worker team, and the report must not depend on which ran first. An `Exists(...)` condition is evaluated; any other condition is followed but
  marks what it brings as conditioned. Each
  detected TFM contributes what its own build defines (`net8.0` -> `NET`, `NET8_0`, the
  `NET5_0_OR_GREATER` chain, the `NETCOREAPP` family; `netstandard2.0` and `net472` -> their
  families), a multi-target project resolves to one representative target (the most modern it
  declares - never the union of all of them, which would hide every `#if !SYMBOL` arm), and with
  no detectable TFM the fallback is the historical `FrameworkPreprocessorDefines.ModernNet` set
  (`NET`, `NET11_0`, the modern chain) so bare-directory scans behave as before. Detected TFMs
  surface in `Metadata.TargetFrameworks`, the root-wide representative as
  `Metadata.GuardTargetFramework`, each project's decision on a multi-project tree in
  `Metadata.ProjectGuardTargetFrameworks`, and the fallback appends a `Diagnostics` note. `DEBUG`/`TRACE` stay undefined - a
  Release-shaped build. The F# frontend also ignores `#:`-prefixed lines (FS-1337). Bump the
  ceiling with `TargetFramework`.
- Never leave an inspected file locked. Metadata readers open with
  `FileShare.ReadWrite | FileShare.Delete`, and inspected assemblies are loaded by value
  (`InspectionAssemblyLoadContext`), because a mapped path stays locked on Windows for the
  process lifetime even after a collectible context is unloaded. One context is shared by
  every inspected file of a directory and released after that directory's last file (issue
  #76): a per-assembly context reloaded each shared dependency once per inspected assembly,
  and on Windows every `LoadFromStream` pays an `AmsiScanBuffer` call. Sharing changes how
  many times an assembly loads, never which file a reference resolves to (dependencies
  probe their own directory first, so keep the cache keyed by directory, not one context
  for the whole tree). A live context holds by-value copies of everything its directory
  loaded, so contexts are released in a `finally` as well as after their directory's last
  file: a collectible context stays rooted until `Unload`, and the MCP server scans many
  trees in one process.
- Never hand a reference assembly (`ReferenceAssemblyAttribute`) to the runtime loader:
  `InspectionAssemblyLoadContext.LoadWithoutLockingFile` refuses it in managed code with the
  runtime's own exception (`ReferenceAssemblyImage`). The runtime registers the image in a
  collectible context's binder before rejecting it, a later by-name load caches an entry on
  that context's heap that unloading never removes, and the next walk of the binding cache
  read freed memory (SIGSEGV on a tree holding several targeting packs, such as Hangfire's
  in-tree NuGet cache). The refused files are counted in one slice diagnostic.
- Keep runtime-loader work (`Assembly.GetTypes()` and member reflection over inspected
  assemblies) inside `AssemblyInventory`, which `GetAssemblyMethods` runs on a dedicated
  large-stack thread. The runtime type loader recurses per hierarchy level and, when a base type
  is missing, can overflow a default-sized stack (dotnet/runtime#131679) - an uncatchable
  process crash.
- Keep Roslyn `IOperation` work behind the guarded analysis entry points (`Dosai.GetMethodsSlice`,
  `DataFlowAnalyzer.Analyze`, `CryptoAnalyzer.Analyze`), which run on `DedicatedStack` threads
  (a nested entry point runs inline on the thread it is already on). The operation factory
  recurses roughly one frame set per call in a chain, so a deep fluent chain overflows a
  default-sized stack inside `SemanticModel.GetOperation` - the same uncatchable process crash,
  reached through source analysis. Request operations only through
  `OperationDepthGuard.GetOperation`, which skips members too deep for even the dedicated stack
  and reports them per file (`OperationDepthGuard.Describe`).
- The per-file symbol-analysis loop in `GetSourceMethods`, the dispatch index's
  object-creation scan and the parse itself run on a worker team of dedicated large-stack
  threads (`DedicatedStack.ForEach`; one per processor, capped by
  `Dosai.MaxSymbolAnalysisWorkers` / `DOSAI_SYMBOL_ANALYSIS_WORKERS`). Workers claim the next
  file as they free up. The per-file body must stay file-pure: everything it produces goes into
  that file's `SourceFileSymbols` collector (counts included), and everything it reads must be
  immutable, or memoized thread-safely with a result that does not depend on which thread
  computed it. Collectors merge in file order afterwards, which is what keeps the output
  byte-identical for every worker count - do not add shared mutable state, counters or merges
  inside the loop. Parse fills a tree array by index, so tree order stays the file order of a
  sequential parse.
- Every string rendered from a Roslyn symbol during source analysis goes through the per-run
  `SourceRenderCache` (signatures, display strings, interface-name lists). It is keyed by
  symbol reference through a `ConditionalWeakTable` on purpose: Roslyn symbol hash codes are
  not cached on the symbol (each hash walks the containing-symbol chain), so a hash-keyed
  table slows the worker loop, and a strongly-keyed table pins every symbol - including
  per-callsite constructed generics - for the whole run. Render through the cache and never
  re-render per call site. Symbol-keyed tables that must compare by symbol equality (the
  dispatch index's buckets and lookup memo) are per compilation and are dropped as soon as
  the symbol loop has merged.
- Method ids come from `Dosai.FormatMethodSignature` (source rendering through
  `SourceRenderCache.Signature`). A generic method's name carries the metadata arity marker
  (`Run`1`) and a `ref`, `out` or `in` parameter's type the byref suffix the IL signature decoder
  writes (`int&`), so overloads that differ only by the passing convention or by the number of
  type parameters are two members in every id-bearing output (issue #164; Roslyn's `MetadataName`
  carries no arity for methods). `GraphIdNormalizer.WithoutArityMarker` strips the trailing marker
  of one name (`Dosai.DeclaringTypeOf`, the Visual Basic coverage key of
  `ApiEndpointAnalyzer.WithoutFrameworkCoverage`); `SignatureKey` drops every marker of an id
  where IL ids meet the source ones. The source-to-assembly mapping looks a member up by a name
  without them, so it compares the counts beside it (`Method.TypeParameterCounts`): `Result.Clear()`
  and `Result<T>.Clear()` share a name. Anonymous and local
  functions are named after their declaring member by `Dosai.NestedFunctionName` (`<Run>lambda2`,
  `<Run>Helper`); a lambda's symbol name is empty and a local function's only unique in its scope,
  so never build a call-graph id or node name from `IMethodSymbol.Name` directly - use
  `SourceRenderCache.MemberName`.
- Graph de-duplication and ordering go through `GraphAssembly`: an `EdgeSiteKey` struct
  instead of a concatenated key string per edge, stable in-place sorts instead of `OrderBy`
  chains (`ParallelSort.StableSort`: runs sorted on the worker team and merged along merge
  paths, left run first on ties, so the order is the sequential stable sort's for every
  worker count). Dedupe the call record before building the edge. String legs of the key compare by
  reference first, so route edge endpoint ids through the render cache (single instance per
  distinct member) rather than fresh strings. Same-pair collapsing
  (`ReachabilityAnalyzer.CollapseDuplicateCallSites`) groups through an open-addressing table
  of group ids keyed by `CollapseKey` (no key stored per edge) and sorts only the distinct
  keys; the collapsed list comes out sorted by (source, target, call type, evidence kind) in
  exactly the old concatenated-key order (`GraphAssembly.CompareCollapseKeys` - the separator
  emulation matters: a strict-prefix continuation below U+001F sorts before the whole shorter
  field, and rendered ids do contain CR/LF/tab). Each grouping stage runs in its own
  `NoInlining` frame so only the placement arrays survive into the merge loop. Keep `ValueTuple`
  scratch keys free of nullable items: tuple hashing boxes them. `ReachabilityAnalyzer.Compute`
  maps ids to dense ints once (`ReachabilityGraph`: nodes first, in node order, then edge
  endpoints that are not nodes) and builds its forward rows and FanIn counts by run-length over
  that order; an edge list in any other order is sorted as a copy (`SortedByCollapseKey`), never
  in place, so the facts do not depend on the caller's edge order. Every walk (entry points,
  Tarjan, the budgeted bucket walk) runs on int arrays with per-walk stamps - never on id-keyed
  hash sets or dictionaries. Entry-point walks run on the worker team and fold into the facts
  in entry-point order. Their results, budget cut-offs included, must stay exactly the
  string-keyed walks' (`ReferenceReachability` in the tests is that implementation;
  `Compute_MatchesTheStringKeyedWalksOnRandomGraphsAndBudgets` drives it with tiny budgets):
  each vertex is queued once, and attempt counters stand in for the repeats the old queue held
  when deciding whether a walk was cut short.
- Never reuse a per-group scratch `HashSet`/`List` across millions of groups without a cap:
  `Clear()` is O(capacity), so one group with a thousand call sites taxes every later group
  with that capacity (issue #70's second hotspot). Drop and re-grow scratch above ~64 entries.
- The assembly IL call graph (`AssemblyCallGraphAnalyzer.Analyze`) decodes each assembly on the
  worker team (`DedicatedStack.ForEachInOrder`, same worker knob as symbol analysis) into an
  `AssemblyFragment`, and fragments merge in assembly order. The per-assembly body may touch only
  its fragment and its `AssemblyScan` caches; everything shared (`AnalysisContext`: known methods
  by assembly path, the token lookup) is read-only. A fragment node is the in-order replay of
  that assembly's `AddNode` calls, and `MergeFragmentNode` folds it in with the same
  first-value-wins/AND/append rules, so any new node field needs a merge rule that keeps that
  equivalence. Call-site keys dedupe inside the assembly while it is analyzed and across
  assemblies at the merge (`GraphAssembly.EdgeSiteIndex`, chunked keys, no giant reference
  arrays). Resolve members through `AssemblyScan.Resolve` (memoized per token, so call sites
  share one id string) and source locations through the per-assembly source map (binary search,
  one path and file-name string per document) - never per instruction.
- The call graph leaves a source tree's `bin/` to the source analysis, except the tree's own builds
  whose PDB names a `.razor` or `.cshtml` file that the tree still holds (issue #98; no source
  file holds a template, so its calls exist only in the build). `AssemblyScope.SplitAssemblyFiles`
  returns the application assemblies under `bin/` apart (the same #107 classification as every
  other pass, not a second notion of "the tree's own build"), `RazorBuilds.Find` picks the ones
  whose PDB names a template in the tree, and `AssemblyFragment.KeepCallSites` keeps from them
  only the call sites whose relative `Path` is such a template that exists, plus the nodes those
  sites name. A kept site an earlier assembly already emitted gives no second record: Debug and
  Release (or two target frameworks) of one template place every call on the same line. In these
  builds hidden sequence points stay in the source map as boundaries (`IsHidden`): a call under
  one keeps a row, at the visible line before it, only when it calls the application or a package
  (`KeepsHiddenCall`); calls into the framework, ASP.NET Core or a Razor-generated `__` member are
  the compiler's plumbing, and a hidden call with no visible point before it (an async stub's
  builder calls) gives none. Every other build keeps placing a hidden call at the point before it.
  `Dosai.NormalizeTemplateCallsToSourceIds` moves a template call's endpoints onto the source node
  of the same member (`GraphIdNormalizer.SignatureKey`: `System.Int32` and `int`, arity markers
  and nullable annotations made alike), so a template reaches the `.cs` member it calls.
  `Dosai.NormalizeAssemblyGraphToSourceIds` resolves the other assembly ids whose exact source
  match is missing through an identity fallback (`GraphIdNormalizer.MethodIdentityKey`) that
  keeps what distinguishes overloads and refuses an identity several mapped methods share, and
  an id whose member name instantiates an arity the mapped member does not carry; an id the
  fallback leaves unmapped keeps its instantiation as the node's `GenericInstantiation`
  (issue #168). A
  `.razor.cs` code-behind is a `.cs` file the source analysis already read, so its IL copy is
  dropped. A copy group with any member outside `bin/` is read whole whichever copy is analyzed,
  so a build copied to `out/` keeps the rows of issue #79. The embedded portable PDB is read for
  these builds only. A template the tree no longer holds or one outside the scan root gives no
  rows, and `Diagnostics` counts each case by distinct document, along with templates changed
  after their build. Reading `bin/` whole lists most source call sites a second time from IL and
  nearly quadrupled `MethodCalls` on the `Dosai` tree. The IL ids of these builds name a nested type
  through its declaring chain (`QualifiedTypeName`, iterative and bounded: inspected metadata is
  untrusted and a NestedClass cycle must not recurse), so two components' `<>c` lambdas are two
  nodes; other builds keep the unqualified name, which the data-flow IL pass and endpoint handler
  ids share. The state-machine map uses the qualified name for every build, so two classes'
  `<Run>d__0` are two types. Lines are the Razor
  compiler's own (dotnet/razor#11432, #13056); never re-derive them from the template text.
- An async or iterator method's IL is a stub with no sequence points; both PDB source maps
  (`DataFlowAssembly`, `AssemblyCallGraphAnalyzer`) resolve it to its `MoveNext`'s first point
  through `MethodDebugInformation.GetStateMachineKickoffMethod` (issue #84). Never fall back to
  the assembly path for such a stub when its PDB is present. A runtime-async method (.NET 11,
  `runtime-async=on`) has no stub and no state machine: it is placed by its own sequence points,
  and its call-graph node by its first one when the inventory has no line (`RuntimeAsyncTests`).
- A PDB document path is the build's, not the scan's: absolute, `/_/`-mapped, or in the other
  file system's form. Every path an IL record writes goes through `SourceDocumentPaths`
  (`InTree` relative to the scan root, a tree-built assembly's foreign documents placed by
  their longest tail in the tree, `FileName` split on both separators), and a call record, its
  edge, a data-flow node and its edges must carry the same answer (issue #79: the raw path on
  `MethodCalls` listed every call site twice in cdxgen).
- The data-flow IL pass reads a built source tree's `bin/` whole, packages included, so flows
  through package code stay in the graph (issue #78). Never drop those assemblies to quiet the
  output: classify them through `DependencyAssemblies` (built from source or a `project`
  library in the nearest `*.deps.json` is application code, everything else in that output is
  a dependency, restore metadata by whole name decides without a `*.deps.json`, a single-file
  target is the application), and a file under a package repository folder is its package's
  dependency whatever the tables say (issue #160: `PackageUrlResolver.ResolvePackageFolderAssembly`
  reads both restore layouts, `packages/<id>.<version>/` and `packages/<lowercased id>/<version>/`,
  and the folders a `project.assets.json` `packageFolders` entry declares, through concurrent
  memo caches of a pure function whose input `Create` alone writes, and `Classify` asks it
  before the built-from-source name match, so a committed package of a tree-built project stays
  the package's; a folder that is the scan root or sits above it is the package the caller asked
  about, and a root that holds nothing but package repository content (the repository folder
  itself, one package's id folder of all its versions) asks about those packages the same way,
  so its files are the application's, like a single-file target; never exclude a
  `packages/` folder to get there, a real call into its lib must
  keep its binding). IL nodes from dependencies carry `Properties["scope"]`, a slice
  whose every node does is `Scope: dependency` with severity capped at low
  (`TransparencyBuilder.DependencySeverity`), and every derived fact that ranks findings
  (weaknesses, dangerous-API and package reachability, agent context, diff) must honour it.
- Both IL passes (data flow, and the `methods` call graph) analyze each distinct file once (issue
  #83): a build copies every referenced project's assembly (and, in test and executable outputs,
  every package's) into each referencing project's output. `AssemblyCopies.Collapse` groups
  candidates by length and module version id, then confirms a copy by SHA-256 - never collapse on
  the id or the assembly identity alone (a patched file keeps both, and Debug/Release or
  per-target builds are distinct code that is all analyzed). A ReadyToRun image of a build keeps
  its metadata and IL in other bytes, so files sharing an id that are IL-only or ReadyToRun
  compare by `IlContentHash` (RVA columns zeroed, bodies, field data, resources); keep every part
  the IL passes read in that hash. The analyzed copy is ranked by a PDB beside it, then a place
  inside the directory of a project that builds it, then IL-only over ReadyToRun, then tree order
  (`AssemblyCopies.TreeOrder`), never the enumeration order;
  `DependencyAssemblies.TreatAsOneAssembly` classifies the copies together, and the call graph
  maps inventory methods of any copy onto the analyzed one (`AssemblyCopies.AnalyzedByFullPath`).
- The data-flow IL pass must give the same flows in every file and method order (a second copy
  used to hide the order dependence as an accidental second pass). Build every assembly's method
  summaries before any body, callee assemblies first (`CalleesFirst`), and re-analyze bodies whose
  recorded field reads went stale (`AssemblyDataFlowContext.IsStale`, bounded rounds). Key stored
  field taints through `FieldTaintKey` (declaring assembly plus symbol): compiler-generated field
  names repeat in every assembly.
- In `Dosai/`, read a method body only through `IlMethodBody.Read`, which gives no body for a
  method whose code type is not IL. A C++/CLI mixed-mode assembly gives its native methods an RVA
  too, and `GetMethodBody` parses their machine code as an IL method header, so it throws or, when
  the bytes happen to form a valid header, returns the machine code as IL. `IlMethodBodyGuardTests`
  fails on any other line of code in `Dosai/` that names `GetMethodBody`. In every pass that
  analyzes a body's instructions, catch `BadImageFormatException` for each method around reading
  the body and analyzing it together. An IL body can still have an invalid header or an operand
  token naming a row or string the metadata does not hold, and a catch around the whole assembly
  stops that assembly's pass at the first broken method.
- The IL interpreters model every opcode they do not handle explicitly through
  `GetStackEffect` (`OpCode.StackBehaviourPop`/`Push`, the call-site signature for `calli`).
  A pop count that is too low is not a local error: the abstract stack drifts on every pass
  round a loop, each pass is a new visit key, and the method exhausts its state budget. It is
  then finished with joined states (`IlStateJoin.cs`), which costs precision. A dequeued
  worklist state belongs to that step alone - successors get copies except the last, which takes
  it over - so never enqueue a state and keep mutating it.
  Both interpreters queue successors only through `IlControlFlow`, which owns exception regions:
  handlers, filters, the finally blocks a `leave` exits and what a `rethrow` raises again. Read
  what a call hands to a handler (`HandedToHandlers`) before the call pops its operands. The
  source pass keeps the same exception rule in `DataFlowExceptions.cs`, and in
  `UnwrittenCallOperands.cs` for the calls the compiler adds; change them together. The members
  that hand over nothing are listed once, by type, in `OperandSafeMembers.cs`.
- A call that the compiler adds comes from `ImplicitCalls`, which the call graph and
  `SourceReachSeeds` share. Add a new construct there, never in one of them alone, and add it to
  the `implicit-calls` case of the build reference tests.
- The methods and data-flow outputs are written by `ParallelJsonWriter`, byte-identical to
  `JsonSerializer.Serialize(stream, value, options)`: the root object and its object-valued
  properties are written from the serializer's contract, and every large `List<T>` is cut into
  chunks that the worker team serializes (one serializer call per chunk) and that are appended
  in list order. Anything the writer cannot reproduce exactly (custom converters, conditional
  ignores, indented options) falls back to the serializer, so new result properties need no
  writer change; `ParallelJsonWriter_IsByteIdenticalToTheSerializerForEveryWorkerCount` guards
  the equivalence. Stream other large outputs too - never build a whole document as a string.
- Framework providers must not walk every syntax tree for their node kinds: a dozen full walks
  of the source were most of the framework phase on large trees. Read type, method and using
  declarations through `FrameworkContext.Declarations<T>(tree)` (it skips statements and
  expressions, where none of them occurs), invocations through
  `ctx.InvocationsNamed(tree, mayMatch)` when the loop acts only on invocations whose
  `ProviderHelpers.InvocationName` passes `mayMatch` (a tree without such a name is skipped;
  the predicate must admit every name the loop acts on), and gate any other walk on the file
  text (`TextContainsAny`: tree texts are rendered once on the worker team and each distinct
  keyword list is one vectorized ordinal `SearchValues` search; keep its answers exactly the
  per-keyword `Contains` loop's). Never cache syntax nodes across trees: a node list pins the Roslyn
  red trees the walks let the collector reclaim (2.4 GB on dotnet/runtime).
- The MVC provider runs for Visual Basic compilations too (issue #170): `AppliesTo` accepts
  `ctx.VisualBasic`, its trees come from `FrameworkContext.VisualBasicTrees` and their
  declarations from `FrameworkContext.VisualBasicDeclarations<T>` (the VB counterparts of
  `CSharpTrees` and `Declarations<T>`), and the controller decision, class routes, action
  inheritance and verb attributes read the VB compilation's symbols exactly as they read C#'s.
  Only what anchors on syntax has a VB form: `DeclaredHeaderOf` finds the Sub/Function statement
  that opens a method block, and `ClassBlockTypeOf` reads a class block's type through the Visual
  Basic overload of `GetDeclaredSymbol` (the base method that takes any node binds as well, but
  the build reports RS1039 on it).
  `RouteScope.ProjectOf` maps a `.vb` source to its `.vbproj`, so the per-project scoping of
  issue #173 holds for VB. `ApiEndpointAnalyzer` is the syntax-only remainder for Visual Basic:
  `methods` (`Dosai.cs`) and `dataflows` (`DataFlow.cs`) pass its rows through
  `ApiEndpointAnalyzer.WithoutFrameworkCoverage`, which drops a row only where a provider
  endpoint names the same method on the same type in the same file, the provider's row by its
  declaring type's metadata name, so nothing is silenced wholesale and a tree for which the
  providers emit no endpoint keeps every row. The conventional route registrations
  (`MapControllerRoute` and the like) are still read from C# alone, a best-effort area listed
  in docs/frameworks.md: a Visual Basic project that registers them in VB gets its
  attribute-routed actions and no rows for its conventional ones. An attribute whose class does
  not bind (a tree with no ASP.NET reference) reports its constant constructor arguments but no
  named ones, so `ReadAttribute` recovers a VB attribute's `Name:=` assignments from its own
  syntax when the data carries none, keyed under the property names the readers query
  (issue #161).
- `PackageUrlResolver.Resolve` runs for every method, call, node and edge: keep it free of
  per-call splits, concatenations, substrings, regexes and scans over every known package (it
  probes the qualified name's dotted prefixes against the package tables through span lookups,
  and skips prefixes longer than any registered name). Names match whole: no last-segment
  aliases for packages, no truncating `Castle.Core` to `Castle` as if `.Core` were an
  extension, and the longest matching name wins over a symbol's first segment. Enrichment resolves the lists on the
  worker team, so `Resolve` must also stay read-only: no memo tables filled while resolving
  (the per-location project memo is a concurrent cache of a pure function, and so are the
  package-folder purl and folder memos: `Resolve` fills the purl memo through
  `ResolvePackageFolderAssembly`, and `DependencyAssemblies.Classify` and `HoldsApplicationCode`
  fill the folder memo through `ResolvePackageFolder`, whose input, the declared restore
  folders, `Create` alone writes). Pass every record's file as `location`: each project has its
  own package tables and a record resolves in its own project first, so two projects on two
  versions of a package each keep theirs (issue #72).
  A project whose package closure is known (restore output, `packages.lock.json`,
  `packages.config`) never falls through to the tree-wide tables: another project's package of
  a framework assembly's name is not its own (issue #82). The exception is a name the project
  references by file (`<Reference>` with a hint path outside a `packages.config` folder), which no
  closure lists; a hint path into a `packages.config` folder names its package exactly. A record
  bound to such a file-referenced assembly that no package names gets no purl, never one guessed
  from its namespace (issue #157: a vendored DLL beside a package of the same namespace). Call-graph nodes are shared across
  projects and resolve tree-wide unless every call site sits in such a project and agrees
  (`ScopeNodesToTheirCallers`); edges resolve both endpoints at their call site. Sources are read in path order so the tree-wide answer never
  depends on the file system, and `VersionDiagnostics` belong in every report's `Diagnostics`.
- Phase order in `BuildMethodsSlice` is a memory contract: framework analysis and the security
  analyzer run immediately after source analysis (they are the only compilation consumers),
  then the compilations are dropped before the assembly IL call graph, enrichment,
  reachability and serialization - the syntax trees are the largest object the pipeline holds,
  and pinning them through those phases is the memory wall on very large trees (issue #65).
  Anything new that needs a `SemanticModel` must run before that release, inside
  `AnalyzeSourcesAndFrameworks`: that helper frame is what makes the release real. Never hold
  a compilation, the framework context, or a lambda capturing either in `BuildMethodsSlice` -
  it runs once at Tier-0, where every IL local stays live until it returns
  (`GetMethodsSlice_ReleasesSourceCompilationsBeforeTheIlPhase` checks this).
- The process runs with server GC (`Dosai.csproj`): parse, dispatch index and symbol analysis
  are wide parallel allocators, and workstation GC's single collector thread fell behind them
  on large trees (`DOTNET_gcServer=0` opts a host back into workstation GC).
  `DOSAI_DEBUG_GC=1` forces a full collection before each `--debug` phase-end heap read so
  figures compare without GC-timing noise.
- Virtual/interface dispatch resolution goes through `DispatchResolver.SourceIndex`: concrete
  types bucketed once per interface/base-type original definition, lookups memoized per
  (target, receiver) symbol pair. Route any new dispatch inference through the index rather
  than scanning types. Instantiation evidence is symbol-exact (the created type's symbol and,
  for constructed generics, its original definition); the string aliases this replaced also
  matched same-named types in other namespaces and promoted them to RTA rank. The scan reads
  the created type with `GetTypeInfo`, which binds the creation's whole enclosing statement,
  so it skips members `OperationDepthGuard.IsSafe` rejects exactly like the operation walkers;
  a creation whose constructor fails to bind still counts.
  `FindImplementationForInterfaceMember` takes the member as its
  interface declares it: pass `ConstructedFrom`, never a method constructed with a call's type
  arguments, which makes Roslyn throw (issue #64). A resolution that still throws abandons only
  that candidate; the walker counts the call site and the count surfaces as a slice diagnostic.
  Only virtual invocations (`IInvocationOperation.IsVirtual`) get candidates: `base.M()` runs
  exactly the bound method.
- Analysis output is locale-independent (issue #63): a Turkish, Swedish, German, Hungarian or
  Danish locale must not change any output byte except the per-run timestamps. The Dosai
  project builds with `Dosai/Globalization.globalconfig`, which makes the culture-sensitive
  overload rules (CA1304, CA1305, CA1310, CA1311) errors: format and parse through
  `CultureInfo.InvariantCulture`, compare strings ordinally, and title-case only through the
  invariant-culture `Dosai.TitleCase`. The analyzers do not see interpolated strings, so format
  numbers inside JSON-bound strings with `string.Create(CultureInfo.InvariantCulture, ...)`;
  `Cli_Outputs_AreByteIdenticalAcrossLocales` compares every command's output across locales.
- Operation walkers derive from `DepthBoundedOperationWalker`. Its budget bounds cost, not stack
  (the stack is checked separately): walkers that render call text keep the 1,024-level default,
  and the call-graph walker follows the stack so long chains keep their head call.
- Enumerate the scanned tree through `SafeFileRead.EnumerateAllFilesSafe` (or filter through
  `PathExclusions.IsExcluded`), so `--exclude` globs (`PathExclusions`, an ambient scope the CLI
  applies per command) hold for every analyzer. It returns each directory's files, then its
  subdirectories, sorted by name with an ordinal comparison. File systems list a directory in
  hash order that differs between machines (ext4, APFS), and that order becomes the order of
  the syntax trees, the analyzed assemblies, every id counter and every first-wins choice made
  from them: the data-flow IL pass still keeps the first trace of a slice key and stops its
  summary and field-taint rounds at a bound, so its flows are only reproducible because the
  input order is. Any other directory listing whose order reaches the output must be sorted
  the same way. Always parse with the scan root
  (`CSharpSourceParser.Parse(text, file, rootPath)`): the nearest-project walk is bounded by
  it and memoized per directory. Never go back to recursive TFM detection per source
  directory - one recursive enumeration per distinct directory, and a project's
  subdirectories fell back to the latest-modern-net set. A single-file root reads its project
  context from the file's directory (`TargetFrameworkDetection.ProjectContextRoot`), for the
  parse options, the implicit-usings decision and the reported target frameworks alike.
- Read tree files only through `SafeFileRead.OpenRead` (its `TryReadAllText`, `TryReadAllLines`
  and `TryReadAllBytes` helpers included): one open that refuses special files, caps the read at
  the stat size, and, under a confinement scope, proves the opened handle names a location inside
  the root (Linux `/proc/self/fd`, Windows `GetFinalPathNameByHandleW`, macOS a component walk
  with `O_NOFOLLOW`). Reads of SDK packs, shared runtimes, and Dosai's own files are not tree
  content and keep raw streams; `ConfinedReadGuardTests` fails on a new raw read outside its
  allowlist.
- A value from tree content becomes one path segment of a machine location only through
  `PathSegments.IsSafeSegment` (`IsSafeFrameworkName`, `IsSafeNuGetVersion` for the typed
  shapes; multi-segment values are split first), and an in-tree package folder is compared
  physically: every assembly read from one must resolve back into the physically resolved
  folder. Name the refused value in a diagnostic, once per distinct value per root, and never
  name the resolved outside location.
- A regex over tree content uses `RegexOptions.NonBacktracking`; `RegexLinearTimeTests` reflects
  over every static Regex member and scans the sources for new static calls. The allowlist holds
  user-supplied `--patterns` regexes, the bounded ReDoS detector, the `dotnet --list-runtimes`
  output parse, and the lookaround splitters that only ever see one identifier or one rendered
  display string.
- A mixed tree compiles one Roslyn compilation per reference-pack family (issue #146), and a
  single-family tree keeps exactly the one compilation it always had:
  `SourceFamilies.PartitionSources` groups the tree's C# and VB files by the family of the
  target each file's nearest project builds, and `PartitionPlan.IsSingleFamily` is the
  byte-parity contract - when it holds, the caller builds the same compilation (references and
  tree order included) as before the partition existed. netstandard files are their own family
  and analyze against the netstandard reference assemblies (issue #154). A library several
  families reference also compiles into the other families as a bridge (never analyzed twice):
  every file bridges into each family its project declares a target of (`net48;net8.0`
  analyzes modern and bridges into net48), a netstandard project bridges into every family,
  and a modern-only or net4x-only project is never bridged. A bridge tree's semantic model comes
  from its home family (`FrameworkContext.IndexTreesByCompilation` reads
  `SourceCompilations.CSharpHomeByPath`, and the pipelines' home maps decide the analysis).
  Every family's compilation has the same name, so no output carries a family moniker. A
  family compiles against its own projects' build output and restore assets only
  (`PartitionPlan.Offers`/`OffersProject`, `NuGetRestoreCache.GetReferenceOffersByProject`),
  except for an assembly one of its projects references by an absent hint path and the family
  has no copy of: that one comes from another family's restore output
  (`PartitionPlan.RestoreOffersFor`, issue #181).
  Dispatch candidates for a call in a bridged file are merged across the families it bridges
  into (`SourceIndex.LookupAcross`), so keep new dispatch inference behind the index. Each family resolves its base through
  `FrameworkReferences.ForFamily(root, moniker)` (same resolution as `ForTree`, pinned to the
  family's own most modern target). The partition's diagnostics replace the old mixed-tree note.
- Extern aliases (issue #157) are per project in a build, so a project that gives a reference
  an alias compiles on its own (`PartitionPlan.AliasPlans`, built at the end of
  `PartitionSources`; with none, nothing below runs and the partition is unchanged). Aliases
  come from `ExternAliases.ForTree` (`Aliases` on `PackageReference`, `Reference` and
  `ProjectReference`, read through `MsBuildImports`, attribute or child element) and from the
  compile assets' `aliases` (`NuGetRestoreCache.GetCompileAliasesByProject`). The family
  compilation keeps every tree, so the other projects bind as before; `AliasCompilations.Add`
  builds the plan's compilation from its own tree instances, its family's references with its
  aliases applied by simple name (`CompilationReferenceSet.References(aliases)`), and the
  family compilation without those trees as a `CompilationReference`. An aliased
  `ProjectReference` is a binding-only compilation of that project's trees, referenced with its
  aliases. The home map moves the plan's files onto its compilation, and every pipeline
  (methods, dataflows, crypto) does the same. A DLL under an aliased project's directory is
  offered to that project's compilation only (`OffersShared`/`OffersAliasPlan`). An
  `extern alias` that no reference of its home compilation carries (an alias set by a target
  on `ReferencePath`, as in Hangfire) is named by `ExternAliases.UnappliedDiagnostic`; keep
  `ExternAliases.ResetCache` in the MCP per-call reset.
- Seed every Roslyn compilation of analyzed source from `FrameworkReferences.ForTree(path)`
  (or `ForFamily` for one family of a mixed tree; methods, dataflows and crypto all do), never
  from `typeof(object).Assembly.Location` or
  `TRUSTED_PLATFORM_ASSEMBLIES` directly: a self-contained single-file Dosai has neither
  (issue #67), and the provider falls back to the bundled runtime's in-memory metadata (names
  embedded at build time by the `EmbedFrameworkAssemblyNames` target) and then to the newest
  installed shared framework. On top of that base, `ForTree` resolves the tree's own framework
  reference packs (issue #74): frameworks detected by `TreeFrameworks.Detect` (SDK attribute,
  `<FrameworkReference>` items, `UseWindowsForms`/`UseWPF`, project.assets.json
  `frameworkReferences`, `*.runtimeconfig.json`) resolve to
  `dotnet packs/<Name>.Ref/<ver>/ref/<tfm>` and the NuGet cache copy (`NUGET_PACKAGES`, else
  `~/.nuget/packages`), gathered together, then the installed shared framework only when no
  pack of any major exists, version-matched to the tree's representative target framework
  (exact major, else the nearest major above, else below; highest patch, releases over
  prereleases; a non-exact major always names the version used in the set's diagnostic). A
  pack of version N carries only `ref/netN.0`: read another major's pack from its own moniker,
  never the analyzed one. A base pack of Dosai's own major is skipped (the process-wide set is
  that major). Per-root caches (`TargetFrameworkDetection`, `GlobalUsings`,
  `FrameworkReferences.ForTree`, `TreeFrameworks.SourceAssemblyNames`) are reset before each
  MCP tool call; keep any new per-root cache in that reset. Never reference a metadata copy of
  an assembly the tree builds from source (`TreeFrameworks.IsBuiltFromSource`: a project's
  `<AssemblyName>`, else its file name): not from a pack (the base pack excepted), the tree's
  own `bin/` output, or the NuGet cache. The duplicate types made calls ambiguous, and Roslyn
  settled them by evaluation timing, so output changed with the worker count (issue #65 on
  dotnet/runtime and OrchardCore); the skipped count is a slice diagnostic. Build output and restore-cache assemblies join the
  framework set through `CompilationReferenceSet` (every source compilation does): still one
  reference per simple name, the highest assembly version winning, equal versions keeping the
  earlier claim (framework, build output, restore output, then ordinal path), so a package's
  newer copy of a framework assembly in `bin/` never sits beside the pack's (issue #81). The
  runtime's own files in a Blazor WebAssembly or self-contained output never join (issue #113):
  a `System.Private.*` name is skipped, and a copy that references `System.Private.CoreLib`
  never replaces a reference that does not (a second corlib beside a pack is CS0518). One set
  serves a whole family, so name the projects whose own closure has another version than the
  bound copy (`PackageUrlResolver.UnionBindingDiagnostic` over `TreeBindings`), and report
  equal-version build-output files of other content: both are choices, not copies. Within the
  framework set, exactly one reference per assembly simple name survives, claimed in a
  fixed order - target-matched `Microsoft.NETCore.App.Ref` (only when its major differs from
  Dosai's own runtime), the tree's other packs sorted by name, then the process-wide set
  filling. For a net4x or netstandard target, the reference assemblies found for it are the
  whole framework set, except for the `netstandard` facades that some net4x packages lack: a
  facade of Dosai's own runtime would take the place of a package's assembly (issue #154).
  When a base reference pack owns the corlib, the fallback must not add its
  `System.Private.*` companions: a second `System.Private.CoreLib` of another major beside a
  pack's core makes every predefined type report CS0518. A missing pack is a diagnostic, never
  a failure, and the binding-failure diagnostic never advises restore/build for a pack problem.
  `FrameworkReferences.Current` stays as the process-wide base and the `OverrideForTesting`
  hook wins the whole `ForTree` decision. Every build references the same set: trusted platform
  assemblies are filtered to the core library's directory (a non-bundled host also lists
  Dosai's own dependencies), and the bundled names are followed into the `System.Private.*`
  implementations their facades forward to. Surface `FrameworkReferences.ForTree(path)`
  `.Diagnostic` in the command's diagnostics. The `smoke-self-contained` CI job runs a
  published `-full` build with no `dotnet` reachable (pack resolution then degrades to the
  process-wide set with a diagnostic).
- Global usings come from `GlobalUsings` (issue #74), not a hardcoded list: per project, the
  SDK lists verified on disk (base C#, Web, Worker, Blazor Web Assembly, Windows Forms - see the
  provenance comment in `Dosai/Projects/GlobalUsings.cs`; Razor and WPF add none), the project's and
  nearest `Directory.Build.props/targets`' `<Using>` items (Include/Remove/Static/Alias;
  unevaluable conditions are applied with a diagnostic), and MSBuild's generated
  `obj/**/<Project>.GlobalUsings.g.cs` when it exists for the resolved target and is no older
  than the project file. Properties and items are read through `MsBuildImports` (issue #117):
  the nearest Directory.Build file, the project file and everything they `<Import>` are seen in
  MSBuild evaluation order, and single properties resolve by last definition wins, so a
  `test/Directory.Build.props` that imports the root one keeps the test project's implicit
  usings (issue #117's regression). Import paths resolve against the importing file's directory
  (both separators on every OS), and only inside the scan root; an unresolved path or one
  outside the tree or in build output is skipped with a diagnostic, and an `Exists(...)`
  condition is evaluated while any other condition marks what it brings as conditioned. A
  file-based app (a C# file outside every project's directory that
  opens with `#!` or `#:` directives, or holds top-level statements) contributes the usings of
  the virtual project the SDK generates for it: `ImplicitUsings` enabled, the SDK's own target
  framework, its `#:sdk` and `#:property` values (`FileBasedAppTests`). When projects disagree,
  only the usings they all share are global. `CSharpSourceParser.Parse` writes the rest of a
  project's set into each of its files, because one global set of them all made `ILogger`
  ambiguous in a library beside a web project (issue #110). A diagnostic names the projects that
  differ. A using that resolves nowhere errors alone - it never stops other bindings (pinned by
  test).
- Partition parsed C# trees through `ReferenceSources.Partition` before creating a
  compilation (methods, data-flow and crypto all do): reference-assembly source (GenAPI
  API-surface stubs, `throw null` bodies or the `aka.ms/api-review` header) loses its
  redeclarations of types implemented elsewhere in the tree - dropped whole when it declares
  nothing else, otherwise trimmed by blanking those declarations' tokens so the types left keep
  their lines - and `ReferenceSources.Diagnostics` reports skipped and trimmed stubs and any
  type still declared non-partially by more than one file (issue #69: the duplicate members
  bound ambiguously and differently between runs). Read a compiled tree's text from the tree,
  not from `tree.FilePath`: a trimmed stub's file still holds what the compilation left out. The compiler's full
  declaration-error histogram is `--debug`-only: that pass costs more than half again of the
  symbol loop, and `--debug` must not change the JSON.
- Synthetic syntax trees (the implicit-usings tree) have no file behind them: never read a
  tree back from disk by `tree.FilePath` without excluding them.
- Keep edge endpoints valid: every graph edge must reference existing nodes.
- CLI entry points of assembly rows come from the assembly itself (issue #166):
  `AssemblyMemberReader` reads `Assembly.EntryPoint`, adds the entry method's row when the
  public-member inventory lacks it, and marks it (`Method.IsAssemblyEntryPoint`), while the
  `Main`/`<Main>$` name match decides only source rows. `BuildEntryPoints` folds an assembly
  row onto the source row of the member it names only when the assembly is the tree's own
  build (`TreeFrameworks.IsBuiltFromSource`), and a Cli signature names the row's file: two
  applications in one scan root share the `dotnet new console` entry-point name
  (global-namespace `Program.<Main>$`) and each keeps its own id and reachability walk. An
  `async Task Main` image names the compiler's private `<Main>` wrapper, which the assembly
  side reports and whose IL calls `Main`, so a merged tree reports both spellings.
- Preserve JSON compatibility unless a task explicitly allows breaking changes.
- PURL enrichment must be best-effort and must never fail analysis.
- Add tests for every new analysis heuristic.
- For legacy projects with missing references, add safe fallback behavior instead of throwing.

## Data-flow performance notes

- Measure a change to a loop over calls, edges or files on one input and on another twice as large,
  and compare time and peak memory with `main`.
- Inside such a loop, do not search a list, build a key string, walk the tree or reopen a file
  (issue #152).
- The `dataflows` CI smoke test intentionally analyzes the full `Dosai` source tree (`--path ./Dosai`) rather than a tiny fixture.
- Preserve the current scaling optimizations in `Dosai/DataFlow/DataFlow.cs`: indexed pattern subsets (`DataFlowPatternIndex`), cached syntax text in the operation walker, edge de-duplication, and source-indexed outgoing edges for slice construction.
- When adding new source/sink/passthrough/sanitizer matching, route repeated lookups through the pattern index and avoid calling `SyntaxNode.ToString()` unless the selected pattern kind needs code text.
- When changing slice construction, keep it near-linear in trace size by using indexed edges; avoid scanning every graph edge for every slice.
- Do not render an invocation's or receiver's text for every call without a cheap gate first
  (a file keyword check, the invoked name): the text of a call in a fluent chain spans the whole
  chain before it, so per-call rendering is quadratic in chain length.
- Preserve the set-backed membership guards in `TransparencyBuilder.BuildPackageReachability`
  (`PackageReachabilityAccumulator`): the `PackageReachability` lists keep insertion order for
  byte-stable output while hash sets beside them answer membership, so a purl holding tens of
  thousands of edge ids stays linear instead of quadratic.
- The cross-pass slice identity (`DataFlowAnalyzer.SliceFingerprint`) holds no lines or columns,
  because the passes anchor a node differently (Roslyn syntax against the PDB's sequence
  points), so a key that held them reported every built tree's flow once per pass (issue #162).
  A key two genuinely distinct flows share (two calls of one sink name from one chain) is
  resolved by the claimed sink's statement span, and a directive-mapped file decides by key
  alone. Each assembly consumes a claim once (`DataFlowResult.ConsumedSinkClaims`), so a second
  call inside a claimed statement keeps its flow and a second build of the project does not
  report the claimed flow again.

## Validation checklist

Run before finishing changes:

```bash
dotnet test ./Dosai.sln
```

Building requires the .NET 11 SDK (11.0.x); a .NET 10 SDK cannot build the current target
frameworks. CI runs the suite on Linux and on Windows, where file locking and path semantics
differ, and does not cover macOS.

For CLI smoke tests:

```bash
dotnet run --project ./Dosai/Dosai.csproj -- methods \
  --path ./Dosai \
  --o /tmp/dosai-methods.json \
  --callgraph-format graphml \
  --callgraph-out /tmp/dosai-callgraph.graphml

dotnet run --project ./Dosai/Dosai.csproj -- dataflows \
  --path ./Dosai \
  --o /tmp/dosai-dataflows.json \
  --graph-format gexf \
  --graph-out /tmp/dosai-dataflows.gexf

dotnet run --project ./Dosai/Dosai.csproj -- agent-context \
  --path ./Dosai \
  --o /tmp/dosai-agent-context.json
```

## Data-flow heuristic policy

When adding a new source/sink:

1. Add a default pattern only if it is broadly useful for .NET security analysis.
2. Add a focused test showing source-to-sink reachability.
3. If the pattern compensates for unresolved references, document why.
4. Prefer a `Method` or `Symbol` pattern that names the declaring type for an API that binds. A
   `Name` sink matches a call to any bound method with that name (issue #163). Test the pattern on a
   class that implements the interface and on a generic type, whose name the two passes write
   differently. For a sink whose reference may be missing, add a `Code` pattern with `UnboundOnly`.

Two `DataFlowPattern` flags bound a pattern that stands in for a reference the tree could not
resolve. `UnboundOnly` (sinks) restricts a pattern to a call whose target binds nothing, a member
of the error type Roslyn invents for an unresolved reference; the assembly pass skips such
patterns because its metadata always resolves (issue #163: the bare `CopyTo` name and the
`CopyTo(` text stay file sinks there alone, and the real copies resolve on their declaring
type). `ReceiverNameOnly` (sources) applies a pattern to a member read whose receiver is a field
or resolves to nothing, and on a bound read a symbol match of the same category supersedes it
(issue #165: a local or parameter named like a control is not one). Decide that a call binds
nothing through `DataFlowAnalyzer.BindsNothing`, never inline: the summary collector's matcher,
the graph walk's matcher and the sink text fallback share it, and `ReceiverIsFieldOrUnbound`
sits beside it so both matchers apply the receiver rule alike, method summaries included: a
helper reading `input.Value` off a parameter seeds no `webforms` source across the boundary.

The source pass keys a slice on the sink's file and syntax span (`DataFlowGraphBuilder.AddSlice`),
never on the sink node's id, which every evaluation in a loop or guard mints anew. A call that
does not bind is judged alike by the summary collector and the graph walk: both take its
candidates from `UnboundCalls.Classify`, map its arguments with `CandidateArguments`, and match
its text only when Roslyn names no candidate, so a sink found directly is also found through a
helper. Match arguments to a summary by `CallArgument.Index`, the parameter's ordinal, not by the
order they are written in.

The roots of a Visual Basic file are its `MethodBlockBaseSyntax` nodes, and both walkers resolve the
method of a block through `DataFlowAnalyzer.MethodOfBlock`: the enclosing symbol at the start of a
Visual Basic body is the type, not the method. `UnboundCalls` reads C# syntax only.

A slice's `Confidence` is the lower of its source's and its sink's pattern confidences, and the
severity demotion applies once whichever endpoint is Low (issue #167). Each pass records the
lowest confidence of the patterns that made a source node a source in its `SourceConfidenceTable`
where it creates the node and reads it in `AddSlice`; `DataFlowMethodSummary.ReturnSourceConfidence`
and `OutSourceConfidence` and `DataFlowMemberFacts.SourceConfidence` carry an originating match's
confidence into the patterns `MintSource` and the out-parameter seed mint, so a source one call
away keeps demoting. A source pattern's severity override stays unused: the report claims the
confidence, not the severity.

## Crediting contributors

People outside the project report bugs, track down root causes, write reproducers and post sample code. When a change uses that work, credit them in the commit message. A thank-you in an issue comment reaches neither the git history nor the release notes.

- `Reported-by: Name <email>` names the person who filed the bug report the change fixes.
- `Helped-by: Name <email>` names anyone whose idea, sample code, reproducer, fixtures, investigation or earlier pull request the change uses.

Follow each one with `Link:` and the URL of that issue, comment or pull request:

```
Reported-by: Jane Doe <12345678+janedoe@users.noreply.github.com>
Link: https://github.com/OWNER/REPO/issues/123
Helped-by: John Roe <87654321+johnroe@users.noreply.github.com>
Link: https://github.com/OWNER/REPO/issues/123#issuecomment-456
```

- Take the name from the person's GitHub profile. Use their noreply address, `<id>+<login>@users.noreply.github.com` (`gh api users/<login> --jq .id` prints the id), unless they asked for a different address.
- Put the trailers in every commit that uses the work, and repeat them under `## Credits` in the pull request description. A merge commit keeps only the pull request title, so the description alone does not reach the history.
- Do not use these trailers for bots, AI tools or yourself.

When a change takes, ports or supersedes work from someone else's pull request, bring their commits in rather than copying their files into a commit of your own. Fetch them with `git fetch https://github.com/owasp-dep-scan/dosai.git pull/<number>/head`. Then take them with `git merge FETCH_HEAD`, or with `git cherry-pick <oldest-sha>^..<newest-sha>` when the pull request holds no merge commit. Both keep each commit's author and author date. Put your own changes on top as separate commits. When you use only part of a commit, credit its author with `Helped-by:` instead.

## Documentation locations

The `docs` directory doubles as a Docsify site (see `docs/index.html`, `docs/_sidebar.md`, and `docs/_coverpage.md`), published to GitHub Pages by `.github/workflows/docs-pages.yml`.

- Command reference: `docs/commands.md`
- Compiler internals: `docs/compiler-engineering.md`
- Architecture overview: `docs/ARCHITECTURE.md`
- Security analyst guide: `docs/security-analysis.md`
- Cryptography and CBOM: `docs/crypto-cbom.md`
- AI-agent and automation workflows: `docs/agent-workflows.md`
- Query language: `docs/query-language.md`
- Framework semantics: `docs/frameworks.md`
- Migration to schema 4.0.0: `docs/migration-4.0.md`
- Migration to schema 4.1.0 (additive; supersedes the unreleased 4.0.1): `docs/migration-4.1.0.md`
- Migration to schema 5.0.0 (.NET 11 / C# 15; additive output changes): `docs/migration-5.0.md`
- Migration to schema 5.1.0 (structured attribute arguments, TFM-aware analysis): `docs/migration-5.1.0.md`
- Migration to schema 5.2.0 (overload ids, VB endpoints, copy sinks, control sources, package folders): `docs/migration-5.2.0.md`
- Data-flow custom patterns: `docs/dataflow-patterns.md`
- Built-in data-flow pattern packs: `docs/pattern-packs.md`
- PURL/supply-chain details: `docs/supply-chain-purl.md`
- Graph exports: `docs/graph-formats.md`
- Compliance and audit: `docs/compliance.md`
- Use case catalog: `docs/USE_CASES.md`
- Tutorials: `docs/LESSON1.md` through `docs/LESSON12.md`
- Threat model: `docs/THREAT_MODEL.md`
- blint integration: `docs/BLINT-INTEGRATION.md`
- YARA usage: `docs/YARA-USAGE.md`
- Security reporting: `SECURITY.md`
