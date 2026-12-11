# Architecture overview

Dosai turns .NET inputs into review evidence through a small number of cooperating stages: frontends that understand inputs, a shared evidence model, analysis engines that derive facts, and a transparency layer that packages those facts for humans, scripts, and agents. This page walks through those stages with diagrams. The [compiler engineering notes](compiler-engineering.md) go one level deeper into implementation details.

## The whole system in one picture

```text
┌──────────────────────────────────────────────────────────────────────────────┐
│                                    Inputs                                    │
│   .cs / .vb        .dll / .exe         .nupkg        .fs / .R / .c / .cpp    │
└──────┬──────────────────┬──────────────────┬─────────────────────┬──────────┘
       │                  │                  │ (extract entries)   │
       ▼                  ▼                  └──────────┬─────────┘
┌─────────────┐    ┌──────────────┐    ┌───────────────────▼──────────────────┐
│   Roslyn    │    │  Reflection  │    │            Language frontends        │
│  operation  │    │  + IL method │    │  F# compiler service, Rscript parser,│
│   walkers   │    │  body decode │    │  conservative VC++ extraction        │
└──────┬──────┘    └──────┬───────┘    └───────────────────┬──────────────────┘
       │                  │                                │
       ▼                  ▼                                ▼
┌──────────────────────────────────────────────────────────────────────────────┐
│                        Unified evidence model                                │
│   Methods  MethodCalls  CallGraph  ApiEndpoints  Services  AiComponents      │
│   DataFlow nodes/edges  MethodSummaries  AssemblyInformation                 │
│   Reachability  RecursionClusters  SecurityFindings                          │
│   every record carries evidence kind, confidence, and PURL where known       │
└──────┬───────────────────────────────────────────────────────────────────────┘
       │
       ▼
┌──────────────────────────────────────────────────────────────────────────────┐
│                          Analysis engines                                    │
│   DataFlowAnalyzer        CryptoAnalyzer        Framework providers          │
│   taint + slicing         assets/materials      route + trust zones          │
│   pattern packs           misuse findings       taint seeding                │
│   ReachabilityAnalyzer     SecurityAnalyzer     suppressions + severity      │
│   entry-point facts        endpoint/config      review backlog               │
│   dead code                findings                                          │
└──────┬───────────────────────────────────────────────────────────────────────┘
       │
       ▼
┌──────────────────────────────────────────────────────────────────────────────┐
│                        Transparency layer                                    │
│   EntryPoints  PackageReachability  DangerousApiReachability                 │
│   WeaknessCandidates (CWE, severity)   ExploitChains   AttackSurface         │
│   DeadCode   SanitizedFlows   AgentContext   reports   diffs                 │
└──────┬───────────────────────────────────────────────────────────────────────┘
       │
       ▼
┌──────────────────────────────────────────────────────────────────────────────┐
│                                 Outputs                                      │
│   dosai JSON   CycloneDX CBOM   Mermaid / GraphML / GEXF   Markdown   MCP    │
└──────────────────────────────────────────────────────────────────────────────┘
```

The same evidence model serves every output, which is why a weakness candidate, a GraphML edge, and an MCP tool response can all reference the same slice ID.

## Component flow

```mermaid
flowchart TD
    CLI["System.CommandLine CLI"] --> Methods["methods"]
    CLI --> Dataflows["dataflows"]
    CLI --> Crypto["crypto"]
    CLI --> Support["agent-context, report, diff, query, mcp"]

    Methods --> Roslyn["Roslyn source extraction"]
    Methods --> Reflect["Assembly reflection and IL call graph"]
    Methods --> Endpoints["Framework providers<br/>endpoints, services, AI inventory"]
    Roslyn --> Calls["Operation-based call capture"]
    Calls --> Graph["Call graph with stable IDs"]
    Reflect --> Graph

    Dataflows --> Patterns["Pattern packs + user patterns"]
    Dataflows --> Walker["Data-flow operation walker"]
    Patterns --> Walker
    Walker --> DFGraph["Data-flow graph and slices"]
    Reflect --> DFGraph
    Endpoints -->|"taint seeding"| Walker

    Graph --> Reach["ReachabilityAnalyzer<br/>entry-point facts, dead code"]
    Reach --> GraphAttrs["Node/edge attributes:<br/>depth, fan-in/out, dispatch confidence"]
    Endpoints --> SecFindings["SecurityAnalyzer<br/>endpoint, MCP, config findings"]
    Reach --> Exploit["ExploitChains + AttackSurface"]

    Crypto --> CryptoAnalyzer["Crypto assets, materials, findings"]
    CryptoAnalyzer --> DFGraph
    CryptoAnalyzer --> CBOM["CycloneDX-style CBOM"]

    Graph --> Exporters["Mermaid / GraphML / GEXF"]
    DFGraph --> Exporters
    DFGraph --> Transparency["TransparencyBuilder"]
    Transparency --> Weakness["Weakness candidates (CWE, severity)"]
    Transparency --> Suppress["Suppressions + SanitizedFlows"]
    Transparency --> Agent["Agent context, reports, diffs"]
    PURL["PackageUrlResolver"] --> Methods
    PURL --> Graph
    PURL --> DFGraph
```

## Inputs and frontends

Dosai accepts four broad input shapes and normalizes them into one model.

| Input                   | Frontend                    | Notes                                                                     |
| ----------------------- | --------------------------- | ------------------------------------------------------------------------- |
| C# and VB source        | Roslyn `IOperation` walkers | Full compilation with metadata references for cross-file symbol binding   |
| Managed `.dll` / `.exe` | Reflection plus IL decode   | Call graph and data flow reconstructed from method bodies, never executed |
| `.nupkg` archives       | Temporary extraction        | Relevant entries unpacked to a temp directory, then analyzed as usual     |
| F#, R, VC++/C/C++       | Dedicated frontends         | Conservative evidence that tolerates missing project metadata             |

Member initializers attribute their calls to the constructors the compiler runs them in (issue #130): the walker's enclosing symbol at an initializer is the field or property, not a method, so every direct, unresolved and inferred call there used to be dropped. The owner resolution (`Dosai.InitializerOwnerConstructors`) maps a static member to the declared or implicitly declared static constructor and an instance member to every declared instance constructor (the implicit parameterless one for reference types, never for structs, whose implicit constructor only zeroes fields), emitting one row per owner so a multi-constructor class mirrors the IL the compiler emits; lambdas inside initializers keep the lambda as their caller, and attribute arguments stay out of scope. A declared static constructor's id is `Ns.T..cctor()`, the same id both IL passes spell, with no `:void` suffix and no phantom `.ctor()` node beside it.

The frontends degrade gracefully. When a legacy project cannot compile cleanly because framework assemblies are missing, Roslyn still produces `IInvalidOperation` trees and Dosai matches sinks on syntax as a fallback, so high-value flows survive. The project metadata that steers source analysis reads the way MSBuild itself evaluates it: target frameworks, `ImplicitUsings`, `UseWindowsForms`/`UseWPF` and `<FrameworkReference>` items come from the nearest project file and the nearest `Directory.Build.props`/`Directory.Build.targets`, and `<Import>` elements in any of them are followed (relative to the importing file, both path separators, the `MSBuildThisFile*` and `MSBuildProjectDirectory` properties and the two directory-chaining property functions expanded), so a value set only in an imported file is seen (issue #117). Only files inside the scan root are read, a broken or outside-the-tree import is skipped with a diagnostic, and restore's `project.assets.json` contributes the frameworks it resolved, which restore records under `project` (issue #116). Single properties resolve by last definition in evaluation order, so a project's own value beats the props file it imports and a targets file beats both, as MSBuild would decide. Assembly analysis tells the scanned application's own assemblies from its dependencies with one classification (`DependencyAssemblies`, shared by `AssemblyScope` and the data-flow IL pass, issue #107): the nearest `.deps.json` at or above each assembly (within the scan root) lists the application's assemblies as `project` libraries and everything else in that build output is a dependency; without one, restore metadata names the packages by whole assembly name; an assembly built from source is always the application's. The name-prefix heuristic (`System.`, `Microsoft.` and so on) decides only for an assembly nothing in the tree names, and the report says so in `Diagnostics`. The methods inventory and its IL call graph keep the application's assemblies, so a package under `bin/` is never listed as application code whether or not a `.deps.json` sits in the scan root. The call graph leaves a source tree's `bin/` to the source analysis, apart from the calls the tree's own builds place in `.razor` and `.cshtml` files: no source file holds a template, so those calls are read from the build's PDB placement and nothing else is repeated from IL (issue #98). The data-flow pass reads `bin/` whole so flows through packages stay in the graph: a flow confined to dependency code is kept as `Scope: dependency` with its severity capped at low (issue #78), and `--dependency-flows reachable` limits the IL interpretation of dependency assemblies to the methods application code reaches, following interface and virtual dispatch to the types reached code instantiates (rapid type analysis over instantiation evidence from reached bodies: the dead formatters of a logging package stay out while the renderer a reachable path constructs comes back), which cuts the time on trees with large packages while flows through package bodies no reachable path executes are left out. A built source tree defaults to `all` and an assembly-only input (a publish directory or container file system) to `reachable`.

```mermaid
flowchart LR
    Pkg["app.dll"] --> IL["IL method body decode"]
    IL --> Branch["Branch, switch, exception successors"]
    Branch --> Taint["Taint propagation over locals and stack"]
    PDB["Portable PDB"] -->|"sequence points and local scopes"| Taint
    Deps[".deps.json"] -->|"application vs dependency scope"| IL
    Taint --> Slice["Assembly data-flow slices"]
    Taint --> Identity["MethodIdentity with metadata tokens"]
```

## Method identity and evidence

Every method gets a stable identity that includes containing type, name, parameter types, and return type for non-constructors. Ids never contain absolute paths, line numbers, or timestamps, so the same tree analyzed on two machines produces identical ids and meaningful diffs.

```text
Namespace.Type.Method(ParameterType1,ParameterType2):ReturnType
Namespace.Type<T>..ctor(T)
```

Because evidence arrives from several engines, every record can say where it came from. The `AnalysisEvidenceKind` enumeration distinguishes direct observations from summaries and heuristics:

```text
SourceRoslynDirect            AssemblyIlDirect
SourceRoslynSummary           AssemblyIlSummary
SourceRoslynVirtualCandidate  AssemblyIlVirtualCandidate
SourceRoslynDelegateTarget    AssemblyIlDelegateTarget
                              AssemblyIlGeneratedState
ExternalSummary   FrameworkModel   ReflectionHeuristic   LanguageFrontend
SourceUnresolved  SourceCandidate
```

Direct and summary evidence outranks candidates and heuristics when records merge. This is what lets source and binary analysis combine into one picture instead of two unrelated views.

## The data-flow engine

The engine is a pragmatic, symbol-aware taint slicer, not a full SSA solver. One pass of the walker follows this lifecycle:

```mermaid
sequenceDiagram
    participant P as Pattern index
    participant W as Operation walker
    participant G as Graph builder
    participant S as Slicer
    P->>W: seed taint on matched sources
    W->>W: propagate through assignments, calls, returns
    W->>W: replay method summaries at call sites
    W->>G: emit tainted nodes and labeled edges
    W->>S: sink node reached
    S->>S: collect in-slice edges via outgoing-edge index
    S->>S: validate endpoints, derive weakness candidates
```

The source pass selects its operation roots outermost-first (issue #131): method and accessor declarations shadow the arrow clauses and local initializers inside them, every local function is a root of its own (it needs a summary), and the roots no declaration encloses - member initializers, the `=>` bodies of properties and indexers, a primary constructor's base arguments - are walked on their own, pinned to the constructor the compiler runs the initializer in so nodes carry the same method ids the IL pass uses. A member-initializer assignment records its member facts with an origin, so a static field assigned from `Console.ReadLine` mints its source at the initializer line in every method that reads the field; on a built tree a cross-pass slice fingerprint (tree-relative paths, sink name, categories, argument index, with no lines because the passes anchor a node on Roslyn syntax and on the PDB's sequence points, issue #162), filled by the source pass only, has the assembly pass drop the flows the source pass already reported, so each flow is reported once; a key that two genuinely distinct flows share, two calls of one sink name from one chain, is resolved by the claimed sink's statement span, which an assembly sink of the claimed flow sits inside.

Taint enters from matched parameters, attributes, request objects, CLI arguments (including the compiler-synthesized `<Main>$` of top-level-statement programs), and framework entry points. It moves through local variables, field and property assignments with receiver-sensitive keys, passthrough calls, object creation, return values, and interprocedural summaries that record parameter-to-return, parameter-to-sink, and `ref`/`out` parameter-write relationships for local helpers, iterating to a fixpoint so wrapper chains attribute to the outermost method. Lambda parameters passed over tainted receivers or arguments are seeded, delegate invocations and `await` propagate taint, `foreach` loop variables and element or indexer stores taint their collection, and boolean-returning validators stop propagation because a decision is not a payload. Sanitizer patterns stop flow, validator guards such as `Regex.IsMatch` suppress taint on the validated branch while preserving the unvalidated branch, and both record the suppressed flow in `SanitizedFlows` as negative evidence.

```text
   source seed            propagation                sink
┌──────────────┐   ┌──────────────────────┐   ┌───────────────────┐
│ args (cli)   │──▶│ cmd = args[0]        │──▶│ Process.Start(cmd)│
│              │   │ ToString(), Concat() │   │ weakness CWE-78   │
│ [HttpGet] id │   │ helper summaries     │   │ confidence High   │
└──────────────┘   └──────────────────────┘   └───────────────────┘
        │                    │
        │            sanitizer match
        │                    ▼
        │            ┌──────────────────────┐
        └───────────▶│ stop taint, or       │
                     │ suppress validated   │
                     │ branch only          │
                     └──────────────────────┘
```

## Framework providers

Framework detection is a provider model rather than name matching. Each provider emits services with resolved routes, a confidence tier, and a trust zone, and seeds taint on framework entry-point parameters so data-flow analysis sees them as sources.

```mermaid
flowchart LR
    Code["Syntax and symbols"] --> Providers
    subgraph Providers
        Web["aspnetcore-mvc<br/>minimal-api<br/>razor-blazor"]
        RPC["grpc<br/>protobuf<br/>signalr<br/>orleans"]
        Srv["azure-functions<br/>aws-lambda<br/>messaging<br/>background-jobs"]
        AI["mcp<br/>llm<br/>ml-runtime<br/>vector-store"]
    end
    Providers --> Services["Services[] with trust zones<br/>and data classification"]
    Providers --> Endpoints["ApiEndpoints with resolved Path"]
    Providers --> Seed["Taint seeding of entry parameters"]
    Providers --> Findings["SecurityFindings:<br/>endpoint, MCP transport, config"]
    Seed --> Walker["Data-flow walker"]
```

Confidence is tiered honestly. A symbol-resolved base type is `high`, an attribute or name match is `medium`, and textual inference is `low`. Providers never silently promote a heuristic to high confidence, and `Authenticated` stays null unless anonymous access is positively established.

## The crypto pipeline

The crypto analyzer reuses the method and call-graph context for reachability, runs its own operation scan, and correlates material sources to crypto operations with data-flow slices.

```mermaid
flowchart TD
    Code["Source and assemblies"] --> Scan["Crypto operation scan"]
    Code --> Inventory["Method and call graph context"]
    Scan --> Assets["Assets: algorithms, protocols, certificates"]
    Scan --> Materials["Materials: redacted values, SHA-256 fingerprints"]
    Scan --> Findings["Findings: weak algorithms, TLS bypass, low PBKDF2"]
    Inventory --> Reach["Reachability from entry points (graph path required)"]
    Code --> Slice["Crypto-specific data-flow slicing"]
    Slice --> Correlate["Correlate material to operation"]
    Correlate --> Findings
    Reach --> Findings
    Assets --> Export["Dosai JSON or CycloneDX CBOM"]
    Findings --> Export
```

Material values are never emitted in the clear. Dosai emits redacted values and fingerprints, and reachability is best effort by design: it must never fail the analysis, only enrich it. Since schema 4.1.0 the enrichment is also honest about its limits, because a reachability claim requires a graph path from an entry point; when the call graph cannot support one, the file-level fallback is gated off and a diagnostic names the file instead of silently claiming reachability.

## Performance architecture

The data-flow path is expected to run against whole source trees in CI, so the hot loop is indexed end to end.

```text
patterns ──▶ DataFlowPatternIndex ──▶ pre-split by role and hot lookup kind
syntax   ──▶ cached text per node  ──▶ materialized only for code-like matches
edges    ──▶ de-duplicated set     ──▶ indexed by source node for slices
assembly ──▶ .deps.json scoping    ──▶ project vs dependency assemblies
```

Slice construction walks trace nodes and pulls in-slice edges from the outgoing-edge index, keeping it near-linear in trace size rather than scanning every graph edge per slice. Repository CI runs `dataflows --path ./Dosai` as a scaling regression guard, and the harness documented in `scripts/README.md` measures precision and runtime when the pipeline changes.

Symbol analysis (`methods`) has its own scaling story. Virtual and interface dispatch used to scan every concrete type for every call site, which made the phase super-linear in the file count and pinned it to one core; a repository of one hundred thousand files spent most of its run there. The dispatch index now buckets concrete types by interface and base-type original definitions once per compilation, memoizes candidate sets per (target, receiver) symbol pair, and precomputes each type's instantiation flag - so a lookup touches the handful of implementers instead of the whole type list, and repeated call sites of the same method share one result. Both the index's object-creation scan (a binding pass over every member that creates an object) and the per-file Roslyn loop run on a worker team of dedicated large-stack threads (`DedicatedStack.ForEach`, one per processor by default, capped by `DOSAI_SYMBOL_ANALYSIS_WORKERS`) that claim work as they free up; each file's output is a `SourceFileSymbols` collector, and collectors merge in file order, so the slice is byte-identical to a sequential run. Analysis output is locale-independent throughout (invariant-culture casing, number formatting and parsing, ordinal comparisons, enforced by analyzer rules in `Dosai/Globalization.globalconfig`), so the JSON does not change with the scanning machine's locale.

## Output contracts

Three JSON shapes carry almost everything: `MethodsSlice` for inventory, `DataFlowResult` for flows and derived facts, and the crypto result with its CycloneDX mapping. Schema evolution is explicit through `Metadata.SchemaVersion`, and output-visible changes are documented per version in the [migration guides](migration-5.0.md). Graph exporters guarantee that every edge endpoint exists as a node, and XML exports escape source-derived text so output injection is not a vector.

## Where to extend

The cleanest extension points are custom data-flow [patterns](dataflow-patterns.md) and [pattern packs](pattern-packs.md) for new source and sink knowledge, framework providers for new hosting surfaces, and crypto misuse rules for new weakness classes. The [compiler engineering notes](compiler-engineering.md) close with the current limitation list and recommended next steps for analyzer work.
