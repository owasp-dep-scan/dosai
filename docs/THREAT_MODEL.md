# Dosai Threat Model

## Scope

This threat model covers Dosai as a local/CI analysis tool that parses .NET source code, assemblies, NuGet restore metadata, and package files to produce JSON and graph outputs.

## Assets

| Asset                                     | Security goal                                                                      |
| ----------------------------------------- | ---------------------------------------------------------------------------------- |
| Analyst workstation / CI runner           | Avoid code execution, path traversal, resource exhaustion beyond expected analysis |
| Source code and assemblies under analysis | Preserve confidentiality and integrity                                             |
| Generated JSON/graph outputs              | Maintain accuracy and prevent misleading metadata injection                        |
| Package/PURL metadata                     | Preserve supply-chain correlation correctness                                      |
| Temporary files and output paths          | Avoid unsafe writes/deletes                                                        |

## Trust boundaries

```mermaid
flowchart LR
    UntrustedRepo[Untrusted repo / package] --> Parser[Dosai parsers]
    Parser --> Output[JSON / GraphML / GEXF]
    PackageMeta[restore / lock / config files] --> PURL[PURL resolver]
    Suppressions[--suppress JSON] --> Analyzer[Findings filtering]
    CLI[CLI args] --> OutputPaths[Output file paths]
    Output --> Analyst[Analyst tools]
```

## Entry points

- `methods --path <file|directory|nupkg>`
- `dataflows --path <file|directory>`
- `--patterns <json>` and `--suppress <json>` (repo-supplied files parsed by the tool)
- `--mcp-allowlist <file>` on `methods` (policy file read by the methods analysis when MCP transport integrity findings are computed)
- `--o`, `--callgraph-out`, `--graph-out`
- assembly loading/reflection for managed assemblies
- source parsing via Roslyn
- PURL source files parsed from the tree: `project.assets.json`, `*.deps.json`, `packages.lock.json`, `paket.lock`, `packages.config`, and `.csproj` package references
- XML/graph consumers downstream

## Threats and mitigations

| Threat                                   | Scenario                                                                     | Existing mitigation                                                                                                                                                                                                                      | Future hardening                                 |
| ---------------------------------------- | ---------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------ |
| Arbitrary code execution during analysis | Malicious assembly triggers code execution                                   | IL call graph and data-flow analysis read metadata and method bodies; reflection inventory avoids running target code intentionally                                                                                                      | Prefer metadata-only loading everywhere possible |
| Dependency load confusion                | Analyzer resolves unexpected local assemblies                                | Search paths are local to target/runtime, and `.deps.json` scoping prefers project assemblies in app output directories; `project.assets.json` `packageFolders` entries are accepted only when absolute, non-UNC, and under the scan root or equal to a packages folder the analyst's machine configures (`NUGET_PACKAGES`, `NUGET_FALLBACK_PACKAGES`, the default global packages folder, the user-level `NuGet.Config`), never one a `NuGet.config` inside the tree names, and every other entry is skipped with a diagnostic; UNC import paths in MSBuild files are refused by shape before any existence probe | Add strict mode limiting assembly load roots     |
| Path traversal in nupkg extraction       | Malicious archive entry writes outside temp dir                              | Every entry routes through `SafeZipExtraction.ExtractEntry`: names that are rooted or drive-qualified, or contain a parent segment or a backslash, are refused before any write, the resolved destination must sit under the extraction root (ordinal compare, case-insensitive on Windows), files are written without overwrite, and each refused entry is reported once in the slice `Diagnostics` while analysis proceeds | Route any future archive format (e.g. tar) through the same containment check    |
| Resource exhaustion                      | Huge source tree or malformed syntax                                         | Roslyn parsing may consume memory/CPU                                                                                                                                                                                                    | Add timeout/max-file/max-size options            |
| Output injection                         | Source strings appear in GraphML/GEXF                                        | XML output escapes the five markup characters as entities and replaces XML 1.0-invalid characters and lone surrogates with U+FFFD through one shared escaper (`XmlText`); Mermaid labels are escaped                                     | Add tests for more special characters            |
| False confidence                         | Missing refs or inferred runtime behavior produce incomplete graphs          | Invalid-operation fallback captures some legacy cases; evidence kinds separate direct, framework, reflection, and heuristic facts; inferred dispatch edges carry `exact`/`rta-candidate`/`cha-candidate` confidence; diagnostics emitted | Add more confidence scores per edge and slice    |
| PURL misattribution                      | Namespace prefix maps to wrong package, two sources disagree on a version, or two projects restore different versions | Longest-prefix best-effort matching; each record resolves in its own project, so each project keeps the version it restores; version splits across projects and disagreements within one are reported in the `Diagnostics` of both `methods` and `dataflows` output; `ResolutionFacts` names the source and project of each purl | Per-version call-graph nodes for shared external methods |
| Pattern abuse                            | User pattern regex causes backtracking                                       | Regex patterns are supported; catastrophic literal regexes in the analyzed code are themselves reported as ReDoS candidates (CWE-1333)                                                                                                   | Add regex timeout for user patterns              |
| Hijacked child-process executable        | The scanned tree supplies `dotnet` or `Rscript`, and a bare executable name resolves into the tree when Dosai starts one of its own child processes (on Unix `Process.Start` searches the working directory before `PATH`, and Dosai often runs with the scanned tree as its working directory; a `PATH` entry of `.`, an empty entry or an absolute entry inside the tree does the same). A repository `.Rprofile` is read by an Rscript started in the tree | Child processes start only from resolved absolute paths (`Dosai/Infrastructure/SafeProcess.cs`): `DOTNET_HOST_PATH` first, then the host running Dosai when it is dotnet, then `DOTNET_ROOT` and `PATH` entries that are absolute directories outside the excluded roots; relative, empty and `.` entries are skipped, and any entry with a `node_modules` segment is refused outright, because npm and npx put every ancestor's `node_modules/.bin` on PATH. The excluded roots are the scan root, the process working directory, and the MCP server's confinement root, plus the repository root of each (the nearest ancestor holding a `.git` directory or worktree file, `.hg` or `.svn`): a repository root above the scan root is an ancestor of every root the caller passes, and its `node_modules/.bin` is exactly what npm and npx put on PATH. The comparison is physical: the PATH entry and every root are resolved through their links before the containment test, so a repository reached through an alias (as /tmp is /private/tmp on macOS) still refuses an entry the tree planted. The list-runtimes probe is memoized once per process with the first analysis's roots, which is why the MCP root covers every later tree the server can be asked about; `dotnet --list-runtimes` runs with a neutral temp working directory. Rscript is never resolved from PATH at all: the R native parser runs only when the environment sets `DOSAI_RSCRIPT` to an absolute Rscript executable outside every excluded root, so no PATH entry a scan can influence can name the executable the frontend runs; Rscript runs with a neutral temp working directory and is launched with `--vanilla` so repository R startup files are not read. The opt-in `--restore`/`--build` execution of MSBuild stays as documented below | Route any new launch site through the same helper |
| MCP root confinement bypass              | An MCP client points a tool argument (including `patterns`) at a path outside `--mcp-root`, or plants a symbolic link inside the root that resolves outside it, or reads file content through a pattern-file parse error | Every path-valued tool argument and the effective `--path`/`--patterns` (defaults included) are re-checked with symbolic links resolved on every existing component of candidate and root alike, on every request; while confinement is active the tree walk skips links whose target resolves outside the root and re-checks each directory's physical location at descent time, so a directory swapped after its parent was listed cannot be listed through; and every tree read goes through the confined open (see "Reading tree files" below), which refuses a file whose opened handle does not name the location the path resolved to. A pattern file that is not valid JSON is answered with one generic message that never quotes its content | Keep the path-argument list and the tool schema pinned together by tests |

## Reading tree files and other hostile content

Everything in the scanned tree is untrusted content. Four standing rules govern how Dosai touches it; each is pinned by tests, and a change that breaks one should fail the suite.

### Reading tree files: the confined open

Every read of a tree file goes through `SafeFileRead.OpenRead` (`Dosai/Infrastructure/SafeFileRead.cs`), which opens the file once and does its check on the opened handle, so there is no gap between the check and the read for a swap to land in. On Unix the descriptor comes from libc `open` with `O_NONBLOCK | O_CLOEXEC | O_NOCTTY`, so a FIFO named like a source file opens without blocking; the read then caps at the stat size, so a device reached through a symlink reports zero bytes and costs nothing. On Windows the handle comes from `File.OpenHandle`, and anything whose file type is not a disk file is refused; a FIFO, a pipe or a socket has no stat size on Unix and is refused the same way.

While a confinement scope is active (`--mcp-root`), the open must provably name a file inside the root. Linux reads the descriptor's true path from `/proc/self/fd` and Windows asks `GetFinalPathNameByHandleW`; both report where the opened handle actually points, so a link planted between the argument check and the open is still caught. macOS cannot ask a descriptor for its path portably (fcntl is variadic, and variadic calls pass arguments on the stack on Apple silicon, which a fixed-arity P/Invoke cannot satisfy), so there the file is opened through a component walk from the confinement root with `O_NOFOLLOW`, which fails closed when any component was swapped for a link during the walk. Reads that legitimately leave the tree, such as restore-cache assemblies from a machine-configured package folder, pass that folder as an additional allowed root.

### The hard-link limit

A hard link inside the root to a file outside it passes every path-based and handle-based check by construction: the in-root name is a real name of the outside inode, so there is no link to resolve and no different location to compare. Refusing such files would need a link-count heuristic that breaks legitimate multi-linked files, so path confinement does not stop hard links. Exploiting this needs write access inside the confinement root and, on Linux with `protected_hardlinks` in effect, rights over the target file as well; a test pins this documented behaviour rather than a refusal.

### Non-regular files

A FIFO, a pipe, a socket, or a device named like a source file, project file, or assembly is not content. The confined open refuses them instead of reading: a FIFO would otherwise block the scan forever on its first read, and a symlink to `/dev/zero` (git stores symlinks, so a cloned repository can carry one) would otherwise be read until the process runs out of memory. Regular files in the same tree are still analyzed, and the refusal is reported like any unreadable file.

### Executable resolution

The rule for child executables is the physical one described in the "Hijacked child-process executable" row above: a set of excluded roots compared through resolved links, so no tree, working directory, or MCP-managed tree can supply an executable, and no alias spelling of those roots can be used to dodge the check. The excluded roots are the working directory, the analysis root, and the MCP root, each widened with its repository root (the nearest ancestor holding a `.git` directory or worktree file, `.hg` or `.svn`), because an ancestor's `node_modules/.bin` that npm or npx put on PATH sits above the scan root and outside every root the caller passes. Independently of the roots, no PATH or `DOTNET_ROOT` entry with a `node_modules` segment is searched, compared case-insensitively since Windows does not distinguish `Node_Modules` from `node_modules`. Rscript is not resolved from PATH at all: the R native parser runs only when `DOSAI_RSCRIPT` names an absolute file outside every excluded root, and a value that names a file inside them (the scanned tree included) is refused.

### Tree content as path segments

A value read from tree content becomes one path segment of a machine location only through `PathSegments.IsSafeSegment` and its framework-name and NuGet-version checks (`Dosai/Infrastructure/PathSegments.cs`): non-empty, not `.` or `..`, no separators, no colon, no control characters, not rooted on any operating system; framework names must additionally match NuGet package id characters and runtimeconfig versions must parse as a NuGet version. Multi-segment values (a restore library path, a compile asset) are split and checked segment by segment. An in-tree package folder is compared physically with the scan root, and every assembly read from such a folder must resolve back into the physically resolved folder, so a link planted in the tree cannot point the compiler's metadata at a machine location. For the same reason an assembly the tree reaches only through a link whose target is outside the tree is neither inspected nor referenced; source files keep following links as documented above. Every refusal names the assets file and the refused value, once per distinct value per root, and never names the resolved outside location.

### Regexes over tree content

Every regex that runs on tree content uses `RegexOptions.NonBacktracking`, so a hostile file cannot make a match attempt quadratic. Two guards enforce this: one reflects over every static Regex member of the assembly, and one scans the sources for new static `Regex.` calls or `new Regex(` with a literal pattern. The allowlist is short and commented: user-supplied `--patterns` regexes keep their backtracking semantics by design and are compiled once with a one-second match timeout, so a catastrophic pattern costs one second per attempt and the timeout counts as no match with a diagnostic, the bounded ReDoS detector parses user pattern strings capped at 200 characters, `dotnet --list-runtimes` output is not tree content, and a few lookaround splitters only ever see one identifier or one rendered display string.

## Data-flow specific risks

Dosai data-flow slices are triage artifacts, not proof of exploitability. Exploit chains (introduced in schema 4.1.0; the current schema is 5.2.0) connect entry points to sinks through the reconstructed call graph and label the exposure, but they remain static evidence derived from the same graph, not a demonstration that an exploit works.

False positives can occur when:

- validation/sanitization is not modeled or a custom validator has different semantics than a configured sanitizer pattern (suppressed flows are recorded in `SanitizedFlows`, so the negative evidence is visible)
- a variable is tainted by name but constrained by control flow
- in source mode, the input went into a list, an array or a builder of an object and the variable is then given another object (`row.Cells.Add(input); row = new Row(); Run(row.Cells[0])`): what went into it stays under the variable's name
- syntax fallback captures an unresolved API shape
- inferred framework, DI, dispatch, or reflection evidence over-approximates runtime behavior

False negatives can occur when:

- a lambda is written before the variable that it reads is given the input, in source mode: its body is followed with the values at the place where it is written
- in assembly mode, a method returns a field that is not the backing field of an auto-property, and the input was stored in it by a method other than the caller
- in source mode, a method stores the input in a static field and a sink is reached with it two or more calls further on: the flow then starts at the method that reads the field, and no slice names the one that stored the input
- more than 8 sources reach one sink through one value in source mode: each of the first 8 gives a flow, and `Diagnostics` counts such sinks
- in assembly mode, a value is written into a field or an array element that is passed by `ref` or `out`
- in source mode, a value is written into an array element that is passed by `ref` or `out`
- in source mode, a method outside the tree writes the input into a field that is passed to it by `ref` or `out` (`Interlocked.Exchange(ref _name, input)`)
- in source mode, a primary constructor hands the input to its base class (`class Sized(string text) : Base(text)`)
- in source mode, the input comes into a member of an object in another method than the one that reads it, or the object gets another name (`job.Tool = input; Start(job)`, `Fill(job, input); Run(job.Tool)`, `var next = job; Run(next.Tool)`). `Start(new Job { Tool = input })` is followed
- in assembly mode, a method puts its argument into a builder or a collection and uses that in the same method, or puts it into one that the caller passed
- a method gives a member a value without input and then calls another method that stores the input in it (`_text = ""; Load(); Run(_text)`)
- flow crosses method boundaries that summaries do not model; summaries iterate to a fixpoint whatever the length of a call chain, cover `ref`/`out` writes, and seed lambda and async propagation, so the remaining gap is deep object graphs and unmodeled helpers rather than wrappers. The repeated visits to one method end when they have cost a fixed amount of work, and `Diagnostics` then has a line that ends in `flows through them may be missing`
- taint is stored in object graphs not tracked field-sensitively; `foreach` variables and element/indexer stores are tracked, but arbitrary aliasing is not
- dynamic/reflection calls hide sink invocations
- dynamic framework dispatch is driven by configuration not visible in source or IL metadata

## Supply-chain/PURL risks

PURL fields correlate symbols to packages using restore/deps metadata. They do not imply vulnerability by themselves.

Recommended analyst workflow:

1. Match `Purls[]` against vulnerability intelligence.
2. Confirm package version from SBOM/package manager.
3. Review slice code and endpoint exposure.
4. Verify exploitability manually.

## Opt-in restore/build execution (--restore / --build)

`--restore` and `--build` make Dosai invoke `dotnet` against the target repository before
analysis, because restoring output and build output give semantic binding its full-fidelity
reference set. Both are **off by default** and deliberately not exposed through the MCP
server: restoring evaluates MSBuild props/targets (including `Directory.Build.*` imports and
inline tasks from restored packages), and building additionally runs source generators and
pre/post-build targets - that is executing code from the repository under inspection, a trust
decision the operator must make consciously.

Mitigations when the flags are used:

- One invocation per solution or project, capped at 50 project files, with per-target timeouts
  (5 min restore, 10 min build) and an aggregate budget per scan (10 min restore, 20 min
  build); the remaining budget also caps each target's own timeout, so the budget is a hard
  wall-clock ceiling. Leftover targets are skipped with a stderr note and analysis proceeds
  as-is.
- A timeout kills the whole process tree (`Kill(entireProcessTree)`).
- Failures, missing `dotnet`, and unreadable projects degrade to analyzing the tree as-is;
  they never fail the scan and never retry.
- Reading `project.assets.json` (the default, no-flag path - `NuGetRestoreCache`) evaluates
  no target code: it only locates already-restored assemblies in the NuGet packages cache and
  opens them read-only, unpinned, with delete-sharing.

## Caller-named restore output (--restore-output)

Dosai does not read outside the scanned tree on its own initiative. A build with the artifacts output layout or a redirected obj folder keeps `project.assets.json` outside the project folder, and the repeatable `--restore-output <file>` option (accepted by `methods`, `dataflows`, `crypto` and `agent-context`) is how the caller names such a file. Nothing in the tree can add one.

The named file is content that may be as hostile as the tree. It is opened through the confined open, only when it is a regular file named `project.assets.json`, and it is used only when `project.restore.projectPath` names a project file of the scanned tree, compared with links resolved. The recorded path is probed only when it is a local absolute path with the file name of one of those projects. No other file beside it is read. Its `packageFolders` entries, library paths and asset names pass the same checks as those of a file in the tree, so naming a file gives it no more trust than an in-tree one. A refused file is named in `Diagnostics`. A caller that takes the file's location from the tree, such as from an MSBuild property, chooses what is named and is bound by these checks.

`RestoreOutputFiles` is the one place that lists the restore output of a scan root, and a test fails when another line of `Dosai/` spells the file name as a whole string.

## Analyst-named trusted package folders (--trust-package-folder / DOSAI_TRUSTED_PACKAGE_FOLDERS)

By default a `packageFolders` entry from the tree is followed only when it sits under the scan
root or matches a packages folder the analyst's machine configures through NuGet itself, so a
hostile tree cannot point the resolver at arbitrary machine locations. The repeatable
`--trust-package-folder <dir>` option (accepted by `methods`, `dataflows`, `crypto` and
`agent-context`) and the `DOSAI_TRUSTED_PACKAGE_FOLDERS` environment variable (path-list
separated, read the same way for hosts such as the MCP server) widen that set for one run:
a cache restored by another account or environment, for example a CI service running as
`SYSTEM` on Windows, a cache mounted read-only from a build container, or a shared offline
folder.

This is an explicit trust decision by the analyst and it re-opens the dependency load
confusion the default rule closes: a folder named this way is treated like the analyst's own
`NUGET_PACKAGES`, so anything planted there becomes a metadata reference for the scan. The
mechanics stay the same as for configured folders: the value must be an absolute local path,
never a network (UNC) or device path, and it is compared with the `packageFolders` entry by
full path, so it must name the folder the way the assets file does (a symbolic link such as
`/tmp` for `/private/tmp` does not match). A folder that fails the checks (relative, UNC,
or not existing) is refused with a `Diagnostics` entry naming the value; the skip diagnostic
for an untrusted `packageFolders` entry names the option so the analyst can find it. Changing
NuGet's own configuration instead (`NUGET_FALLBACK_PACKAGES`, the user-level `NuGet.Config`)
keeps working without this option and affects what NuGet itself does on later restores, which
the option deliberately does not.

## Security objectives

- Do not execute analyzed code.
- Do not write outside requested output paths/temp directories.
- Keep graph outputs structurally valid.
- Make uncertainty visible through diagnostics and metadata.
- Preserve enough source location data for human review.

## Non-goals

- Perfect static vulnerability detection.
- Full interprocedural alias analysis.
- Runtime exploit simulation.
- Replacement for SAST, SCA, or manual review.

## Abuse cases

```text
Attacker publishes malicious repo
        │
        ▼
CI runs dosai on PR/source
        │
        ├── tries parser crash / DoS
        ├── tries graph output injection
        ├── tries path traversal in package archive
        └── tries misleading package metadata
```

Dosai should fail closed where feasible: preserve host safety, emit diagnostics, and avoid producing malformed output.

## Prompt and AI inventory handling (since schema 4.0.0)

Dosai's AI inventory (`AiComponents[]`) records system prompts found in source. Prompts can
contain secrets and proprietary IP, so the default output is redacted: a SHA-256 prefix and the
first 200 characters only. Candidate prompts that look secret-shaped (connection strings,
key/value credential pairs, PEM blocks, JWT/SAS/PAT token shapes) are withheld entirely and
`--include-prompt-text` cannot override that. Full text for benign prompts is emitted solely
under the explicit `--include-prompt-text` flag, and the MCP `dosai.ai_components` tool follows
the same default (the flag is not reachable through MCP). On-disk model artifacts are hashed
(SHA-256) without being uploaded anywhere; artifacts over 256 MB are inventoried with size but
without a hash so a vendored multi-GB model does not stall every run. Hashes are stable across
runs so BOM diffs are meaningful.

## MCP server data exposure

`dosai mcp` is a JSON-RPC server whose tools analyze **whatever path the client supplies**.
Analysis output carries source-derived text: dataflow nodes embed literal code snippets
(hardcoded secrets included), and endpoint/raw-URL lists. Treat the server as a read-capable
channel into every directory the process can access:

- Run `dosai mcp` only for clients you would trust with read access to those trees.
- Use `mcp --mcp-root DIR` to confine the server to paths under `DIR`. Every path-valued tool
  argument (`path`, `patterns`, `input`) and the `--path`/`--patterns` server defaults are
  checked with symbolic links resolved on every existing component, so a link placed under the
  root cannot point a call at a directory outside it, and while confinement is active the tree
  walk skips links whose target resolves outside the root. With confinement enabled,
  out-of-root paths fail the call instead of being analyzed. A pattern file that is not valid
  JSON fails with a generic message that never quotes its content.
- The allowlist that decides which stdio transport commands are treated as policy-approved
  when MCP transport integrity findings are computed belongs to the `methods` command
  (`methods --mcp-allowlist FILE`); the `mcp` command has no allowlist option. A missing file
  disables the allowlist (nothing is policy-approved).
- The tool surface is read-oriented (`dosai.methods`, `dosai.dataflows`, `dosai.crypto`,
  `dosai.agent_context`, `dosai.services`, `dosai.ai_components`, `dosai.query`,
  `dosai.exploit_chains`, `dosai.attack_surface`, `dosai.reachability`), and every tool is a
  thin wrapper over one analyzer entry point, so no analysis logic or file writing is reachable
  through the server.
- Prompt _text_ is not exposed through MCP regardless of flags (see above).
