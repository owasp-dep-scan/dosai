using System.Collections.Immutable;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Depscan.Assemblies;
using Depscan.Frameworks;
using Depscan.Infrastructure;
using Depscan.Model;
using Depscan.Projects;
using Depscan.References;
using Depscan.Reports;
using Depscan.Source;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.VisualBasic;
using CSharpCompilationUnitSyntax = Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax;
using VisualBasicCompilationUnitSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax.CompilationUnitSyntax;

namespace Depscan.DataFlow;

public enum DataFlowPatternTarget
{
    Source,
    Sink,
    Passthrough,
    Sanitizer
}

public enum DataFlowPatternKind
{
    Symbol,
    Method,
    Type,
    Namespace,
    Name,
    Parameter,
    Attribute,
    Code
}

public enum DataFlowMatchKind
{
    Contains,
    Exact,
    Prefix,
    Suffix,
    Regex
}

public sealed class DataFlowPattern
{
    public DataFlowPatternTarget Target { get; set; }
    public DataFlowPatternKind Kind { get; set; } = DataFlowPatternKind.Symbol;
    public DataFlowMatchKind Match { get; set; } = DataFlowMatchKind.Contains;
    public required string Pattern { get; set; }
    public string? Category { get; set; }
    public string? Purl { get; set; }
    public string? Description { get; set; }
    public List<string> TaintKinds { get; set; } = [];
    public List<string> RemovesTaintKinds { get; set; } = [];
    /// <summary>
    ///     Sanitizers only: the sink categories this sanitizer neutralizes. Empty keeps the
    ///     historic behavior (the flow stops for every sink); a non-empty list lets the flow keep
    ///     going and suppresses it only at sinks of these categories, so `HtmlEncode` stops XSS
    ///     but not a command injection through the same value.
    /// </summary>
    public List<string> SanitizesCategories { get; set; } = [];
    /// <summary>
    ///     Sinks only: the parameter names whose argument is the dangerous one (`pattern` of
    ///     `Regex.Replace`, `sql` of `ExecuteSqlRaw`). Empty makes every argument a sink, as
    ///     before; `this` names the receiver.
    /// </summary>
    public List<string> SinkParameters { get; set; } = [];
    /// <summary>
    ///     Sinks only: the pattern matches only a call whose target binds nothing, a member of
    ///     the error type Roslyn invents for a reference the tree could not resolve (a missing
    ///     package). A resolved call never matches, so a bare method-name fallback cannot make
    ///     the copies a tree binds (string, Array, the app's own types) file sinks (issue #163).
    ///     The assembly pass skips the pattern: its metadata always resolves. Kept out of the
    ///     report, whose description of the pattern carries the same fact.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool UnboundOnly { get; set; }
    /// <summary>
    ///     Sources only: the pattern judges the receiver's conventional name instead of what the
    ///     read binds to, so it matches only a member read whose receiver is a field or whose
    ///     receiver's type resolves to nothing (a WebForms designer field of a page that binds
    ///     nothing). A local or a parameter has a declaring type its name says nothing about,
    ///     so a Dictionary loop variable named <c>input</c> is not a control (issue #165). Code
    ///     sources never reach the assembly pass. Kept out of the report, whose description of
    ///     the pattern carries the same fact.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ReceiverNameOnly { get; set; }
    /// <summary>
    ///     Sources only: the controls, with the types derived from them, whose reads the pattern
    ///     does not judge. They inherit the member it names but show a value no user enters: a
    ///     WPF <c>ProgressBar</c> has the same <c>RangeBase.Value</c> as a <c>Slider</c>. Kept
    ///     out of the report, as <see cref="UnboundOnly" />.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> ExcludedReceiverTypes { get; set; } = [];
    /// <summary>
    ///     Sinks only: the pattern judges a copy into a caller-chosen destination, so it does
    ///     not judge a copy whose destination argument's static type is
    ///     <c>System.IO.MemoryStream</c> — an upload buffered in memory writes no file, however
    ///     the copy reads. Kept out of the report, as <see cref="UnboundOnly" />.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SkipInMemoryDestination { get; set; }
    public string Confidence { get; set; } = "Medium";
    /// <summary>Optional severity override (info/low/medium/high/critical). Empty falls back to the per-category default.</summary>
    public string? Severity { get; set; }
    /// <summary>
    ///     The built-in pattern pack this pattern belongs to (<c>crypto</c>, <c>aspnet</c>, ...), or
    ///     <c>custom</c> for a pattern from a <c>--patterns</c> file; null for the base patterns
    ///     every run carries. Lets a report say which packs matched each slice (issue #106).
    /// </summary>
    public string? Pack { get; set; }

    /// <summary>
    ///     The pattern's compiled regex, never serialized. A <c>--patterns</c> regex is compiled
    ///     at load with the user-pattern match timeout; a built-in regex is compiled on first
    ///     use (without a timeout, linear-time where its syntax allows). Set only through
    ///     <see cref="DataFlowAnalyzer.UserPatternRegex" />, which publishes it race-free.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public System.Text.RegularExpressions.Regex? CompiledRegex
    {
        get => Volatile.Read(ref compiledRegex);
        set => Volatile.Write(ref compiledRegex, value);
    }

    internal System.Text.RegularExpressions.Regex? compiledRegex;

    /// <summary>
    ///     How many match attempts of a user regex hit the match timeout. A timed-out value
    ///     counts as no match for that value only; the pattern keeps running on every later
    ///     value. Updated with <see cref="Interlocked" /> from the worker threads.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int TimeoutCount => Volatile.Read(ref timeoutCount);

    internal int timeoutCount;
}

public sealed class DataFlowPatternSet
{
    public List<DataFlowPattern> Sources { get; set; } = [];
    public List<DataFlowPattern> Sinks { get; set; } = [];
    public List<DataFlowPattern> Passthroughs { get; set; } = [];
    public List<DataFlowPattern> Sanitizers { get; set; } = [];
    public List<string> PatternPacks { get; set; } = [];
}

public sealed class DataFlowMethodSummary
{
    public required string Method { get; set; }
    public List<int> ReturnParameterIndexes { get; set; } = [];
    public List<int> SinkParameterIndexes { get; set; } = [];
    /// <summary>
    ///     Indexes of parameters this method forwards as the destination of a copy sink
    ///     (<see cref="DataFlowPattern.SkipInMemoryDestination" />): a call site passing a
    ///     <c>MemoryStream</c> there writes no file, so the interprocedural slice is
    ///     suppressed there even though the summary recorded the sink parameter. Internal,
    ///     like <see cref="OutSourceConfidence" />.
    /// </summary>
    internal List<int> MemoryDestinationParameterIndexes { get; } = [];
    /// <summary>
    ///     Indexes of <c>out</c>/<c>ref</c> parameters written inside the method. By-value
    ///     parameter assignments are excluded: reassigning a by-value parameter is local to the
    ///     callee and never reaches the caller.
    /// </summary>
    public List<int> OutParameterIndexes { get; set; } = [];
    /// <summary>
    ///     Source categories observed flowing into each out/ref parameter, keyed by parameter
    ///     index, a helper assigning an out param from a pattern-matched source lets call sites
    ///     mint that source for the out local even when no argument is tainted. Keyed per index so
    ///     a source reaching one out parameter cannot mint taint for a sibling that only ever
    ///     receives a literal.
    /// </summary>
    public Dictionary<int, List<string>> OutSourceCategories { get; set; } = [];

    /// <summary>
    ///     The lowest confidence of the source patterns behind each entry of
    ///     <see cref="OutSourceCategories" />, keyed by the same parameter index: the source a
    ///     call site mints for an out local carries it, so a Low-confidence match keeps demoting
    ///     the slices it starts (issue #167). Internal, the report carries no summary rows.
    /// </summary>
    internal Dictionary<int, string> OutSourceConfidence { get; } = [];

    /// <summary>
    ///     The parameters written into each <c>out</c> or <c>ref</c> parameter, by index. A call site
    ///     needs it for the arguments it passes by reference: <c>Swap(ref a, ref b)</c> moves one to the other.
    /// </summary>
    internal Dictionary<int, HashSet<int>> OutParameterInputs { get; } = [];
    public List<string> SinkCategories { get; set; } = [];
    public List<string> TaintKinds { get; set; } = [];
    public List<string> FieldPaths { get; set; } = [];
    public string SummaryKind { get; set; } = "InferredLocal";
    public string Confidence { get; set; } = "Medium";
    public MethodIdentity? Identity { get; set; }
    public AnalysisEvidenceKind EvidenceKind { get; set; } = AnalysisEvidenceKind.Unknown;
    public List<AnalysisEvidence> Evidence { get; set; } = [];

    /// <summary>Source categories the method returns (a wrapper over a request, environment or console read), so a call site is a source.</summary>
    internal List<string> ReturnSourceCategories { get; } = [];

    /// <summary>
    ///     The lowest confidence of the source patterns behind <see cref="ReturnSourceCategories" />:
    ///     the source a call site mints for the return carries it, so a Low-confidence match keeps
    ///     demoting the slices it starts one call away (issue #167).
    /// </summary>
    internal string ReturnSourceConfidence { get; set; } = "Medium";

    /// <summary>Receiver members (<c>this</c> fields, properties and captured primary-constructor parameters) the method returns.</summary>
    internal List<string> ReturnMembers { get; } = [];

    /// <summary>Receiver members whose value reaches a sink inside the method, so a call on a receiver holding taint in one of them reaches the sink.</summary>
    internal List<string> ReceiverSinkMembers { get; } = [];

    /// <summary>Receiver members each parameter is stored into (a constructor, a setter, a <c>Set(value)</c> method), keyed by parameter index.</summary>
    internal Dictionary<int, List<string>> MemberWrites { get; } = [];

    /// <summary>Members the method assigns from a source, with the source categories.</summary>
    internal Dictionary<string, List<string>> MemberSources { get; } = [];

    /// <summary>How often the method's body may still be walked.</summary>
    internal RevisitLimit Visits { get; } = new(RevisitLimit.MaxSourceWork);
}

/// <summary>
///     Facts about fields and properties that hold across methods. A member assigned from a
///     source anywhere in the tree (a constructor storing an environment variable) is a source
///     wherever it is read, because the method that reads it cannot see the assignment.
/// </summary>
internal sealed class DataFlowMemberFacts
{
    public Dictionary<string, List<string>> SourceCategories { get; } = new(StringComparer.Ordinal);

    /// <summary>
    ///     The lowest confidence of the source patterns behind each entry of
    ///     <see cref="SourceCategories" />, keyed by the same member key: the source minted for a
    ///     read of the member carries it, so a Low-confidence match keeps demoting the slices it
    ///     starts across methods (issue #167).
    /// </summary>
    public Dictionary<string, string> SourceConfidence { get; } = new(StringComparer.Ordinal);

    /// <summary>
    ///     Where a member's source was assigned, when the assignment is a member initializer
    ///     (issue #131), with the initializer's own file (its path is made tree-relative where
    ///     the node is written, so two files of one name stay apart): the source node of a slice through that member is minted at the
    ///     initializer, exactly where the IL pass places it. Constructor-stored members keep no
    ///     origin and mint at the read site as before.
    /// </summary>
    public Dictionary<string, (string FilePath, int LineNumber, Microsoft.CodeAnalysis.SyntaxNode Anchor, IMethodSymbol? Owner)> Origins { get; } = new(StringComparer.Ordinal);

    /// <summary>The methods that read each member, which a new source in it concerns.</summary>
    public Dictionary<string, HashSet<string>> Readers { get; } = new(StringComparer.Ordinal);

    private HashSet<string> _grown = new(StringComparer.Ordinal);

    public void AddSources(string member, IEnumerable<string> categories, string confidence)
    {
        if (!SourceCategories.TryGetValue(member, out var held))
        {
            SourceCategories[member] = held = [];
        }

        foreach (var category in categories.Where(category => !held.Contains(category, StringComparer.Ordinal)))
        {
            held.Add(category);
            _grown.Add(member);
        }

        SourceConfidence[member] =
            TransparencyBuilder.LowerConfidence(SourceConfidence.GetValueOrDefault(member, "Medium"), confidence);
    }

    /// <summary>The members that took a new source since the last call.</summary>
    public HashSet<string> TakeGrown()
    {
        var grown = _grown;
        _grown = new HashSet<string>(StringComparer.Ordinal);
        return grown;
    }

    public void AddReader(string member, string method)
    {
        if (!Readers.TryGetValue(member, out var readers))
        {
            Readers[member] = readers = new HashSet<string>(StringComparer.Ordinal);
        }

        readers.Add(method);
    }
}

public sealed class DataFlowNode
{
    public required string Id { get; set; }
    public required string Kind { get; set; }
    public required string Name { get; set; }
    public string? Symbol { get; set; }
    public string? Type { get; set; }
    public string? Purl { get; set; }
    public string? Code { get; set; }
    public string? Path { get; set; }
    public string? FileName { get; set; }
    public string? Namespace { get; set; }
    public string? ClassName { get; set; }
    public string? MethodName { get; set; }
    public int LineNumber { get; set; }
    public int ColumnNumber { get; set; }
    public bool IsSource { get; set; }
    public bool IsSink { get; set; }
    public List<string> MatchedPatterns { get; set; } = [];
    public string? Category { get; set; }
    public MethodIdentity? MethodIdentity { get; set; }
    public List<AnalysisEvidence> Evidence { get; set; } = [];
    public Dictionary<string, string> Properties { get; set; } = [];
}

public sealed class DataFlowEdge
{
    public required string Id { get; set; }
    public required string SourceId { get; set; }
    public required string TargetId { get; set; }
    public required string Kind { get; set; }
    public string? Label { get; set; }
    public string? SourcePurl { get; set; }
    public string? TargetPurl { get; set; }
    public string? Path { get; set; }
    public string? FileName { get; set; }
    public int LineNumber { get; set; }
    public int ColumnNumber { get; set; }
}

public sealed class DataFlowSlice
{
    public required string Id { get; set; }
    public required string SourceId { get; set; }
    public required string SinkId { get; set; }
    public List<string> NodeIds { get; set; } = [];
    public List<string> EdgeIds { get; set; } = [];
    public string? SourceCategory { get; set; }
    public string? SinkCategory { get; set; }
    public string? SourcePurl { get; set; }
    public string? SinkPurl { get; set; }
    public List<string> Purls { get; set; } = [];
    public string? SinkArgument { get; set; }
    public int? SinkArgumentIndex { get; set; }
    public string? Summary { get; set; }
    public List<string> TaintKinds { get; set; } = [];
    public List<string> FieldPaths { get; set; } = [];
    public string Confidence { get; set; } = "Medium";
    /// <summary>
    ///     Derived severity (info/low/medium/high/critical) from the sink pattern or the per-category
    ///     default, capped at low for a <see cref="TransparencyBuilder.DependencyScope" /> slice.
    /// </summary>
    public string Severity { get; set; } = "medium";
    /// <summary>
    ///     <c>dependency</c> when every node of the slice lies in a dependency assembly of the
    ///     scanned application (a package, not one of its projects): the flow is kept, but it is
    ///     the package's own behaviour rather than an application finding. Absent otherwise.
    /// </summary>
    public string? Scope { get; set; }
    /// <summary>
    ///     The pattern packs this slice needs, sorted (issue #106): the packs of the patterns its
    ///     nodes matched, leaving out every node a base pattern also matched. Null when the base
    ///     patterns alone produce it. A walk with a set of packs that contains these finds the
    ///     slice; a node two packs both match lists both, so the test is sufficient, not exact
    ///     (the nodes' <c>MatchedPatterns</c> and <c>Patterns.*[].Pack</c> give the exact answer).
    /// </summary>
    public List<string>? Packs { get; set; }
}

/// <summary>
///     Negative evidence: a flow that would have reached a sink but was suppressed by a sanitizer
///     expression or a validation guard. Answers "why did my flow disappear?" and feeds audit trails.
/// </summary>
public sealed class SanitizedFlow
{
    public required string Id { get; set; }
    /// <summary>Either <c>SanitizerMatch</c> (expression sanitizer) or <c>SanitizerGuard</c> (branch guard).</summary>
    public required string Kind { get; set; }
    public List<string> SourceIds { get; set; } = [];
    public string? SourceCategory { get; set; }
    /// <summary>The sanitized expression text (for guards: the guard condition text).</summary>
    public string? Expression { get; set; }
    public string? SanitizerSymbol { get; set; }
    public string? SanitizerCategory { get; set; }
    public List<string> RemovesTaintKinds { get; set; } = [];
    public string? FileName { get; set; }
    public int LineNumber { get; set; }
    public int ColumnNumber { get; set; }
}

/// <summary>
///     A resolved route → call path → taint slice → sink chain: the concrete graph-derived linkage
///     between an attacker-reachable entry point and a dangerous sink.
/// </summary>
public sealed class ExploitChain
{
    public required string Id { get; set; }
    public required string EntryPointId { get; set; }
    /// <summary>Exposure classification, e.g. anonymous-http, authenticated-http, rpc, cli, queue, mcp.</summary>
    public required string Exposure { get; set; }
    public string? WeaknessId { get; set; }
    public string? SliceId { get; set; }
    public string? SourceNodeId { get; set; }
    public string? SinkNodeId { get; set; }
    /// <summary>Method ids along the call path from the entry point to the taint source's method (bounded, ≤8 hops).</summary>
    public List<string> CallPath { get; set; } = [];
    public int HopCount { get; set; }
    public string Confidence { get; set; } = "Medium";
    public string? Summary { get; set; }
}

public sealed class DataFlowStatistics
{
    public int SourceCount { get; set; }
    public int SinkCount { get; set; }
    public int SliceCount { get; set; }
    /// <summary>Slices whose <see cref="DataFlowSlice.Scope" /> is <c>dependency</c>, included in <see cref="SliceCount" />.</summary>
    public int DependencySliceCount { get; set; }
    public int NodeCount { get; set; }
    public int EdgeCount { get; set; }
    public int FilesAnalyzed { get; set; }
}

public sealed class DataFlowResult
{
    public AnalysisMetadata Metadata { get; set; } = new();
    public List<EntryPoint> EntryPoints { get; set; } = [];
    public List<DataFlowNode> Nodes { get; set; } = [];
    public List<DataFlowEdge> Edges { get; set; } = [];
    public List<DataFlowSlice> Slices { get; set; } = [];
    public List<SanitizedFlow> SanitizedFlows { get; set; } = [];
    public List<ExploitChain> ExploitChains { get; set; } = [];
    /// <summary>Entry points grouped by exposure with the chains/weaknesses that reach them; built after suppressions.</summary>
    public List<AttackSurfaceGroup> AttackSurface { get; set; } = [];
    public List<PackageReachability> PackageReachability { get; set; } = [];
    public List<DangerousApiReachability> DangerousApiReachability { get; set; } = [];
    public List<WeaknessCandidate> WeaknessCandidates { get; set; } = [];
    public DataFlowPatternSet Patterns { get; set; } = new();
    public List<DataFlowMethodSummary> MethodSummaries { get; set; } = [];
    public DataFlowStatistics Statistics { get; set; } = new();
    public List<string> Diagnostics { get; set; } = [];

    /// <summary>
    ///     Cross-pass slice fingerprints (issue #131): on a built tree both passes find the same
    ///     flow, and the source pass fills first, so the IL pass drops its duplicates and each
    ///     flow is reported once. Keyed on slice content (files, sink name, category, argument
    ///     index), never node ids; since issue #162 the key holds no lines, because the passes
    ///     anchor a node differently, and each key holds the claimed sinks' statement spans the
    ///     duplicate decision reads. Not serialized.
    /// </summary>
    internal Dictionary<string, List<DataFlowAnalyzer.SinkStatementSpan>>? SliceFingerprints { get; set; }

    /// <summary>The same claims keyed by file name, for assembly flows whose document did not resolve into the tree.</summary>
    internal Dictionary<string, List<DataFlowAnalyzer.SinkStatementSpan>>? SliceNameFingerprints { get; set; }

    /// <summary>
    ///     The source claims (fingerprint plus claim index) the assembly pass has already
    ///     consumed by dropping a duplicate against each: one claim covers one flow of every
    ///     assembly, because each build of a project (Debug and Release, or one per target
    ///     framework) holds the same flow. Not serialized.
    /// </summary>
    internal HashSet<(string AssemblyPath, string Fingerprint, int Claim)> ConsumedSinkClaims { get; } = [];

    /// <summary>What the source pass saw the program call, filled for <c>--dependency-flows reachable</c> alone. Not serialized.</summary>
    internal SourceReachSeeds? ReachSeeds { get; set; }
}

public static partial class DataFlowAnalyzer
{
    /// <summary>Longest operation text rendered whole for code-sink matching; a longer node is matched on a window of this many characters.</summary>
    private const int MaxInvalidSinkTextLength = 1024;

    /// <summary>The options the dataflows report is written with; the schema generator uses the same ones.</summary>
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string GetDataFlows(string path, string? patternsPath = null, string? patternPacks = null)
        => JsonSerializer.Serialize(Analyze(path, patternsPath, patternPacks), JsonOptions);

    /// <summary>
    /// Analyze <paramref name="path"/> and stream the result as JSON directly to <paramref name="outputFile"/>,
    /// returning the result so callers can reuse it (for graph export or printing) instead of round-tripping
    /// through the serialized string. Streaming keeps the JSON out of a single contiguous string, which bounds
    /// peak memory and avoids overflowing the string allocator on large trees.
    /// </summary>
    public static DataFlowResult WriteDataFlows(string path, string outputFile, string? patternsPath = null, string? patternPacks = null, string? suppressionsPath = null, BuildPreparationMode buildPreparation = BuildPreparationMode.None)
    {
        var result = Analyze(path, patternsPath, patternPacks, suppressionsPath, buildPreparation);
        using var serializationPhase = DebugLog.Phase("dataflows.serialization");
        using var stream = new FileStream(outputFile, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536);
        ParallelJsonWriter.Serialize(stream, result, JsonOptions);
        if (DebugLog.Enabled)
        {
            DebugLog.Log($"dataflows output: wrote {DebugLog.FormatBytes(stream.Length)} to '{outputFile}'");
        }
        return result;
    }

    /// <summary>
    ///     Analyze <paramref name="path" /> and return the data-flow result. Runs on a dedicated
    ///     thread with <see cref="DedicatedStack.AnalysisStackSize" /> of stack: the operation
    ///     walker asks Roslyn for <c>IOperation</c> trees per statement, and the operation factory
    ///     recurses roughly one frame set per call in a chain, so a long fluent chain overflows the
    ///     default main-thread stack and terminates the process - an uncatchable failure that
    ///     writes no output (owasp-dep-scan/dosai#60).
    /// </summary>
    public static DataFlowResult Analyze(string path, string? patternsPath = null, string? patternPacks = null, string? suppressionsPath = null, BuildPreparationMode buildPreparation = BuildPreparationMode.None)
        => DedicatedStack.Run("Dosai data-flow analysis", () => AnalyzeCore(path, patternsPath, patternPacks, suppressionsPath, buildPreparation));

    private static DataFlowResult AnalyzeCore(string path, string? patternsPath, string? patternPacks, string? suppressionsPath, BuildPreparationMode buildPreparation)
    {
        // A tree must never supply the dotnet that the runtime probe or a restore runs: the
        // root is excluded from executable resolution for this analysis and everything it
        // starts (the probe is memoized once per process, so the first analysis decides).
        using var readFailures = SafeFileRead.BeginReadFailureScope();
        using var inventoryScope = SafeFileRead.BeginInventoryScope();
        using var executableRoots = SafeProcess.ExcludeFromExecutableResolution(path);
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            throw new FileNotFoundException($"Path does not exist: {path}", path);
        }

        DebugLog.Measure("dataflows.build-preparation", () => BuildPreparation.Prepare(path, buildPreparation));
        DataFlowPatternSet patterns;
        using (DebugLog.Phase("dataflows.pattern-loading"))
        {
            patterns = LoadPatterns(patternsPath, patternPacks);
        }
        DebugLog.Count("data-flow source patterns", patterns.Sources.Count);
        DebugLog.Count("data-flow sink patterns", patterns.Sinks.Count);
        DebugLog.Count("data-flow passthrough patterns", patterns.Passthroughs.Count);
        DebugLog.Count("data-flow sanitizer patterns", patterns.Sanitizers.Count);
        var result = new DataFlowResult { Patterns = patterns, Metadata = TransparencyBuilder.CreateMetadata(path) };
        var purlResolver = DebugLog.Measure("dataflows.package-url-resolver", () => PackageUrlResolver.Create(path));
        // Purl-resolution evidence (which lock/config file produced each purl, version
        // conflicts across sources) rides along with the analysis diagnostics.
        foreach (var diagnostic in purlResolver.Diagnostics.Where(diagnostic => !result.Diagnostics.Contains(diagnostic, StringComparer.Ordinal)))
        {
            result.Diagnostics.Add(diagnostic);
        }
        var sourcesToInspect = GetSourceFiles(path);
        result.Statistics.FilesAnalyzed = sourcesToInspect.Count;
        DebugLog.Count("source files discovered", sourcesToInspect.Count);

        // The per-family partition (issue #146): a mixed tree compiles one compilation per
        // reference-pack family, so each family's files bind their own base. A single-family
        // tree builds the one compilation it always did.
        var familyPartition = SourceFamilies.PartitionSources(path, sourcesToInspect
            .Where(source =>
            {
                var extension = Path.GetExtension(source);
                return extension.Equals(Constants.CSharpSourceExtension, StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase);
            })
            .ToArray());
        foreach (var familyDiagnostic in familyPartition.Diagnostics.Where(familyDiagnostic => !result.Diagnostics.Contains(familyDiagnostic, StringComparer.Ordinal)))
        {
            result.Diagnostics.Add(familyDiagnostic);
        }

        var familyReferences = GetFamilyMetadataReferences(path, result.Diagnostics, purlResolver, familyPartition, out var aliasReferences);
        DebugLog.Count("roslyn metadata references", familyReferences.Sum(family => family.References.Count));
        List<CSharpSyntaxTree> csharpTrees;
        List<VisualBasicSyntaxTree> vbTrees;
        CSharpSyntaxTree? implicitUsingsTree;
        using (DebugLog.Phase("dataflows.parse"))
        {
            csharpTrees = sourcesToInspect
                .Where(source => Path.GetExtension(source).Equals(Constants.CSharpSourceExtension, StringComparison.OrdinalIgnoreCase))
                .Select(source => SafeFileRead.TryReadAllText(source, out var content)
                    ? CSharpSourceParser.Parse(content, source, path, familyPartition.ParseVersion(source))
                    : null)
                .OfType<CSharpSyntaxTree>()
                .ToList();
            // Same rule as the methods pipeline: API-surface stubs beside their implementation
            // stay out of the compilation (issue #69).
            var partition = ReferenceSources.Partition(csharpTrees);
            csharpTrees = partition.Kept;
            result.Diagnostics.AddRange(ReferenceSources.Diagnostics(partition, TargetFrameworkDetection.ProjectContextRoot(Path.GetFullPath(path))));
            var globalUsings = GlobalUsings.Resolve(path);
            foreach (var usingsDiagnostic in globalUsings.Diagnostics.Where(usingsDiagnostic => !result.Diagnostics.Contains(usingsDiagnostic, StringComparer.Ordinal)))
            {
                result.Diagnostics.Add(usingsDiagnostic);
            }

            implicitUsingsTree = globalUsings.Tree;
            vbTrees = sourcesToInspect
                .Where(source => Path.GetExtension(source).Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase))
                .Select(source => SafeFileRead.TryReadAllText(source, out var content)
                    ? (VisualBasicSyntaxTree)VisualBasicSyntaxTree.ParseText(content, path: source)
                    : null)
                .OfType<VisualBasicSyntaxTree>()
                .ToList();
        }
        DebugLog.Count("csharp syntax trees", csharpTrees.Count);
        DebugLog.Count("visualbasic syntax trees", vbTrees.Count);

        List<CSharpCompilation> csharpCompilations;
        Dictionary<string, CSharpCompilation> csharpHomeByPath;
        if (familyPartition.IsSingleFamily)
        {
            if (implicitUsingsTree is not null)
            {
                csharpTrees.Insert(0, familyPartition.SingleVersion is { } singleVersion ? CSharpSourceParser.AtLanguageVersion(implicitUsingsTree, singleVersion.Version) : implicitUsingsTree);
            }

            var csharpCompilation = CSharpCompilation.Create(
                "Dosai.DataFlow.CSharp",
                syntaxTrees: csharpTrees,
                references: familyReferences[0].References,
                options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            csharpCompilations = [csharpCompilation];
            csharpHomeByPath = new Dictionary<string, CSharpCompilation>(StringComparer.Ordinal);
            foreach (var tree in csharpTrees)
            {
                csharpHomeByPath.TryAdd(tree.FilePath, csharpCompilation);
            }
        }
        else
        {
            var keptByPath = new Dictionary<string, CSharpSyntaxTree>(StringComparer.Ordinal);
            foreach (var tree in csharpTrees)
            {
                keptByPath.TryAdd(tree.FilePath, tree);
            }

            csharpCompilations = [];
            csharpHomeByPath = new Dictionary<string, CSharpCompilation>(StringComparer.Ordinal);
            var compilationTrees = new SourceFamilies.CompilationTrees(keptByPath, implicitUsingsTree);
            foreach (var (plan, references) in familyReferences)
            {
                var trees = compilationTrees.For(plan);
                if (trees.Count == 0)
                {
                    continue;
                }

                var compilation = CSharpCompilation.Create(
                    "Dosai.DataFlow.CSharp",
                    syntaxTrees: trees,
                    references: references,
                    options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
                csharpCompilations.Add(compilation);
                foreach (var file in plan.CSharpFiles)
                {
                    if (keptByPath.ContainsKey(file))
                    {
                        csharpHomeByPath[file] = compilation;
                    }
                }
            }
        }

        // The projects whose references carry an extern alias (issue #157), each on its own.
        AliasCompilations.Add(familyPartition, path, csharpCompilations, csharpHomeByPath, implicitUsingsTree?.FilePath, aliasReferences, diagnostic =>
        {
            if (!result.Diagnostics.Contains(diagnostic, StringComparer.Ordinal))
            {
                result.Diagnostics.Add(diagnostic);
            }
        });
        if (ExternAliases.UnappliedDiagnostic(path, csharpTrees.Where(tree => csharpHomeByPath.ContainsKey(tree.FilePath)).Select(tree => ((SyntaxTree)tree, (Compilation)csharpHomeByPath[tree.FilePath]))) is { } unappliedAliases)
        {
            result.Diagnostics.Add(unappliedAliases);
        }

        List<VisualBasicCompilation> vbCompilations;
        Dictionary<string, VisualBasicCompilation> vbHomeByPath;
        if (familyPartition.IsSingleFamily)
        {
            var vbCompilation = VisualBasicCompilation.Create(
                "Dosai.DataFlow.VisualBasic",
                syntaxTrees: vbTrees,
                references: familyReferences[0].References,
                options: new VisualBasicCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
            vbCompilations = [vbCompilation];
            vbHomeByPath = new Dictionary<string, VisualBasicCompilation>(StringComparer.Ordinal);
            foreach (var tree in vbTrees)
            {
                vbHomeByPath.TryAdd(tree.FilePath, vbCompilation);
            }
        }
        else
        {
            var vbByPath = new Dictionary<string, VisualBasicSyntaxTree>(StringComparer.Ordinal);
            foreach (var tree in vbTrees)
            {
                vbByPath.TryAdd(tree.FilePath, tree);
            }

            vbCompilations = [];
            vbHomeByPath = new Dictionary<string, VisualBasicCompilation>(StringComparer.Ordinal);
            foreach (var (plan, references) in familyReferences)
            {
                var trees = new List<VisualBasicSyntaxTree>();
                foreach (var file in plan.VbFiles.Concat(plan.BridgeVbFiles))
                {
                    if (vbByPath.TryGetValue(file, out var tree))
                    {
                        trees.Add(tree);
                    }
                }

                if (trees.Count == 0)
                {
                    continue;
                }

                var compilation = VisualBasicCompilation.Create(
                    "Dosai.DataFlow.VisualBasic",
                    syntaxTrees: trees,
                    references: references,
                    options: new VisualBasicCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
                vbCompilations.Add(compilation);
                foreach (var file in plan.VbFiles)
                {
                    if (vbByPath.ContainsKey(file))
                    {
                        vbHomeByPath[file] = compilation;
                    }
                }
            }
        }

        var sourceCompilations = new Frameworks.SourceCompilations
        {
            CSharp = csharpCompilations.FirstOrDefault(),
            CSharpAll = csharpCompilations,
            VisualBasic = vbCompilations.FirstOrDefault(),
            VisualBasicAll = vbCompilations,
            CSharpHomeByPath = familyPartition.IsSingleFamily && familyPartition.AliasPlans.Count == 0 ? null : csharpHomeByPath
        };

        // Framework providers reuse these compilations; building them again would double the parse cost.
        Frameworks.FrameworkAnalysisResult frameworkResult;
        using (DebugLog.Phase("dataflows.framework-analysis"))
        {
            var frameworkContext = Frameworks.FrameworkContext.FromCompilations(path, sourceCompilations, purlResolver);
            frameworkResult = Frameworks.FrameworkRegistry.Analyze(frameworkContext);
        }
        DebugLog.Count("framework api endpoints", frameworkResult.ApiEndpoints.Count);
        DebugLog.Count("framework services", frameworkResult.Services.Count);
        DebugLog.Count("framework ai components", frameworkResult.AiComponents.Count);

        var summaries = new Dictionary<string, DataFlowMethodSummary>(StringComparer.Ordinal);
        var memberFacts = new DataFlowMemberFacts();
        var summaryCallerIndex = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var summaryMethodRoots = new Dictionary<string, (IOperation Root, SemanticModel Model)>(StringComparer.Ordinal);
        var memberInitializerRoots = new List<(Microsoft.CodeAnalysis.CSharp.Syntax.EqualsValueClauseSyntax Root, SemanticModel Model)>();

        // Iterate summary collection to a fixpoint. The first walk covers every method and records
        // the caller index (callee summary key to enclosing methods) and each method's root
        // operation; SettleSourceSummaries then walks only the methods whose callees or members
        // changed, without fetching a semantic model again.
        using (DebugLog.Phase("dataflows.summary-fixpoint"))
        {
            foreach (var tree in csharpTrees)
            {
                if (!csharpHomeByPath.TryGetValue(tree.FilePath, out var home))
                {
                    continue;
                }

                var model = home.GetSemanticModel(tree);
                var root = tree.GetCompilationUnitRoot();
                CollectCompilationUnitSummaries(model, path, root, summaries, patterns, summaryCallerIndex, summaryMethodRoots, memberFacts, memberInitializerRoots);
            }

            foreach (var tree in vbTrees)
            {
                if (!vbHomeByPath.TryGetValue(tree.FilePath, out var home))
                {
                    continue;
                }

                var model = home.GetSemanticModel(tree);
                var root = tree.GetCompilationUnitRoot();
                CollectCompilationUnitSummaries(model, path, root, summaries, patterns, summaryCallerIndex, summaryMethodRoots, memberFacts);
            }

            var unsettled = SettleSourceSummaries(new SourceSummaryTables(path, patterns, summaries,
                summaryCallerIndex, summaryMethodRoots, memberInitializerRoots, memberFacts));
            if (unsettled is not null) result.Diagnostics.Add(unsettled);
        }
        DebugLog.Count("method summaries", summaries.Count);

        // Created before the graph-walk phase so the source pass claims its flows first and
        // the assembly pass drops the duplicates (issue #131).
        result.SliceFingerprints = new Dictionary<string, List<SinkStatementSpan>>(StringComparer.Ordinal);
        result.SliceNameFingerprints = new Dictionary<string, List<SinkStatementSpan>>(StringComparer.Ordinal);
        if (DependencyFlowScope.For(assemblyOnlyInput: sourcesToInspect.Count == 0) == DependencyFlowMode.Reachable)
        {
            result.ReachSeeds = new SourceReachSeeds();
            foreach (var compilation in csharpCompilations.Concat<Compilation>(vbCompilations))
            {
                result.ReachSeeds.AddBaseConstructors(compilation);
            }
        }

        var graph = new DataFlowGraphBuilder(result, purlResolver, path);

        var frameworkSeeds = new FrameworkTaintSeedIndex(frameworkResult.TaintSeeds);
        using (DebugLog.Phase("dataflows.graph-walk"))
        {
            foreach (var tree in csharpTrees)
            {
                if (!csharpHomeByPath.TryGetValue(tree.FilePath, out var home))
                {
                    continue;
                }

                var model = home.GetSemanticModel(tree);
                var root = tree.GetCompilationUnitRoot();
                AnalyzeCompilationUnit(model, root, graph, patterns, summaries, path, tree.FilePath, frameworkSeeds, memberFacts);
                if (OperationDepthGuard.Describe(tree) is { } depthDiagnostic) graph.RecordDiagnostic(depthDiagnostic);
            }

            foreach (var tree in vbTrees)
            {
                if (!vbHomeByPath.TryGetValue(tree.FilePath, out var home))
                {
                    continue;
                }

                var model = home.GetSemanticModel(tree);
                var root = tree.GetCompilationUnitRoot();
                AnalyzeCompilationUnit(model, root, graph, patterns, summaries, path, tree.FilePath, frameworkSeeds, memberFacts);
                if (OperationDepthGuard.Describe(tree) is { } depthDiagnostic) graph.RecordDiagnostic(depthDiagnostic);
            }

            AnalyzeLanguageFrontendDataFlows(path, sourcesToInspect, patterns, result);
            result.Statistics.FilesAnalyzed += AnalyzeAssemblyDataFlows(path, patterns, result, includeBuildArtifacts: sourcesToInspect.Count == 0, purlResolver);
        }

        result.Nodes = result.Nodes.OrderBy(n => n.FileName, StringComparer.Ordinal).ThenBy(n => n.LineNumber).ThenBy(n => n.ColumnNumber).ThenBy(n => n.Id, StringComparer.Ordinal).ToList();
        result.Edges = result.Edges.OrderBy(e => e.FileName, StringComparer.Ordinal).ThenBy(e => e.LineNumber).ThenBy(e => e.ColumnNumber).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
        result.Slices = result.Slices.OrderBy(s => s.Id, StringComparer.Ordinal).ToList();
        TagSlicePacks(result, patterns);
        result.MethodSummaries = summaries.Values
            .Concat(result.MethodSummaries)
            .GroupBy(summary => $"{summary.Method}\u001f{summary.SummaryKind}\u001f{summary.EvidenceKind}", StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(summary => summary.Method, StringComparer.Ordinal)
            .ToList();
        result.Statistics.NodeCount = result.Nodes.Count;
        result.Statistics.EdgeCount = result.Edges.Count;
        result.Statistics.SourceCount = result.Nodes.Count(n => n.IsSource);
        result.Statistics.SinkCount = result.Nodes.Count(n => n.IsSink);
        result.Statistics.SliceCount = result.Slices.Count;
        result.Statistics.DependencySliceCount = result.Slices.Count(TransparencyBuilder.IsDependencySlice);
        // Framework entry points carry stable ids (ep:op:...); analyzer/Cli entry points get
        // sequential ids appended after them. The analyzer path covers what no provider owns
        // (providers own every C# endpoint and, since #170, the Visual Basic MVC controllers)
        // and merges through the same dedup as methods mode; rebuilding entry points from
        // provider endpoints produced a second, MethodId-less copy of each.
        var legacyEntryPoints = DebugLog.Measure("dataflows.legacy-entry-points", () => TransparencyBuilder.BuildEntryPoints(ApiEndpointAnalyzer.WithoutFrameworkCoverage(ApiEndpointAnalyzer.GetApiEndpoints(path), frameworkResult.ApiEndpoints)));
        // Endpoints of assembly-only inputs (controller attributes and Map* registrations in IL).
        var ilEndpoints = DebugLog.Measure("dataflows.assembly-endpoints", () => AssemblyEndpointAnalyzer.Analyze(path, null, result.Diagnostics));
        var frameworkEntryPoints = Depscan.Dosai.MergeEntryPoints(legacyEntryPoints, [.. frameworkResult.EntryPoints, .. ilEndpoints.EntryPoints]);
        AddDataFlowEntryPoints(result);
        var next = frameworkEntryPoints.Count;
        foreach (var entryPoint in result.EntryPoints)
        {
            entryPoint.Id = $"ep{++next}";
        }

        result.EntryPoints.InsertRange(0, frameworkEntryPoints);
        result.PackageReachability = TransparencyBuilder.BuildPackageReachability(result);
        result.DangerousApiReachability = TransparencyBuilder.BuildDangerousApiReachability(result);
        result.WeaknessCandidates = TransparencyBuilder.BuildWeaknessCandidates(result, result.EntryPoints);
        // Statically-detected catastrophic regex literals join the weakness queue as
        // CWE-1333 candidates so suppressions, diff, and downstream consumers see them.
        foreach (var compilation in csharpCompilations)
        {
            result.WeaknessCandidates.AddRange(ReDoSAnalyzer.Detect(compilation, csharpHomeByPath, result.Diagnostics));
        }
        // Union switches that compile cleanly but throw on an empty union or skip a case.
        result.WeaknessCandidates.AddRange(graph.UnionSwitchWeaknesses());
        TransparencyBuilder.ApplySeverity(result);
        TransparencyBuilder.AttachExploitChains(result, graph.MethodEdges, graph.MethodIdsByFileMethod);
        TransparencyBuilder.ApplySuppressions(result, suppressionsPath);
        // After suppressions so the surface reflects the final, reportable findings.
        result.AttackSurface = TransparencyBuilder.BuildAttackSurface(result);
        if (DebugLog.Enabled)
        {
            DebugLog.Count("data-flow nodes", result.Statistics.NodeCount);
            DebugLog.Count("data-flow edges", result.Statistics.EdgeCount);
            DebugLog.Count("data-flow sources", result.Statistics.SourceCount);
            DebugLog.Count("data-flow sinks", result.Statistics.SinkCount);
            DebugLog.Count("data-flow slices", result.Statistics.SliceCount);
            DebugLog.Count("weakness candidates", result.WeaknessCandidates.Count);
        }
        // A read failure truncates what the report covers; the count says so to a caller
        // reading the exit code and the report.
        var unreadableFiles = readFailures.Count;
        if (unreadableFiles > 0)
        {
            result.Diagnostics.Add(string.Create(CultureInfo.InvariantCulture, $"{unreadableFiles} tree file read(s) failed (open or read); the report covers the readable remainder."));
        }
        UserPatternRegex.AddTimeoutDiagnostics(result.Patterns, result.Diagnostics);
        return result;
    }

    private static void AddDataFlowEntryPoints(DataFlowResult result)
    {
        var next = result.EntryPoints.Count;
        foreach (var source in result.Nodes.Where(node => node is { IsSource: true, Category: "cli" } && TransparencyBuilder.IsCliEntryPointName(node.MethodName)))
        {
            if (result.EntryPoints.Any(entryPoint => entryPoint.Kind == "Cli" && entryPoint.FileName == source.FileName && entryPoint.LineNumber == source.LineNumber))
            {
                continue;
            }

            result.EntryPoints.Add(new EntryPoint
            {
                Id = $"ep{++next}",
                Kind = "Cli",
                // The concrete graph node id lets exploit chains resolve directly instead
                // of falling back to the (file, method-name) index.
                MethodId = source.Properties.TryGetValue("methodId", out var methodId) ? methodId : null,
                MethodName = source.MethodName,
                ClassName = source.ClassName,
                Namespace = source.Namespace,
                FileName = source.FileName,
                Path = source.Path,
                LineNumber = source.LineNumber,
                ColumnNumber = source.ColumnNumber,
                InputNames = [source.Name]
            });
        }
    }

    /// <summary>
    ///     The outermost operation roots of one compilation unit, in document order (issue
    ///     #131): method and accessor declarations - whose own spans shadow the arrow clauses
    ///     and local initializers inside them, so an expression-bodied method is walked exactly
    ///     once - every local function, even inside one of those (it needs a summary of its
    ///     own), plus the roots no declaration encloses: member initializers,
    ///     the `=>` bodies of properties and indexers, and a primary constructor's base
    ///     arguments. A node is kept when it matches and does not sit inside the span of the
    ///     last kept node; document order visits ancestors before descendants, so that one
    ///     comparison is sufficient.
    /// </summary>
    internal static IEnumerable<SyntaxNode> SelectDataFlowRoots(CSharpCompilationUnitSyntax root)
    {
        SyntaxNode? last = null;
        foreach (var node in root.DescendantNodes())
        {
            // A local function is its own root even inside a method: it has a summary of its
            // own that call sites bind to, and the enclosing walk does not give it one.
            if (node is Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax)
            {
                yield return node;
                continue;
            }

            if (!IsDataFlowRoot(node) || (last is not null && node.Span.Start >= last.Span.Start && node.Span.End <= last.Span.End))
            {
                continue;
            }

            last = node;
            yield return node;
        }

        static bool IsDataFlowRoot(SyntaxNode node) => node switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.BaseMethodDeclarationSyntax => true,
            Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax => true,
            Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax => true,
            // Attribute arguments, locals, parameter defaults and enum members are excluded by
            // the parent chain: named attribute arguments are `=` clauses under an attribute
            // argument.
            Microsoft.CodeAnalysis.CSharp.Syntax.EqualsValueClauseSyntax { Parent: Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax { Parent: Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclarationSyntax { Parent: Microsoft.CodeAnalysis.CSharp.Syntax.FieldDeclarationSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.EventFieldDeclarationSyntax } } } => true,
            Microsoft.CodeAnalysis.CSharp.Syntax.EqualsValueClauseSyntax { Parent: Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax } => true,
            Microsoft.CodeAnalysis.CSharp.Syntax.ArrowExpressionClauseSyntax { Parent: Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.IndexerDeclarationSyntax } => true,
            Microsoft.CodeAnalysis.CSharp.Syntax.PrimaryConstructorBaseTypeSyntax => true,
            _ => false
        };
    }

    /// <summary>
    ///     The cross-pass identity of a slice: the same source flowing into the same sink under
    ///     the same categories and argument index, in the same tree-relative files (never the
    ///     bare file name: two files of one name in two directories are two files), with the
    ///     sink's name separating two different calls on one line. Method ids are not
    ///     part of it: the passes render the id of an async or lambda-hosted flow differently
    ///     (the source method against its state machine's <c>MoveNext</c>). Lines and columns
    ///     are deliberately absent: the two passes anchor a node differently (the source pass
    ///     at Roslyn syntax, the assembly pass at the statement's sequence point, so a wrapped
    ///     statement, a <c>#line</c> directive or a parameter's opening brace put the passes'
    ///     nodes lines apart), and a key that held them left every flow reported once per pass
    ///     on a built tree (issue #162). What a key claims instead is resolved through the
    ///     claimed sinks' statement spans (<see cref="SinkStatementSpan" />): the assembly sink
    ///     of a claimed flow sits inside a claimed sink's statement, because both passes anchor
    ///     a statement alike. Only the source pass adds to the dictionary and the assembly pass
    ///     only reads it, so distinct assembly flows (two copies of one build, a package with
    ///     no source) never merge into each other (issue #131). An assembly flow whose document
    ///     did not resolve into the tree (a relocated or container build) is compared by file
    ///     name instead.
    /// </summary>
    internal static string SliceFingerprint(DataFlowNode source, DataFlowNode sink, string? category, int argumentIndex, bool byFileName = false) =>
        $"{(byFileName ? source.FileName : source.Path)}\u001f{(byFileName ? sink.FileName : sink.Path)}\u001f{sink.Name}\u001f{source.Category}\u001f{category}\u001f{argumentIndex.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    ///     The source lines of one claimed sink's statement: the span both passes anchor the
    ///     call inside (the assembly pass at the statement's sequence point), and whether the
    ///     file's line directives map the PDB's lines away from these physical ones, which
    ///     makes the two passes' lines incomparable and the key alone decisive.
    /// </summary>
    internal readonly record struct SinkStatementSpan(int Start, int End, bool Mapped, (int StartLine, int StartColumn, int EndLine, int EndColumn)[]? Exclusions = null)
    {
        /// <summary>
        ///     Whether (<paramref name="line" />, <paramref name="column" />) sits in the
        ///     claimed lines and outside every excluded part (a lambda body the claimed
        ///     statement merely holds). Column-aware, so a one-line lambda beside the
        ///     claiming call (`Use(Start(x), () => Start(x))`) excludes only the body's own
        ///     calls, not the statement's first call on the same line.
        /// </summary>
        internal bool Contains(int line, int column) =>
            line >= Start && line <= End &&
            (Exclusions is null || !Exclusions.Any(exclusion =>
                (line, column).CompareTo((exclusion.StartLine, exclusion.StartColumn)) >= 0 &&
                (line, column).CompareTo((exclusion.EndLine, exclusion.EndColumn)) <= 0));
    }

    /// <summary>Records one claim with its sink's statement span, keyed by the flow's fingerprint.</summary>
    private static void Claim(Dictionary<string, List<SinkStatementSpan>>? claims, string fingerprint, SinkStatementSpan span)
    {
        if (claims is null)
        {
            return;
        }

        if (!claims.TryGetValue(fingerprint, out var spans))
        {
            spans = [];
            claims[fingerprint] = spans;
        }

        spans.Add(span);
    }

    /// <summary>
    ///     Whether a call's target binds nothing: Roslyn's target is a member of the error type
    ///     it invents for a reference the tree could not resolve (a missing package). No
    ///     declaring type exists then, so the bare name and the call text are all a pattern can
    ///     judge, and only the fallbacks kept for that case (<see cref="DataFlowPattern.UnboundOnly" />)
    ///     may take them (issue #163). One decision for the summary collector's matcher and the
    ///     graph walk's.
    /// </summary>
    private static bool BindsNothing(ISymbol? symbol) => symbol is IMethodSymbol { ContainingType: IErrorTypeSymbol };

    /// <summary>
    ///     Whether the operation's call binds nothing: an invalid operation, or a call whose
    ///     target is a member of the error type Roslyn invents for a reference the tree could
    ///     not resolve (a missing package). Only there may the unbound-only code fallbacks
    ///     judge the call text, where the declaring type they would resolve on does not exist.
    ///     Beside <see cref="BindsNothing(ISymbol)" /> because the summary collector's matcher
    ///     and the graph walk's decide it alike.
    /// </summary>
    private static bool BindsNothing(IOperation? operation) => operation switch
    {
        null => true,
        IInvalidOperation => true,
        IInvocationOperation invocation => BindsNothing(invocation.TargetMethod),
        IObjectCreationOperation creation => creation.Constructor is { } constructor && BindsNothing(constructor),
        _ => false
    };

    /// <summary>
    ///     Whether the receiver of a member read is a field or resolves to nothing: the reads
    ///     a receiver-name source may judge (issue #165). A WebForms page without its
    ///     references leaves its designer field's type unresolved, and the read itself binds
    ///     as an invalid operation, exactly what <see cref="BindsNothing(IOperation)" />
    ///     admits; a field keeps its conventional name whatever the tree binds, except when
    ///     the field's bound type is a framework type the bound control patterns did not
    ///     match: a <c>Lazy&lt;string&gt;</c> or <c>KeyValuePair</c> field named like a control
    ///     (<c>inputPath.Value</c>) is a container read, not user input, and the binding
    ///     already proved it. A source-declared or package control type keeps the name
    ///     fallback, because no bound pattern names it. A Visual Basic <c>WithEvents</c>
    ///     member arrives as a property, not a field (the compiler replaces the field), and
    ///     counts as the designer field it is. A local or a parameter has a declaring type
    ///     its name says nothing about, so a Dictionary loop variable named <c>input</c> is
    ///     not a control. One decision for the summary collector's matcher and the graph
    ///     walk's, so a summary carries across a method boundary the same source a direct
    ///     read would.
    /// </summary>
    private static bool ReceiverIsFieldOrUnbound(IOperation operation) =>
        BindsNothing(operation) ||
        (operation is IMemberReferenceOperation { Instance: not null } memberReference &&
         IsNameFallbackReceiver(memberReference.Instance));

    private static bool IsNameFallbackReceiver(IOperation instance) => instance switch
    {
        IFieldReferenceOperation field => !IsFrameworkType(field.Type),
        IPropertyReferenceOperation { Property.IsWithEvents: true } property => !IsFrameworkType(property.Type),
        _ => instance.Type is IErrorTypeSymbol,
    };

    /// <summary>Whether <paramref name="type" /> comes from a framework assembly (<c>System.*</c>, <c>mscorlib</c>, <c>netstandard</c>, WPF's <c>PresentationFramework</c>), whose bound control patterns are exhaustive for the controls it ships.</summary>
    private static bool IsFrameworkType(ITypeSymbol? type) =>
        type is INamedTypeSymbol named && named.ContainingAssembly is { } assembly &&
        (assembly.Identity.Name.StartsWith("System.", StringComparison.Ordinal) ||
         assembly.Identity.Name is "mscorlib" or "netstandard" or "PresentationFramework");

    /// <summary>
    ///     Whether <paramref name="read" /> takes its member from a control that
    ///     <paramref name="pattern" /> leaves out (<see cref="DataFlowPattern.ExcludedReceiverTypes" />).
    ///     One decision for the summary collector's matcher and the graph walk's, as
    ///     <see cref="ReceiverIsFieldOrUnbound" />.
    /// </summary>
    private static bool ExcludesReceiver(DataFlowPattern pattern, IOperation read)
    {
        if (pattern.ExcludedReceiverTypes.Count == 0)
        {
            return false;
        }

        for (var type = (read as IMemberReferenceOperation)?.Instance?.Type; type is not null; type = type.BaseType)
        {
            if (pattern.ExcludedReceiverTypes.Contains(Normalize(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)), StringComparer.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void CollectCompilationUnitSummaries(SemanticModel model, string basePath, CSharpCompilationUnitSyntax root, Dictionary<string, DataFlowMethodSummary> summaries, DataFlowPatternSet patterns, Dictionary<string, HashSet<string>>? callerIndex = null, Dictionary<string, (IOperation Root, SemanticModel Model)>? methodRoots = null, DataFlowMemberFacts? memberFacts = null, List<(Microsoft.CodeAnalysis.CSharp.Syntax.EqualsValueClauseSyntax Root, SemanticModel Model)>? memberInitializerRoots = null)
    {
        var collector = new DataFlowSummaryCollector(model, basePath, summaries, patterns, callerIndex, methodRoots, memberFacts);
        foreach (var node in SelectDataFlowRoots(root))
        {
            switch (node)
            {
                case Microsoft.CodeAnalysis.CSharp.Syntax.EqualsValueClauseSyntax initializer:
                    collector.VisitMemberInitializer(initializer);
                    if (memberInitializerRoots is not null)
                    {
                        memberInitializerRoots.Add((initializer, model));
                    }

                    break;
                case Microsoft.CodeAnalysis.CSharp.Syntax.ArrowExpressionClauseSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.PrimaryConstructorBaseTypeSyntax:
                    collector.VisitPinnedRoot(node);
                    break;
                default:
                    if (OperationDepthGuard.GetOperation(model, node) is not { } declaration)
                    {
                        continue;
                    }

                    collector.VisitRoot(declaration);
                    break;
            }
        }

        // Top-level statements are summarized under the synthesized `<Main>$` like any method body.
        collector.VisitGlobalStatements(root.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.GlobalStatementSyntax>().Select(statement => statement.Statement));
    }

    private static void CollectCompilationUnitSummaries(SemanticModel model, string basePath, VisualBasicCompilationUnitSyntax root, Dictionary<string, DataFlowMethodSummary> summaries, DataFlowPatternSet patterns, Dictionary<string, HashSet<string>>? callerIndex = null, Dictionary<string, (IOperation Root, SemanticModel Model)>? methodRoots = null, DataFlowMemberFacts? memberFacts = null)
    {
        // Every body the language has: methods, constructors, operators and accessors.
        foreach (var node in root.DescendantNodes().OfType<Microsoft.CodeAnalysis.VisualBasic.Syntax.MethodBlockBaseSyntax>())
        {
            var operation = OperationDepthGuard.GetOperation(model, node);
            if (operation is not null)
            {
                new DataFlowSummaryCollector(model, basePath, summaries, patterns, callerIndex, methodRoots, memberFacts).Visit(operation);
            }
        }
    }

    private static void AnalyzeCompilationUnit(SemanticModel model, CSharpCompilationUnitSyntax root, DataFlowGraphBuilder graph, DataFlowPatternSet patterns, Dictionary<string, DataFlowMethodSummary> summaries, string basePath, string sourceFilePath, FrameworkTaintSeedIndex? frameworkSeeds = null, DataFlowMemberFacts? memberFacts = null)
    {
        foreach (var node in SelectDataFlowRoots(root))
        {
            var walker = new DataFlowOperationWalker(model, graph, patterns, summaries, basePath, sourceFilePath, frameworkSeeds, memberFacts);
            switch (node)
            {
                case Microsoft.CodeAnalysis.CSharp.Syntax.EqualsValueClauseSyntax initializer:
                    walker.VisitMemberInitializer(initializer);
                    break;
                case Microsoft.CodeAnalysis.CSharp.Syntax.ArrowExpressionClauseSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.PrimaryConstructorBaseTypeSyntax:
                    walker.VisitPinnedRoot(node);
                    break;
                default:
                    if (OperationDepthGuard.GetOperation(model, node) is not { } operation)
                    {
                        continue;
                    }

                    walker.VisitRoot(operation);
                    break;
            }
        }

        // Top-level statements (the default console template) never appear inside a method-body
        // operation, so they need an explicit pass, one walker for the whole file so taint carries
        // across statements exactly as it does within a method body.
        new DataFlowOperationWalker(model, graph, patterns, summaries, basePath, sourceFilePath, frameworkSeeds, memberFacts)
            .VisitGlobalStatements(root.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.GlobalStatementSyntax>().Select(statement => statement.Statement));
    }

    private static void AnalyzeCompilationUnit(SemanticModel model, VisualBasicCompilationUnitSyntax root, DataFlowGraphBuilder graph, DataFlowPatternSet patterns, Dictionary<string, DataFlowMethodSummary> summaries, string basePath, string sourceFilePath, FrameworkTaintSeedIndex? frameworkSeeds = null, DataFlowMemberFacts? memberFacts = null)
    {
        // Every body the language has: methods, constructors, operators and accessors.
        foreach (var node in root.DescendantNodes().OfType<Microsoft.CodeAnalysis.VisualBasic.Syntax.MethodBlockBaseSyntax>())
        {
            var operation = OperationDepthGuard.GetOperation(model, node);
            if (operation is not null)
            {
                new DataFlowOperationWalker(model, graph, patterns, summaries, basePath, sourceFilePath, frameworkSeeds, memberFacts).Visit(operation);
            }
        }
    }

    /// <summary>
    ///     The operation's text for code-sink matching, bounded: rendering the whole text of
    ///     every invalid call on a chain spans every call before it, which made a file of
    ///     chained calls quadratic. A longer node is matched on a window of
    ///     <see cref="MaxInvalidSinkTextLength" /> characters around the opening of its
    ///     argument list, where a code pattern such as <c>Html.Raw(</c> sits, so a sink with
    ///     a long argument (a multi-line SQL literal) is still found.
    /// </summary>
    private static string BoundedSinkText(SyntaxNode syntax, Func<SyntaxNode, string> text)
    {
        // FullSpan, not Span: Span trims trivia by walking the first and last token paths,
        // which costs the depth of a chain on every node of it.
        var span = syntax.FullSpan;
        if (span.Length <= MaxInvalidSinkTextLength)
        {
            return text(syntax);
        }
        var pivot = syntax switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax invocation => invocation.ArgumentList.FullSpan.Start,
            Microsoft.CodeAnalysis.CSharp.Syntax.ObjectCreationExpressionSyntax { ArgumentList: { } arguments } => arguments.FullSpan.Start,
            _ => span.Start
        };
        var start = Math.Max(span.Start, pivot - (MaxInvalidSinkTextLength / 2));
        var end = Math.Min(span.End, start + MaxInvalidSinkTextLength);
        return syntax.SyntaxTree.GetText().ToString(Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(start, end));
    }

    /// <summary>
    ///     The method a block belongs to. The block of a Visual Basic body starts at its
    ///     <c>Sub</c> or <c>Function</c> statement, where the enclosing symbol is still the type,
    ///     so the statement's declared symbol answers there.
    /// </summary>
    private static IMethodSymbol? MethodOfBlock(SemanticModel model, IBlockOperation block)
    {
        SyntaxNode? statement = (block.Syntax as Microsoft.CodeAnalysis.VisualBasic.Syntax.MethodBlockBaseSyntax)?.BlockStatement;
        return (statement is null ? model.GetEnclosingSymbol(block.Syntax.SpanStart) : model.GetDeclaredSymbol(statement)) as IMethodSymbol;
    }

    /// <summary>One argument of a call, under the index method summaries name its parameter by.</summary>
    private readonly record struct CallArgument(int Index, IOperation Value, SyntaxNode Syntax, IParameterSymbol? Parameter);

    private static List<CallArgument> BoundArguments(IEnumerable<IArgumentOperation> arguments) =>
        arguments.Select((argument, index) => new CallArgument(argument.Parameter?.Ordinal ?? index, argument.Value, argument.Syntax, argument.Parameter)).ToList();

    /// <summary>
    ///     The arguments an unbound call passes to <paramref name="candidate" />, an extension
    ///     method in its static form: its receiver is the first argument then, as in a call that
    ///     binds. An argument the candidate has no parameter for is left out.
    /// </summary>
    private static List<CallArgument> CandidateArguments(IOperation operation, UnboundCall call, IMethodSymbol candidate)
    {
        var arguments = new List<CallArgument>();
        var offset = 0;
        if (candidate.ReducedFrom is not null || TakesExtensionReceiver(candidate))
        {
            offset = 1;
            if (CandidateReceiver(operation) is { } receiver)
            {
                var first = DeclaredParameters(StaticForm(candidate)).FirstOrDefault();
                arguments.Add(new CallArgument(0, receiver, receiver.Syntax, first));
            }
        }

        var parameters = UnboundCalls.ParametersFor(candidate, call.Arguments);
        for (var index = 0; index < call.Arguments.Count; index++)
        {
            var argument = call.Arguments[index];
            if (parameters[index] is { } parameter && operation.ChildOperations.FirstOrDefault(child => child.Syntax == argument.Expression) is { } value)
            {
                arguments.Add(new CallArgument(parameter.Ordinal + offset, value, argument, parameter));
            }
        }

        return arguments;
    }

    /// <summary>
    ///     The method a call runs with the arguments it takes. Roslyn gives an extension method
    ///     called on its receiver in the reduced form, or as a member of an extension block,
    ///     without the receiver parameter; this gives the method the source declares with the
    ///     receiver as its first argument. A call of the static method that stands for an
    ///     extension block member gives that member, whose body is what the source has.
    /// </summary>
    private static (IMethodSymbol Target, List<CallArgument> Arguments) DeclaredCall(IInvocationOperation call)
    {
        var arguments = BoundArguments(call.Arguments);
        if (ExtensionMemberImplementedBy(call.TargetMethod) is { } member)
        {
            var parameters = DeclaredParameters(member);
            var mapped = arguments.Select(argument =>
                argument with { Parameter = parameters.ElementAtOrDefault(argument.Index) });
            return (member, mapped.ToList());
        }

        var reduced = call.TargetMethod.ReducedFrom is not null || TakesExtensionReceiver(call.TargetMethod);
        if (!reduced || call.Instance is not { } receiver)
        {
            return (call.TargetMethod, arguments);
        }

        var target = StaticForm(call.TargetMethod);
        var declared = DeclaredParameters(target);
        var shifted = arguments.Select(argument => argument with
        {
            Index = argument.Index + 1,
            Parameter = declared.ElementAtOrDefault(argument.Index + 1)
        });
        return (target, [new CallArgument(0, receiver, receiver.Syntax, declared[0]), .. shifted]);
    }

    /// <summary>
    ///     The value a <c>?.</c> reads, where an operation is the placeholder that stands for it
    ///     after the question mark; any other operation is itself.
    /// </summary>
    private static IOperation Accessed(IOperation operation)
    {
        while (operation is IConditionalAccessInstanceOperation)
        {
            var child = operation;
            var parent = child.Parent;
            while (parent is not null &&
                   !(parent is IConditionalAccessOperation access && access.WhenNotNull == child))
            {
                child = parent;
                parent = child.Parent;
            }

            if (parent is not IConditionalAccessOperation found) break;

            operation = found.Operation;
        }

        return operation;
    }

    private static IMethodSymbol StaticForm(IMethodSymbol method) => method.GetConstructedReducedFrom() ?? method;

    /// <summary>Whether a method is an instance member of an extension block, which takes a receiver.</summary>
    private static bool TakesExtensionReceiver(IMethodSymbol method) =>
        !method.IsStatic && method.ContainingType is { TypeKind: TypeKind.Extension, ExtensionParameter: not null };

    /// <summary>
    ///     The parameters a method's summary counts: those it declares, after the receiver for an
    ///     instance member of an extension block, so that they are numbered as in the built method.
    /// </summary>
    private static ImmutableArray<IParameterSymbol> DeclaredParameters(IMethodSymbol method) =>
        TakesExtensionReceiver(method)
            ? method.Parameters.Insert(0, method.ContainingType.ExtensionParameter!)
            : method.Parameters;

    private static int ParameterIndex(IMethodSymbol method, IParameterSymbol parameter) =>
        DeclaredParameters(method).IndexOf(parameter, 0, SymbolEqualityComparer.Default);

    /// <summary>The extension block member that the static method <paramref name="method" /> stands for.</summary>
    private static IMethodSymbol? ExtensionMemberImplementedBy(IMethodSymbol method) =>
        method is { IsStatic: true, ContainingType: { MightContainExtensionMethods: true } container }
            ? container.GetTypeMembers()
                .Where(block => block.TypeKind == TypeKind.Extension)
                .SelectMany(block => block.GetMembers().OfType<IMethodSymbol>())
                .FirstOrDefault(member => SymbolEqualityComparer.Default.Equals(
                    member.AssociatedExtensionImplementation, method.OriginalDefinition))
            : null;

    /// <summary>The expression the call is made on, when it is a member or element access on a receiver.</summary>
    private static SyntaxNode? ReceiverSyntax(SyntaxNode syntax) => syntax switch
    {
        Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax invocation => invocation.Expression switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax memberAccess => memberAccess.Expression,
            Microsoft.CodeAnalysis.CSharp.Syntax.ElementAccessExpressionSyntax elementAccess => elementAccess.Expression,
            _ => null
        },
        _ => null
    };

    /// <summary>The value an unbound call is made on, or null for a call that names none.</summary>
    private static IOperation? CandidateReceiver(IOperation operation) =>
        ReceiverSyntax(operation.Syntax) is { } syntax ? operation.ChildOperations.FirstOrDefault(child => child.Syntax == syntax) : null;

    /// <summary>
    ///     Whether <paramref name="parameter"/> (null: the receiver) is a dangerous argument of
    ///     the matched sinks: any matched pattern without <see cref="DataFlowPattern.SinkParameters"/>
    ///     makes every argument one.
    /// </summary>
    private static bool IsSinkArgument(IReadOnlyList<DataFlowPattern> sinkPatterns, IParameterSymbol? parameter) =>
        sinkPatterns.Count == 0 || sinkPatterns.Any(pattern => pattern.SinkParameters.Count == 0 ||
            pattern.SinkParameters.Contains(parameter?.Name ?? "this", StringComparer.Ordinal));

    /// <summary>
    ///     Drops the copy sinks (<see cref="DataFlowPattern.SkipInMemoryDestination" />) from
    ///     <paramref name="matched" /> when the call's destination argument is statically a
    ///     <c>MemoryStream</c>: the copy lands in memory and writes no file. The static type
    ///     decides, as the patterns' <c>destination</c>/<c>target</c> names do; a
    ///     <c>Stream</c>-typed variable holding a <c>MemoryStream</c> still judges as a copy.
    /// </summary>
    private static List<DataFlowPattern> ExcludeInMemoryCopySinks(List<DataFlowPattern> matched, ITypeSymbol? destinationType) =>
        IsMemoryStream(destinationType)
            ? matched.Where(pattern => !pattern.SkipInMemoryDestination).ToList()
            : matched;

    private static bool IsMemoryStream(ITypeSymbol? type) =>
        type is not null &&
        string.Equals(Normalize(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)), "System.IO.MemoryStream", StringComparison.Ordinal);

    /// <summary>Whether a copy sink's parameter names the stream it writes to: <c>Stream.CopyTo</c>'s, <c>IFormFile.CopyTo</c>'s and <c>MemoryStream.WriteTo</c>'s.</summary>
    private static bool IsCopyDestination(string? parameterName) => parameterName is "destination" or "target" or "stream";

    /// <summary>
    ///     An argument's static type as written, unwrapped from the conversion to the
    ///     parameter's type that the operation carries around it. Only implicit conversions
    ///     unwrap: an explicit <c>(Stream)ms</c> cast names Stream as the destination's static
    ///     type on purpose, and judges as a copy like any Stream-typed destination.
    /// </summary>
    private static ITypeSymbol? UnwrappedArgumentType(IOperation? value)
    {
        while (value is IConversionOperation { IsImplicit: true } conversion)
        {
            value = conversion.Operand;
        }

        return value?.Type;
    }

    /// <summary>
    ///     An operation the compiler evaluates: <c>nameof</c>, <c>typeof</c> and <c>sizeof</c>
    ///     read none of their operand, so they are no source and carry no taint.
    /// </summary>
    private static bool IsCompileTimeOnly(IOperation operation) => operation is INameOfOperation or ITypeOfOperation or ISizeOfOperation;

    /// <summary>
    ///     The text a source <c>Code</c> pattern judges: the names inside <c>nameof</c> are not
    ///     read, so <c>$"{nameof(Request.QueryString)}"</c> matches no read of the query string.
    /// </summary>
    private static string WithoutNameOf(string code) =>
        code.Contains("nameof", StringComparison.OrdinalIgnoreCase) ? DataFlowLineRegexes.NameOfExpression().Replace(code, "nameof()") : code;

    /// <summary>
    ///     Whether <paramref name="pattern" /> judges a symbol by its name. A symbol without one,
    ///     such as the return local of a Visual Basic lambda, matches no such pattern.
    /// </summary>
    private static bool MatchesByName(DataFlowPattern pattern) => pattern.Kind is DataFlowPatternKind.Name or DataFlowPatternKind.Method or DataFlowPatternKind.Symbol;

    /// <summary>The destination argument's static type of a stream/upload copy call, if the call passes one.</summary>
    private static ITypeSymbol? CopyDestinationType(IEnumerable<(IOperation Value, IParameterSymbol? Parameter)> arguments) =>
        UnwrappedArgumentType(arguments.FirstOrDefault(argument => IsCopyDestination(argument.Parameter?.Name)).Value);

    /// <summary>
    ///     The text a <c>Method</c>/<c>Symbol</c> pattern compares against. A property, field or
    ///     event renders as its bare name through the fully qualified display format, so
    ///     `ZipArchiveEntry.FullName` or a WebForms `TextBox.Text` could never match a qualified
    ///     pattern; members are qualified by their containing type, as methods already are.
    /// </summary>
    private static string PatternSymbolText(ISymbol symbol, string described) =>
        symbol is IPropertySymbol or IFieldSymbol or IEventSymbol && symbol.ContainingType is { } containingType
            ? $"{Normalize(containingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))}.{symbol.Name}"
            : described;

    internal static DataFlowPatternSet LoadPatterns(string? patternsPath, string? patternPacks)
    {
        var defaults = CreateDefaultPatterns();
        ApplyPatternPacks(defaults, patternPacks);
        if (string.IsNullOrWhiteSpace(patternsPath))
        {
            return defaults;
        }

        var json = SafeFileRead.TryReadAllText(patternsPath, out var patternsJson) ? patternsJson : throw new IOException($"the patterns file could not be read: {patternsPath}");
        DataFlowPatternSet userPatterns;
        try
        {
            userPatterns = JsonSerializer.Deserialize<DataFlowPatternSet>(json, JsonOptions) ?? new DataFlowPatternSet();
        }
        catch (JsonException ex)
        {
            // The serializer's message quotes the offending text. The MCP server returns error
            // messages to its client, and a pattern path can name any readable file, so the
            // rethrown message gives the position only and no inner exception.
            throw new JsonException(string.Create(CultureInfo.InvariantCulture,
                $"Pattern file is not valid JSON (line {(ex.LineNumber ?? 0) + 1}, byte {(ex.BytePositionInLine ?? 0) + 1})."));
        }
        defaults.Sources.AddRange(NormalizeTargets(userPatterns.Sources, DataFlowPatternTarget.Source, CustomPack));
        defaults.Sinks.AddRange(NormalizeTargets(userPatterns.Sinks, DataFlowPatternTarget.Sink, CustomPack));
        defaults.Passthroughs.AddRange(NormalizeTargets(userPatterns.Passthroughs, DataFlowPatternTarget.Passthrough, CustomPack));
        defaults.Sanitizers.AddRange(NormalizeTargets(userPatterns.Sanitizers, DataFlowPatternTarget.Sanitizer, CustomPack));
        return defaults;
    }

    /// <summary>
    ///     Single source of truth for the built-in pattern pack names. The CLI help text and the
    ///     docs drift test read this list so `--pattern-packs` help can never lag behind the
    ///     packs actually shipped by <see cref="ApplyPatternPacks"/>.
    /// </summary>
    public static readonly string[] DefaultPatternPackNames =
    [
        "aspnet", "data", "filesystem", "serialization", "cloud", "rpc", "auth", "crypto", "grpc", "messaging", "ai", "mcp",
        "xss", "xxe", "injection", "log", "redos", "template"
    ];

    private static void ApplyPatternPacks(DataFlowPatternSet patterns, string? patternPacks)
    {
        var requested = (patternPacks ?? "all")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(pack => pack.ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (requested.Count == 0 || requested.Contains("all"))
        {
            requested = DefaultPatternPackNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        patterns.PatternPacks = requested.OrderBy(pack => pack, StringComparer.OrdinalIgnoreCase).ToList();

        // Each pack's block below appends its patterns after the previous block's, so the
        // pattern lists cut at the snapshots into one range per pack; what came before the first
        // snapshot is the base set every run carries and has no pack.
        var snapshots = new List<(string Pack, int Sources, int Sinks, int Passthroughs, int Sanitizers)>();
        void Snapshot(string pack) => snapshots.Add((pack, patterns.Sources.Count, patterns.Sinks.Count, patterns.Passthroughs.Count, patterns.Sanitizers.Count));

        Snapshot("aspnet");
        if (requested.Contains("aspnet"))
        {
            patterns.Sources.AddRange([
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Type, Pattern = "Microsoft.AspNetCore.Mvc.IActionResult", Match = DataFlowMatchKind.Contains, Category = "http", Description = "ASP.NET MVC action result context" },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "FromBody", Match = DataFlowMatchKind.Contains, Category = "http", Description = "ASP.NET model-bound body input" },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "FromQuery", Match = DataFlowMatchKind.Contains, Category = "http", Description = "ASP.NET query input" },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "FromForm", Match = DataFlowMatchKind.Contains, Category = "http", Description = "ASP.NET form input" },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "FromRoute", Match = DataFlowMatchKind.Contains, Category = "http", Description = "ASP.NET route input" },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "FromHeader", Match = DataFlowMatchKind.Contains, Category = "http", Description = "ASP.NET header input" },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "AsParameters", Match = DataFlowMatchKind.Contains, Category = "http", Description = "Minimal API [AsParameters] bound input" },
                // Property-level binding: a Razor PageModel's [BindProperty] and a Blazor
                // component's [SupplyParameterFromQuery]/[SupplyParameterFromForm] are filled
                // from the request; reading the property reads the request.
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "BindProperty", Match = DataFlowMatchKind.Contains, Category = "http", Description = "Razor Pages [BindProperty] request-bound property" },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "SupplyParameterFromQuery", Match = DataFlowMatchKind.Contains, Category = "http", Description = "Blazor query-string bound property" },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "SupplyParameterFromForm", Match = DataFlowMatchKind.Contains, Category = "http", Description = "Blazor form bound property" }
            ]);
            patterns.Sinks.AddRange([
                // LocalRedirect is the safe form (it rejects non-local URLs) and RedirectToAction
                // and friends take route values, not URLs, so only the URL-taking redirects match.
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = @"^Microsoft\.AspNetCore\.Mvc\.ControllerBase\.Redirect(Permanent)?(Preserve(Method)?)?\(", Match = DataFlowMatchKind.Regex, Category = "redirect", Description = "ASP.NET redirect" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.AspNetCore.Mvc.RedirectResult..ctor", Match = DataFlowMatchKind.Contains, Category = "redirect", Description = "ASP.NET RedirectResult", SinkParameters = ["url"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.AspNetCore.Mvc.ControllerBase.PhysicalFile", Match = DataFlowMatchKind.Contains, Category = "file", Description = "ASP.NET physical file result", SinkParameters = ["physicalPath"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = @"^Microsoft\.AspNetCore\.Http\.(Typed)?Results\.(File|PhysicalFile)\(", Match = DataFlowMatchKind.Regex, Category = "file", Description = "Minimal API file result", SinkParameters = ["path"] }
            ]);
            patterns.Sanitizers.AddRange([
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Name, Pattern = "IsLocalUrl", Match = DataFlowMatchKind.Exact, Category = "redirect-validation", Description = "Local-URL check guarding a redirect" }
            ]);
        }

        Snapshot("data");
        if (requested.Contains("data"))
        {
            patterns.Sinks.AddRange([
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Dapper.SqlMapper.Query", Match = DataFlowMatchKind.Contains, Category = "sql", Description = "Dapper raw SQL query", SinkParameters = ["sql", "command"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Dapper.SqlMapper.Execute", Match = DataFlowMatchKind.Contains, Category = "sql", Description = "Dapper raw SQL execution", SinkParameters = ["sql", "command"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Npgsql.NpgsqlCommand", Match = DataFlowMatchKind.Contains, Category = "sql", Description = "PostgreSQL command" }
            ]);
            patterns.Sanitizers.AddRange([
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Name, Pattern = "AddWithValue", Match = DataFlowMatchKind.Exact, Category = "sql-parameterization", Description = "Parameterized SQL binding" },
                // Method-anchored on purpose: a bare Name/Exact "Add" sanitizer matched List<T>.Add and
                // every other Add in the BCL, masking real SQL flows. Only provider parameter
                // collections parameterize; anything else named Add must stop sanitizing.
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "SqlParameterCollection.Add", Match = DataFlowMatchKind.Contains, Category = "sql-parameterization", Description = "Parameterized SQL binding (System.Data/Microsoft.Data.SqlClient)" },
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "NpgsqlParameterCollection.Add", Match = DataFlowMatchKind.Contains, Category = "sql-parameterization", Description = "Parameterized SQL binding (Npgsql)" },
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "MySqlParameterCollection.Add", Match = DataFlowMatchKind.Contains, Category = "sql-parameterization", Description = "Parameterized SQL binding (MySQL)" },
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "SqliteParameterCollection.Add", Match = DataFlowMatchKind.Contains, Category = "sql-parameterization", Description = "Parameterized SQL binding (SQLite)" },
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "OracleParameterCollection.Add", Match = DataFlowMatchKind.Contains, Category = "sql-parameterization", Description = "Parameterized SQL binding (Oracle)" },
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "NpgsqlParameter.", Match = DataFlowMatchKind.Contains, Category = "sql-parameterization", Description = "Npgsql parameter construction" },
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "SqlParameter.", Match = DataFlowMatchKind.Contains, Category = "sql-parameterization", Description = "SqlParameter construction" }
            ]);
        }

        Snapshot("filesystem");
        if (requested.Contains("filesystem"))
        {
            patterns.Sanitizers.AddRange([
                // GetFullPath is not a sanitizer: it resolves `..` segments, it does not confine
                // the result to a base directory.
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "System.IO.Path.GetFileName", Match = DataFlowMatchKind.Contains, Category = "path-validation", Description = "Path traversal limiting filename extraction" }
            ]);
            patterns.Sources.AddRange([
                // Zip slip: an archive entry's name is attacker-chosen, `../` included.
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Symbol, Pattern = @"^(System\.IO\.Compression\.ZipArchiveEntry\.(FullName|Name)|System\.Formats\.Tar\.TarEntry\.(Name|LinkName))$", Match = DataFlowMatchKind.Regex, Category = "archive", Description = "Archive entry name (zip slip)", TaintKinds = ["archive-entry", "path"] }
            ]);
            patterns.Sinks.AddRange([
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.IO\.(FileInfo|DirectoryInfo)\.\.ctor\(", Match = DataFlowMatchKind.Regex, Category = "file", Description = "File system info construction" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.IO\.(StreamReader|StreamWriter)\.\.ctor\(", Match = DataFlowMatchKind.Regex, Category = "file", Description = "File reader/writer opened by path", SinkParameters = ["path"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.IO\.Compression\.(ZipFile|ZipFileExtensions)\.ExtractTo(File|Directory)\w*\(", Match = DataFlowMatchKind.Regex, Category = "file", Description = "Zip extraction target", SinkParameters = ["destinationFileName", "destinationDirectoryName"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.Formats\.Tar\.(TarFile\.ExtractToDirectory|TarEntry\.ExtractToFile)\w*\(", Match = DataFlowMatchKind.Regex, Category = "file", Description = "Tar extraction target", SinkParameters = ["destinationFileName", "destinationDirectoryName"] }
            ]);
        }

        Snapshot("serialization");
        if (requested.Contains("serialization"))
        {
            patterns.Sinks.AddRange([
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Newtonsoft.Json.JsonConvert.DeserializeObject", Match = DataFlowMatchKind.Contains, Category = "deserialization", Description = "JSON deserialization" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Text.Json.JsonSerializer.Deserialize", Match = DataFlowMatchKind.Contains, Category = "deserialization", Description = "JSON deserialization" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "YamlDotNet.Serialization.IDeserializer.Deserialize", Match = DataFlowMatchKind.Contains, Category = "deserialization", Description = "YAML deserialization" }
            ]);
        }

        Snapshot("cloud");
        if (requested.Contains("cloud"))
        {
            patterns.Sources.AddRange([
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "QueueTrigger", Match = DataFlowMatchKind.Contains, Category = "serverless", Description = "Azure Queue trigger" },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "ServiceBusTrigger", Match = DataFlowMatchKind.Contains, Category = "serverless", Description = "Azure Service Bus trigger" },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "KafkaTrigger", Match = DataFlowMatchKind.Contains, Category = "serverless", Description = "Kafka trigger" }
            ]);
        }

        Snapshot("rpc");
        if (requested.Contains("rpc"))
        {
            patterns.Sources.AddRange([
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Namespace, Pattern = "Orleans", Match = DataFlowMatchKind.Prefix, Category = "rpc", Description = "Orleans grain request" },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Namespace, Pattern = "Grpc", Match = DataFlowMatchKind.Prefix, Category = "rpc", Description = "gRPC request" }
            ]);
        }

        Snapshot("auth");
        if (requested.Contains("auth"))
        {
            patterns.Sinks.AddRange([
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Pattern = "CreateToken", Match = DataFlowMatchKind.Exact, Category = "auth", Description = "Token creation" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Pattern = "SignInAsync", Match = DataFlowMatchKind.Exact, Category = "auth", Description = "Authentication sign-in" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Pattern = "GeneratePasswordResetTokenAsync", Match = DataFlowMatchKind.Exact, Category = "auth", Description = "Password reset token generation" }
            ]);
        }

        Snapshot("crypto");
        if (requested.Contains("crypto"))
        {
            patterns.Sources.AddRange([
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Code, Pattern = "-----BEGIN", Match = DataFlowMatchKind.Contains, Category = "crypto-material", Description = "PEM encoded crypto material", TaintKinds = ["secret", "crypto-key"] },
                // Bare "key"/"keys" names matched every KeyValuePair iteration and cache
                // dictionary in a codebase, minting most of the crypto slices on real apps, so the
                // bare words are gone. Only compound key identifiers (apiKey, client_secret,
                // session_key, hmacKey, …) mint crypto-material sources; [_.\-]? bridges the
                // separator inside compounds.
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Name, Pattern = @"(?i)(?:^|[_.\-\d])(?:api|public|private|session|auth|access|signing|sign|master|shared|account|license|encryption|crypto|cert|certificate|token|storage|product|hmac|client|server|symmetric|asymmetric|primary|secondary|rotation)[_.\-]?keys?(?:name|size|length|value|material|path|id|store|vault|ring|pair|stream|data|bytes)?(?:s)?$", Match = DataFlowMatchKind.Regex, Category = "crypto-material", Description = "Compound key identifier (apiKey, session_key, hmacKey, …)", TaintKinds = ["secret", "crypto-key"] },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Name, Pattern = @"(?i)(?:^|[_.\-\d])secrets?(?:$|[_.\-\d])", Match = DataFlowMatchKind.Regex, Category = "secret", Description = "Secret-like value (word-boundary)", TaintKinds = ["secret"] },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Name, Pattern = @"(?i)(?:^|[_.\-\d])(?:client|server|api|app|shared|access|auth|token|signing|encryption)[_.\-]?secrets?(?:name|path|id)?$", Match = DataFlowMatchKind.Regex, Category = "secret", Description = "Compound secret identifier (client_secret, …)", TaintKinds = ["secret"] },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Name, Pattern = @"^(iv|IV|.*[a-z0-9]Iv|.*[_\.-](iv|IV))$", Match = DataFlowMatchKind.Regex, Category = "crypto-material", Description = "IV-like value", TaintKinds = ["crypto-iv", "crypto-nonce"] },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Name, Pattern = @"^(nonce|Nonce|NONCE|.*[a-z0-9]Nonce|.*[_\.-](nonce|Nonce|NONCE))$", Match = DataFlowMatchKind.Regex, Category = "crypto-material", Description = "Nonce-like value", TaintKinds = ["crypto-nonce"] }
            ]);
            patterns.Sinks.AddRange([
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Security.Cryptography", Match = DataFlowMatchKind.Contains, Category = "crypto", Description = "Cryptographic API", TaintKinds = ["crypto-key", "secret"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.IdentityModel.Tokens", Match = DataFlowMatchKind.Contains, Category = "jwt", Description = "JWT signing/validation API", TaintKinds = ["jwt", "secret"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "X509Certificate2", Match = DataFlowMatchKind.Contains, Category = "certificate", Description = "Certificate loading", TaintKinds = ["certificate", "secret"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Code, Pattern = "ServerCertificateCustomValidationCallback", Match = DataFlowMatchKind.Contains, Category = "tls", Description = "TLS certificate validation callback", TaintKinds = ["certificate"] }
            ]);
            patterns.Sanitizers.AddRange([
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "System.Security.Cryptography.RandomNumberGenerator", Match = DataFlowMatchKind.Contains, Category = "secure-random", Description = "Cryptographically secure random source", RemovesTaintKinds = ["insecure-random"] }
            ]);
        }

        Snapshot("grpc");
        if (requested.Contains("grpc"))
        {
            patterns.Sources.AddRange([
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Type, Pattern = "Grpc.Core.ServerCallContext", Match = DataFlowMatchKind.Contains, Category = "rpc", Description = "gRPC server call context" }
            ]);
            patterns.Sinks.AddRange([
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "GrpcChannel.ForAddress", Match = DataFlowMatchKind.Contains, Category = "network", Description = "gRPC channel creation", TaintKinds = ["rpc"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Grpc.Net.Client.GrpcChannel", Match = DataFlowMatchKind.Contains, Category = "network", Description = "gRPC client channel", TaintKinds = ["rpc"] }
            ]);
        }

        Snapshot("messaging");
        if (requested.Contains("messaging"))
        {
            patterns.Sources.AddRange([
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Type, Pattern = "ConsumeContext", Match = DataFlowMatchKind.Contains, Category = "rpc", Description = "MassTransit consume context" }
            ]);
            patterns.Sinks.AddRange([
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "IPublishEndpoint.Publish", Match = DataFlowMatchKind.Contains, Category = "messaging", Description = "MassTransit publish", TaintKinds = ["rpc"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "ISendEndpoint.Send", Match = DataFlowMatchKind.Contains, Category = "messaging", Description = "MassTransit send", TaintKinds = ["rpc"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "DaprClient.InvokeMethodAsync", Match = DataFlowMatchKind.Contains, Category = "rpc", Description = "Dapr service invocation", TaintKinds = ["rpc"] }
            ]);
        }

        Snapshot("ai");
        if (requested.Contains("ai"))
        {
            patterns.Sources.AddRange([
                // Qualified deliberately. A bare Contains on "ChatResponse"/"GetResponseAsync" matched
                // System.Net.WebRequest.GetResponseAsync() and any ChatResponseDto, reporting every
                // legacy WebRequest call site in a codebase as attacker-influenced LLM output, and the
                // symbol IS resolved here, so per the AGENTS.md heuristic policy the qualified form is
                // the correct one, matching the paired sink below.
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Type, Pattern = "Microsoft.Extensions.AI.ChatResponse", Match = DataFlowMatchKind.Contains, Category = "llm-output", Description = "LLM model output (treated as attacker-influenced)", TaintKinds = ["llm"] },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.Extensions.AI.IChatClient.GetResponseAsync", Match = DataFlowMatchKind.Contains, Category = "llm-output", Description = "LLM response value", TaintKinds = ["llm"] },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.SemanticKernel.Kernel.InvokePromptAsync", Match = DataFlowMatchKind.Contains, Category = "llm-output", Description = "LLM response value", TaintKinds = ["llm"] }
            ]);
            patterns.Sinks.AddRange([
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.Extensions.AI.IChatClient.GetResponseAsync", Match = DataFlowMatchKind.Contains, Category = "prompt", Description = "Prompt flowing into a model call (prompt injection)", TaintKinds = ["prompt-injection"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.SemanticKernel.Kernel.InvokePromptAsync", Match = DataFlowMatchKind.Contains, Category = "prompt", Description = "Semantic Kernel prompt invocation", TaintKinds = ["prompt-injection"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Type, Pattern = @"^(?:[\w.]+\.)?ChatMessage$", Match = DataFlowMatchKind.Regex, Category = "prompt", Description = "Chat message construction (exact type; DTO/ViewModel variants excluded)", TaintKinds = ["prompt-injection"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "OpenAI.Chat.ChatClient.CompleteChatAsync", Match = DataFlowMatchKind.Contains, Category = "prompt", Description = "OpenAI chat completion", TaintKinds = ["prompt-injection"] }
            ]);
        }

        Snapshot("mcp");
        if (requested.Contains("mcp"))
        {
            patterns.Sources.AddRange([
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "McpServerTool", Match = DataFlowMatchKind.Contains, Category = "mcp", Description = "MCP server tool parameter (attacker-controlled)", TaintKinds = ["mcp"] },
                new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "McpServerPrompt", Match = DataFlowMatchKind.Contains, Category = "mcp", Description = "MCP server prompt argument", TaintKinds = ["mcp"] }
            ]);
            patterns.Sinks.AddRange([
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "McpClientFactory.CreateAsync", Match = DataFlowMatchKind.Contains, Category = "mcp-egress", Description = "Outbound MCP client connection", TaintKinds = ["rpc"] }
            ]);
        }

        Snapshot("xss");
        if (requested.Contains("xss"))
        {
            patterns.Sinks.AddRange([
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "HtmlHelper.Raw", Match = DataFlowMatchKind.Contains, Category = "xss", Description = "Unencoded HTML output (IHtmlHelper.Raw/HtmlHelper.Raw)" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Web.HttpResponse.Write", Match = DataFlowMatchKind.Contains, Category = "xss", Description = "Legacy HttpResponse.Write of unencoded markup" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Web.HttpResponse.WriteLiteral", Match = DataFlowMatchKind.Contains, Category = "xss", Description = "Legacy HttpResponse.WriteLiteral" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.AspNetCore.Components.MarkupString", Match = DataFlowMatchKind.Contains, Category = "xss", Description = "Blazor MarkupString construction or cast bypasses encoding" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.AspNetCore.Html.HtmlString..ctor", Match = DataFlowMatchKind.Contains, Category = "xss", Description = "HtmlString wraps markup without encoding" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = @"\.AppendHtml(Line)?\(", Match = DataFlowMatchKind.Regex, Category = "xss", Description = "AppendHtml writes markup without encoding" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Code, Pattern = "Html.Raw(", Match = DataFlowMatchKind.Contains, Category = "xss", Description = "Razor @Html.Raw fallback for syntax-only views", Confidence = "Low" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Code, Pattern = ".InnerHtml =", Match = DataFlowMatchKind.Contains, Category = "xss", Description = "WebForms/DOM InnerHtml assignment", Confidence = "Low" }
            ]);
            // HtmlEncoder.Encode / WebUtility.HtmlEncode sanitizers ship in the default set already.
        }

        Snapshot("xxe");
        if (requested.Contains("xxe"))
        {
            // Descriptions state the observed fact (a tainted document reaching an XML parser) and
            // never assert that the parser is unhardened: hardening is only *verifiable* in source
            // mode, where the guard markers below and the walker's hardened-symbol map suppress the
            // sink. In IL mode those guards are invisible, so the finding is confidence-downgraded
            // at slice construction (see DataFlowAssembly.GuardDependentCategories) rather than
            // claiming knowledge the analysis does not have.
            patterns.Sinks.AddRange([
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Xml.XmlDocument.Load", Match = DataFlowMatchKind.Contains, Category = "xxe", Description = "Tainted document parsed by XmlDocument.Load/LoadXml (resolver hardening not verified)" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Xml.XmlTextReader", Match = DataFlowMatchKind.Contains, Category = "xxe", Description = "Tainted document read by XmlTextReader (DTD handling not verified)" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Xml.XmlReader.Create", Match = DataFlowMatchKind.Contains, Category = "xxe", Description = "Tainted document parsed by XmlReader.Create (settings hardening not verified)" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Xml.Linq.XDocument.Load", Match = DataFlowMatchKind.Contains, Category = "xxe", Description = "Tainted document parsed by XDocument.Load (resolver hardening not verified)" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Xml.XPath.XPathDocument", Match = DataFlowMatchKind.Contains, Category = "xxe", Description = "Tainted document parsed by XPathDocument (resolver hardening not verified)" }
            ]);
            // Hardening markers (spacing-tolerant regexes, not exact strings): a sink invocation
            // whose text or *arguments* carry one of these is treated as hardened and suppressed.
            // Cross-statement hardening, `var s = new XmlReaderSettings(); s.XmlResolver = null;`
            //, is tracked separately by the walker (hardened-symbol map), which covers the
            // idiomatic form the invocation text cannot show.
            patterns.Sanitizers.AddRange([
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Code, Pattern = @"XmlResolver\s*=\s*null", Match = DataFlowMatchKind.Regex, Category = "xxe-hardening", Description = "Null XML resolver disables external entity resolution" },
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Code, Pattern = @"DtdProcessing\s*=\s*(DtdProcessing\s*\.\s*)?(Prohibit|Ignore)", Match = DataFlowMatchKind.Regex, Category = "xxe-hardening", Description = "DtdProcessing.Prohibit/Ignore disallow or skip DTDs" },
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Code, Pattern = "XmlSecureResolver", Match = DataFlowMatchKind.Contains, Category = "xxe-hardening", Description = "XmlSecureResolver constrains entity resolution" }
            ]);
        }

        Snapshot("injection");
        if (requested.Contains("injection"))
        {
            patterns.Sinks.AddRange([
                // LDAP (CWE-90)
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.DirectoryServices.DirectoryEntry", Match = DataFlowMatchKind.Contains, Category = "ldap", Description = "DirectoryEntry construction with attacker-influenced path/filter" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.DirectoryServices.DirectorySearcher", Match = DataFlowMatchKind.Contains, Category = "ldap", Description = "DirectorySearcher with tainted filter" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.DirectoryServices.Protocols.SearchRequest", Match = DataFlowMatchKind.Contains, Category = "ldap", Description = "LDAP SearchRequest with tainted filter" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Novell.Directory.Ldap", Match = DataFlowMatchKind.Contains, Category = "ldap", Description = "Novell LDAP query with tainted filter" },
                // XPath (CWE-643)
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "XPathNavigator.Select", Match = DataFlowMatchKind.Contains, Category = "xpath", Description = "XPathNavigator.Select with tainted expression" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "XPathNavigator.Compile", Match = DataFlowMatchKind.Contains, Category = "xpath", Description = "XPathNavigator.Compile with tainted expression" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "XPathNavigator.Evaluate", Match = DataFlowMatchKind.Contains, Category = "xpath", Description = "XPathNavigator.Evaluate with tainted expression" },
                // XPath (CWE-643). XmlDocument.SelectNodes/SelectSingleNode are inherited from
                // XmlNode, so a type-qualified Method pattern never sees them, Name/Exact anchors
                // the resolved symbol instead.
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Pattern = "SelectNodes", Match = DataFlowMatchKind.Exact, Category = "xpath", Description = "SelectNodes with tainted XPath" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Pattern = "SelectSingleNode", Match = DataFlowMatchKind.Exact, Category = "xpath", Description = "SelectSingleNode with tainted XPath" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "XPathExpression.Compile", Match = DataFlowMatchKind.Contains, Category = "xpath", Description = "XPathExpression.Compile with tainted expression" },
                // NoSQL (CWE-943)
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "MongoDB.Bson.BsonDocument.Parse", Match = DataFlowMatchKind.Contains, Category = "nosql", Description = "BsonDocument.Parse with tainted JSON query" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "MongoDB.Driver.FilterDefinitionBuilder.Where", Match = DataFlowMatchKind.Contains, Category = "nosql", Description = "String-filter Where clause (expression form is parameterized)" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "MongoDB.Driver.IMongoDatabase.RunCommand", Match = DataFlowMatchKind.Contains, Category = "nosql", Description = "RunCommand with tainted command document" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Pattern = "ScriptEvaluate", Match = DataFlowMatchKind.Exact, Category = "nosql", Description = "Redis Lua script evaluation (code injection adjacent)" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Pattern = "LuaScript", Match = DataFlowMatchKind.Exact, Category = "nosql", Description = "Redis LuaScript preparation from tainted source" },
                // Code evaluation (CWE-94/CWE-917)
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.CodeAnalysis.CSharp.Scripting.CSharpScript.", Match = DataFlowMatchKind.Contains, Category = "code-injection", Description = "Roslyn scripting evaluates tainted C#", SinkParameters = ["code"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Linq.Dynamic.Core.DynamicQueryableExtensions.", Match = DataFlowMatchKind.Contains, Category = "code-injection", Description = "Dynamic LINQ expression from tainted text", SinkParameters = ["predicate", "selector", "ordering", "keySelector", "resultSelector", "propertyName"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Linq.Dynamic.Core.DynamicExpressionParser.Parse", Match = DataFlowMatchKind.Contains, Category = "code-injection", Description = "Dynamic LINQ lambda parsed from tainted text", SinkParameters = ["expression"] }
            ]);
        }

        Snapshot("log");
        if (requested.Contains("log"))
        {
            patterns.Sinks.AddRange([
                // Message bodies (CWE-117). Logging tainted values is usually intentional, so the
                // category defaults to Low severity; header values (CWE-113) stay Medium.
                // Real call sites resolve to the extension classes (LoggerExtensions.LogError,
                // DebugLoggerExtension, …), not the interface, anchor both shapes.
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.Extensions.Logging.LoggerExtensions", Match = DataFlowMatchKind.Contains, Category = "log", Description = "Logger extension output with tainted message/template", Severity = "Low", Confidence = "Low" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.Extensions.Logging.ILogger", Match = DataFlowMatchKind.Contains, Category = "log", Description = "Logger output with tainted message/template", Severity = "Low", Confidence = "Low" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Console.WriteLine", Match = DataFlowMatchKind.Contains, Category = "log", Description = "Console output with tainted text", Severity = "Low", Confidence = "Low" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Console.Write", Match = DataFlowMatchKind.Contains, Category = "log", Description = "Console output with tainted text", Severity = "Low", Confidence = "Low" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Serilog", Match = DataFlowMatchKind.Contains, Category = "log", Description = "Serilog output with tainted message", Severity = "Low", Confidence = "Low" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "NLog.Logger", Match = DataFlowMatchKind.Contains, Category = "log", Description = "NLog output with tainted message", Severity = "Low", Confidence = "Low" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "NLog.LogManager", Match = DataFlowMatchKind.Contains, Category = "log", Description = "NLog static logger output", Severity = "Low", Confidence = "Low" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "log4net.ILog", Match = DataFlowMatchKind.Contains, Category = "log", Description = "log4net output with tainted message", Severity = "Low", Confidence = "Low" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "log4net.LogManager", Match = DataFlowMatchKind.Contains, Category = "log", Description = "log4net static logger output", Severity = "Low", Confidence = "Low" },
                // Response headers (CWE-113): real Append/Add calls are
                // Microsoft.AspNetCore.Http.HeaderDictionaryExtensions methods.
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.AspNetCore.Http.HeaderDictionaryExtensions", Match = DataFlowMatchKind.Contains, Category = "header", Description = "Response header extension with tainted value" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "IHeaderDictionary.Append", Match = DataFlowMatchKind.Contains, Category = "header", Description = "Response header append with tainted value" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "IHeaderDictionary.Add", Match = DataFlowMatchKind.Contains, Category = "header", Description = "Response header add with tainted value" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Web.HttpResponse.AppendHeader", Match = DataFlowMatchKind.Contains, Category = "header", Description = "Legacy AppendHeader with tainted value" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Pattern = "AppendHeader", Match = DataFlowMatchKind.Exact, Category = "header", Description = "Response header append with tainted value" }
            ]);
            patterns.Sanitizers.AddRange([
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "System.Text.Encodings.Web.UrlEncoder.Encode", Match = DataFlowMatchKind.Contains, Category = "header-encoding", Description = "URL encoding for header values" },
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "System.Net.WebUtility.UrlEncode", Match = DataFlowMatchKind.Contains, Category = "header-encoding", Description = "URL encoding for header values" },
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Code, Pattern = ".Replace(\"\\n\",", Match = DataFlowMatchKind.Contains, Category = "crlf-strip", Description = "Newline stripping for log/header injection" },
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Code, Pattern = ".Replace(\"\\r\",", Match = DataFlowMatchKind.Contains, Category = "crlf-strip", Description = "Carriage-return stripping for log/header injection" },
                new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Code, Pattern = ".Replace(Environment.NewLine,", Match = DataFlowMatchKind.Contains, Category = "crlf-strip", Description = "Newline stripping for log/header injection" }
            ]);
        }

        Snapshot("redos");
        if (requested.Contains("redos"))
        {
            patterns.Sinks.AddRange([
                // Tainted *pattern* arguments. Tainted subjects validated against a fixed regex are the
                // correct pattern, so these default to Low severity; catastrophic *literal* patterns are
                // additionally flagged statically by the ReDoS literal heuristic.
                // Only the pattern argument: matching a tainted *input* against a fixed regex is
                // what validation looks like.
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Text.RegularExpressions.Regex..ctor", Match = DataFlowMatchKind.Contains, Category = "redos", Description = "Regex constructed from tainted pattern", Severity = "Medium", SinkParameters = ["pattern"] },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.Text\.RegularExpressions\.Regex\.(IsMatch|Match|Matches|Replace|Split|Count|EnumerateMatches|EnumerateSplits)\(", Match = DataFlowMatchKind.Regex, Category = "redos", Description = "Static Regex call with tainted pattern argument", Severity = "Medium", SinkParameters = ["pattern"] }
            ]);
        }

        Snapshot("template");
        if (requested.Contains("template"))
        {
            patterns.Sinks.AddRange([
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Fluid.FluidTemplate", Match = DataFlowMatchKind.Contains, Category = "template", Description = "Fluid template parse/render of tainted source" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Scriban.Template", Match = DataFlowMatchKind.Contains, Category = "template", Description = "Scriban template parse/render of tainted source" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "HandlebarsDotNet.Handlebars", Match = DataFlowMatchKind.Contains, Category = "template", Description = "Handlebars.NET compile of tainted template" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "RazorEngine", Match = DataFlowMatchKind.Contains, Category = "template", Description = "RazorEngine RunCompile with tainted template" },
                new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "DotLiquid.Template", Match = DataFlowMatchKind.Contains, Category = "template", Description = "DotLiquid template parse/render of tainted source" }
            ]);
        }

        Snapshot(string.Empty);
        for (var index = 0; index + 1 < snapshots.Count; index++)
        {
            var (pack, sources, sinks, passthroughs, sanitizers) = snapshots[index];
            var next = snapshots[index + 1];
            TagRange(patterns.Sources, sources, next.Sources, pack);
            TagRange(patterns.Sinks, sinks, next.Sinks, pack);
            TagRange(patterns.Passthroughs, passthroughs, next.Passthroughs, pack);
            TagRange(patterns.Sanitizers, sanitizers, next.Sanitizers, pack);
        }

        static void TagRange(List<DataFlowPattern> list, int start, int end, string pack)
        {
            for (var position = start; position < end; position++)
            {
                list[position].Pack = pack;
            }
        }
    }

    /// <summary>The pack name a <c>--patterns</c> file's patterns carry.</summary>
    internal const string CustomPack = "custom";

    /// <summary>
    ///     Every pattern text with the packs that declare it (null for the base set). A text more
    ///     than one pack declares keeps all of them, so no pack's claim on it is lost.
    /// </summary>
    internal static Dictionary<string, List<string?>> PacksByPattern(DataFlowPatternSet patterns)
    {
        var packsByPattern = new Dictionary<string, List<string?>>(StringComparer.Ordinal);
        foreach (var pattern in patterns.Sources.Concat(patterns.Sinks).Concat(patterns.Passthroughs).Concat(patterns.Sanitizers))
        {
            if (!packsByPattern.TryGetValue(pattern.Pattern, out var packs))
            {
                packsByPattern[pattern.Pattern] = packs = [];
            }

            if (!packs.Contains(pattern.Pack))
            {
                packs.Add(pattern.Pack);
            }
        }

        return packsByPattern;
    }

    /// <summary>
    ///     Records on each slice the pattern packs it needs (<see cref="DataFlowSlice.Packs" />): for
    ///     each node of the slice that matched a pattern, the packs of its patterns, unless one of
    ///     them is a base pattern, which every run carries. A node matched by the base
    ///     <c>Deserialize</c> and the serialization pack's <c>JsonSerializer.Deserialize</c> needs
    ///     no pack, so a walk without the serialization pack still finds the slice.
    /// </summary>
    private static void TagSlicePacks(DataFlowResult result, DataFlowPatternSet patterns)
    {
        var packsByPattern = PacksByPattern(patterns);
        var nodesById = result.Nodes.ToDictionaryFirstWins(node => node.Id, StringComparer.Ordinal);
        foreach (var slice in result.Slices)
        {
            SortedSet<string>? packs = null;
            foreach (var nodeId in slice.NodeIds)
            {
                if (!nodesById.TryGetValue(nodeId, out var node) || node.MatchedPatterns.Count == 0)
                {
                    continue;
                }

                var nodePacks = node.MatchedPatterns
                    .SelectMany(matched => packsByPattern.TryGetValue(matched, out var declared) ? declared : [null])
                    .ToList();
                if (nodePacks.Contains(null))
                {
                    continue;
                }

                foreach (var pack in nodePacks)
                {
                    (packs ??= new SortedSet<string>(StringComparer.Ordinal)).Add(pack!);
                }
            }

            slice.Packs = packs?.ToList();
        }
    }

    /// <summary>
    ///     Validates every entry of a user-supplied pattern list at load: a null list, a null
    ///     entry, an empty Pattern, an out-of-range enum and an invalid regex raise an
    ///     ArgumentException naming the index. The messages quote nothing from the file (a
    ///     pattern path can name any readable file, and these errors travel to MCP clients).
    ///     A Regex-kind pattern is compiled once here with the user-pattern match timeout, so
    ///     a catastrophic pattern costs one timeout instead of per-line recompiles and
    ///     unbounded backtracking.
    /// </summary>
    private static IEnumerable<DataFlowPattern> NormalizeTargets(IEnumerable<DataFlowPattern>? patterns, DataFlowPatternTarget target, string pack)
    {
        if (patterns is null)
        {
            throw new ArgumentException("Pattern list is null.");
        }
        var index = -1;
        foreach (var pattern in patterns)
        {
            index++;
            if (pattern is null)
            {
                throw new ArgumentException($"Pattern list entry at index {index} is null.");
            }
            if (string.IsNullOrWhiteSpace(pattern.Pattern))
            {
                throw new ArgumentException($"Pattern list entry at index {index} has an empty Pattern.");
            }
            if (!Enum.IsDefined(pattern.Kind) || !Enum.IsDefined(pattern.Match))
            {
                throw new ArgumentException($"Pattern list entry at index {index} has an out-of-range enum value.");
            }
            pattern.Target = target;
            pattern.Pack = pack;
            if (pattern.Match == DataFlowMatchKind.Regex)
            {
                UserPatternRegex.Compile(pattern, index);
            }
            yield return pattern;
        }
    }

    /// <summary>
    ///     The user-supplied <c>--patterns</c> regexes keep their backtracking semantics by
    ///     design (lookarounds have no NonBacktracking form), so every match attempt runs with
    ///     a timeout, and an attempt that times out counts as no match for that value only: the
    ///     pattern keeps running on every later value, so one slow value cannot change what
    ///     other values match. The built-in regexes are repo-authored and run without a timeout
    ///     (NonBacktracking where their syntax allows, plain backtracking for the few that use
    ///     lookarounds), so a built-in pattern never depends on timing and the output stays
    ///     byte-identical for every worker count.
    /// </summary>
    internal static class UserPatternRegex
    {
        internal static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

        /// <summary>Compiles a validated user Regex-kind pattern once; called from pattern loading, where an invalid pattern names its index.</summary>
        public static void Compile(DataFlowPattern pattern, int index)
        {
            if (pattern.CompiledRegex is not null)
            {
                return;
            }
            try
            {
                pattern.CompiledRegex = new Regex(pattern.Pattern, RegexOptions.CultureInvariant, MatchTimeout);
            }
            catch (Exception ex) when (ex is ArgumentException or RegexParseException)
            {
                // The exception type names the problem; the pattern text stays out of the
                // message, because these errors travel to MCP clients.
                throw new ArgumentException($"Pattern list entry at index {index} is not a valid regular expression ({ex.GetType().Name}).");
            }
        }

        public static bool IsMatch(string value, DataFlowPattern pattern)
        {
            var compiled = pattern.CompiledRegex ?? CompileBuiltIn(pattern);
            if (compiled is null)
            {
                return false;
            }
            try
            {
                return compiled.IsMatch(value);
            }
            catch (RegexMatchTimeoutException)
            {
                // Only a user regex has a timeout. The value counts as no match; the pattern is
                // not disabled.
                Interlocked.Increment(ref pattern.timeoutCount);
                return false;
            }
        }

        private static Regex? CompileBuiltIn(DataFlowPattern pattern)
        {
            Regex compiled;
            try
            {
                compiled = new Regex(pattern.Pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
            }
            catch (NotSupportedException)
            {
                // Lookarounds, backreferences and the like: repo-authored, so plain backtracking
                // without a timeout, as before.
                try
                {
                    compiled = new Regex(pattern.Pattern, RegexOptions.CultureInvariant);
                }
                catch (ArgumentException)
                {
                    return null;
                }
            }
            catch (ArgumentException)
            {
                // A built-in pattern that does not parse is a defect the tests catch; it matches nothing.
                return null;
            }
            // Concurrent first uses may each compile; one instance wins and all use it.
            return Interlocked.CompareExchange(ref pattern.compiledRegex, compiled, null) ?? compiled;
        }

        /// <summary>
        ///     One diagnostic per user pattern that timed out, in pattern order (sources, sinks,
        ///     passthroughs, sanitizers; each pattern's index within its list), so the text does
        ///     not depend on which thread hit the timeout. The count itself can differ between
        ///     runs for a pathological pattern the user wrote, as a timeout depends on the
        ///     machine's load; the output of a built-in pattern never does.
        /// </summary>
        public static void AddTimeoutDiagnostics(DataFlowPatternSet patterns, List<string> diagnostics)
        {
            AddFor("sources", patterns.Sources);
            AddFor("sinks", patterns.Sinks);
            AddFor("passthroughs", patterns.Passthroughs);
            AddFor("sanitizers", patterns.Sanitizers);

            void AddFor(string list, List<DataFlowPattern> entries)
            {
                // The index is the entry's position in the user's own list (the one the load-time
                // validation errors name), not in the merged list that starts with the built-ins.
                var userIndex = -1;
                foreach (var entry in entries)
                {
                    if (entry.Pack != CustomPack)
                    {
                        continue;
                    }
                    userIndex++;
                    var count = entry.TimeoutCount;
                    if (count > 0)
                    {
                        diagnostics.Add(string.Create(CultureInfo.InvariantCulture,
                            $"{count} match attempt(s) of user pattern {userIndex} in {list} (kind {entry.Kind}) timed out after {MatchTimeout.TotalSeconds:0}s and counted as no match for those values only; backtracking pattern."));
                    }
                }
            }
        }
    }

    private static DataFlowPatternSet CreateDefaultPatterns() => new()
    {
        Sources =
        [
            // Forwarded-header tracking, first in the list on purpose: MatchSymbol also matches
            // Type-kind patterns against a member's containing type, and both passes keep list
            // order, so the whole-HttpRequest/HttpContext patterns below would otherwise take
            // these members first and report them as plain http. These are the request values
            // the ASP.NET Core ForwardedHeaders middleware rewrites (verified against
            // src/Middleware/HttpOverrides), spoofable only behind a proxy that passes
            // X-Forwarded-* through. The (get_)? alternation matches the property text the
            // source walker renders and the get_ accessor symbol the IL pass resolves with one
            // pattern. System.Web's UserHostAddress/IsSecureConnection are deliberately absent:
            // IIS/ARR does not rewrite REMOTE_ADDR or the connection's TLS state, so behind a
            // proxy they hold the proxy's own facts, not client-set values (Url is kept: it is
            // rebuilt from the client-chosen Host header). No code-text fallback: like the
            // .Request.Headers collection patterns, these are symbol-resolved only.
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Symbol, Pattern = @"^Microsoft\.AspNetCore\.Http\.ConnectionInfo\.(get_)?RemoteIpAddress\b", Match = DataFlowMatchKind.Regex, Category = ForwardedHeaders.Category, TaintKinds = ["client-ip", "http"], Description = "Client IP the ForwardedHeaders middleware rewrites from X-Forwarded-For" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Symbol, Pattern = @"^Microsoft\.AspNetCore\.Http\.ConnectionInfo\.(get_)?RemotePort\b", Match = DataFlowMatchKind.Regex, Category = ForwardedHeaders.Category, TaintKinds = ["client-ip", "http"], Description = "Client port the ForwardedHeaders middleware rewrites from X-Forwarded-For" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Symbol, Pattern = @"^Microsoft\.AspNetCore\.Http\.Features\.IHttpConnectionFeature\.(get_)?RemoteIpAddress\b", Match = DataFlowMatchKind.Regex, Category = ForwardedHeaders.Category, TaintKinds = ["client-ip", "http"], Description = "Client IP through the connection feature the ForwardedHeaders middleware rewrites" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Symbol, Pattern = @"^Microsoft\.AspNetCore\.Http\.HttpRequest\.(get_)?Host\b", Match = DataFlowMatchKind.Regex, Category = ForwardedHeaders.Category, TaintKinds = ["host", "http"], Description = "Request host the ForwardedHeaders middleware rewrites from X-Forwarded-Host" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Symbol, Pattern = @"^Microsoft\.AspNetCore\.Http\.HttpRequest\.(get_)?(Scheme|IsHttps)\b", Match = DataFlowMatchKind.Regex, Category = ForwardedHeaders.Category, TaintKinds = ["scheme", "http"], Description = "Request scheme the ForwardedHeaders middleware rewrites from X-Forwarded-Proto (IsHttps derives from it)" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Symbol, Pattern = "Microsoft.AspNetCore.Http.Extensions.UriHelper.GetDisplayUrl", Match = DataFlowMatchKind.Contains, Category = ForwardedHeaders.Category, TaintKinds = ["host", "http"], Description = "Display URL built from the rewritten request scheme and host" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Symbol, Pattern = "Microsoft.AspNetCore.Http.Extensions.UriHelper.GetEncodedUrl", Match = DataFlowMatchKind.Contains, Category = ForwardedHeaders.Category, TaintKinds = ["host", "http"], Description = "Encoded URL built from the rewritten request scheme and host" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Symbol, Pattern = @"^System\.Web\.HttpRequest\.(get_)?Url\b", Match = DataFlowMatchKind.Regex, Category = ForwardedHeaders.Category, TaintKinds = ["host", "http"], Description = "Legacy System.Web request URL rebuilt from the client-chosen Host header" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Parameter, Pattern = "Main", Match = DataFlowMatchKind.Exact, Category = "cli", Description = "Command-line Main arguments" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Parameter, Pattern = "request", Match = DataFlowMatchKind.Exact, Category = "message", Description = "Request/message handler input" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Parameter, Pattern = "command", Match = DataFlowMatchKind.Exact, Category = "message", Description = "Command handler input" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Parameter, Pattern = "query", Match = DataFlowMatchKind.Exact, Category = "message", Description = "Query handler input" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Parameter, Pattern = "model", Match = DataFlowMatchKind.Exact, Category = "http", Description = "MVC model-bound input" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Parameter, Pattern = "input", Match = DataFlowMatchKind.Exact, Category = "input", Description = "Generic input parameter" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "HttpGet", Match = DataFlowMatchKind.Prefix, Category = "http", Description = "ASP.NET HTTP endpoint parameter" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "HttpPost", Match = DataFlowMatchKind.Prefix, Category = "http", Description = "ASP.NET HTTP endpoint parameter" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "HttpPut", Match = DataFlowMatchKind.Prefix, Category = "http", Description = "ASP.NET HTTP endpoint parameter" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "HttpDelete", Match = DataFlowMatchKind.Prefix, Category = "http", Description = "ASP.NET HTTP endpoint parameter" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "HttpPatch", Match = DataFlowMatchKind.Prefix, Category = "http", Description = "ASP.NET HTTP endpoint parameter" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "Route", Match = DataFlowMatchKind.Prefix, Category = "http", Description = "ASP.NET route endpoint parameter" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "FunctionName", Match = DataFlowMatchKind.Contains, Category = "serverless", Description = "Azure Function entry point parameter" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Attribute, Pattern = "HttpTrigger", Match = DataFlowMatchKind.Contains, Category = "serverless", Description = "Azure Function HTTP trigger parameter" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Type, Pattern = "Microsoft.AspNetCore.Http.HttpRequest", Match = DataFlowMatchKind.Contains, Category = "http", Description = "ASP.NET HttpRequest" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Type, Pattern = "Microsoft.AspNetCore.Http.HttpContext", Match = DataFlowMatchKind.Contains, Category = "http", Description = "ASP.NET HttpContext" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Type, Pattern = "Microsoft.AspNetCore.Http.IFormFile", Match = DataFlowMatchKind.Contains, Category = "http", Description = "Uploaded file" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Method, Pattern = "System.Console.ReadLine", Match = DataFlowMatchKind.Contains, Category = "cli", Description = "Console input" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.Console\.(In|OpenStandardInput)\b", Match = DataFlowMatchKind.Regex, Category = "cli", Description = "Console standard input reader" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Symbol, Pattern = ".Request.Query", Match = DataFlowMatchKind.Contains, Category = "http", Description = "HTTP query string" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Symbol, Pattern = ".Request.Form", Match = DataFlowMatchKind.Contains, Category = "http", Description = "HTTP form data" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Symbol, Pattern = ".Request.Body", Match = DataFlowMatchKind.Contains, Category = "http", Description = "HTTP request body" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Symbol, Pattern = ".Request.Headers", Match = DataFlowMatchKind.Contains, Category = "http", Description = "HTTP headers" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Symbol, Pattern = ".Request.Cookies", Match = DataFlowMatchKind.Contains, Category = "http", Description = "HTTP cookies" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Code, Pattern = "Request[", Match = DataFlowMatchKind.Contains, Category = "http", Description = "ASP.NET request collection" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Code, Pattern = "Request.QueryString", Match = DataFlowMatchKind.Contains, Category = "http", Description = "ASP.NET query string" },
            // WebForms, Windows Forms and WPF control values. Bound, the control's property symbol
            // names the declaring type, and the pattern names the input-bearing types of each
            // desktop explicitly: a namespace-wide pattern also took a Label's, a Button's or a
            // form's own Text and a ProgressBar's Value, none of which takes user input, and
            // missed the WPF members declared one namespace down (`Selector.SelectedValue`,
            // `RangeBase.Value`, both in `...Controls.Primitives`). Unbound (a legacy
            // project without its references), only the control's conventional name is left: the
            // name fallback judges a read whose receiver resolves to nothing, and a read whose
            // receiver is a field, where the conventional name is the designer's. It accepts a
            // this./Me. receiver, which the bound reads reach through their type patterns anyway.
            // A bare ".Text" substring matched System.Text, StringBuilder and every Roslyn
            // `syntax.Text` in the tree.
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.Web\.UI\.WebControls\.(TextBox|ListControl|DropDownList|ListBox|CheckBoxList|RadioButtonList|ListItem|HiddenField|ServerValidateEventArgs)\.(Text|Value|SelectedValue)$", Match = DataFlowMatchKind.Regex, Category = "webforms", Description = "ASP.NET WebForms control value" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.Web\.UI\.HtmlControls\.(HtmlInputControl|HtmlInputText|HtmlInputFile|HtmlTextArea|HtmlSelect)\.(Text|Value|SelectedValue)$", Match = DataFlowMatchKind.Regex, Category = "webforms", Description = "ASP.NET WebForms control value", ExcludedReceiverTypes = ["System.Web.UI.HtmlControls.HtmlInputButton", "System.Web.UI.HtmlControls.HtmlInputImage", "System.Web.UI.HtmlControls.HtmlInputCheckBox"] },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.Windows\.Forms\.(TextBox|TextBoxBase|MaskedTextBox|RichTextBox|ComboBox|ListBox|CheckedListBox|ListControl|DateTimePicker|NumericUpDown|TrackBar|UpDownBase|DomainUpDown|ToolStripControlHost)\.(Text|Value|SelectedValue)$", Match = DataFlowMatchKind.Regex, Category = "webforms", Description = "Windows Forms control value" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.Windows\.Controls\.(TextBox|ComboBox|Slider|DatePicker)\.(Text|Value|SelectedValue)$", Match = DataFlowMatchKind.Regex, Category = "webforms", Description = "WPF control value" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.Windows\.Controls\.Primitives\.(TextBoxBase|Selector|RangeBase)\.(Text|Value|SelectedValue)$", Match = DataFlowMatchKind.Regex, Category = "webforms", Description = "WPF control value", ExcludedReceiverTypes = ["System.Windows.Controls.ProgressBar", "System.Windows.Controls.Primitives.ScrollBar"] },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Code, Pattern = @"^(?:(?i:this|me)\.)?(?i:(txt|tbx?|textbox|ddl|dropdown|hdn|hidden|input)[A-Za-z0-9_]*)\.(Text|Value|SelectedValue)$", Match = DataFlowMatchKind.Regex, Category = "webforms", Description = "ASP.NET WebForms control value (by control name)", Confidence = "Low", ReceiverNameOnly = true },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Code, Pattern = ".SelectedItem.Value", Match = DataFlowMatchKind.Contains, Category = "webforms", Description = "ASP.NET WebForms selected value" },
            new() { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Type, Pattern = "Grpc.Core.ServerCallContext", Match = DataFlowMatchKind.Contains, Category = "rpc", Description = "gRPC server call context" }
        ],
        Sinks =
        [
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Diagnostics.Process.Start", Match = DataFlowMatchKind.Contains, Category = "command", Description = "Process execution" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Type, Pattern = "System.Diagnostics.ProcessStartInfo", Match = DataFlowMatchKind.Contains, Category = "command", Description = "Process execution configuration" },
            // .NET 11 process-launch surface: `Run` covers Run/RunAsync/RunAndCaptureText/RunAndCaptureTextAsync
            // because the pattern is a Contains match on the method symbol; StartAndForget and the
            // SafeProcessHandle factory are separate methods a tainted command must not bypass.
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Diagnostics.Process.Run", Match = DataFlowMatchKind.Contains, Category = "command", Description = "Process execution (.NET 11 run-and-capture helpers)" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Diagnostics.Process.StartAndForget", Match = DataFlowMatchKind.Contains, Category = "command", Description = "Fire-and-forget process launch" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.Win32.SafeHandles.SafeProcessHandle.Start", Match = DataFlowMatchKind.Contains, Category = "command", Description = "Process launch via safe handle" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.IO.File.", Match = DataFlowMatchKind.Contains, Category = "file", Description = "File system operation" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.IO.Directory.", Match = DataFlowMatchKind.Contains, Category = "file", Description = "Directory operation" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.IO.FileStream", Match = DataFlowMatchKind.Contains, Category = "file", Description = "File stream operation" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.IO.Path.Combine", Match = DataFlowMatchKind.Contains, Category = "file", Description = "Path construction" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Pattern = "SaveAs", Match = DataFlowMatchKind.Exact, Category = "file", Description = "File upload save" },
            // The real file-writing copy surface, resolved on the method's declaring type (a
            // MemoryStream's copy declares on Stream): Stream's CopyTo and CopyToAsync, whose
            // pattern text prefixes both names and every overload's rendered symbol,
            // MemoryStream's own WriteTo, and IFormFile's upload copies. `this` names the
            // receiver because an upload's taint is the file being copied, not the destination
            // stream; `destination`/`stream`/`target` are the destination parameters the
            // metadata names (IsCopyDestination).
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.IO.Stream.CopyTo", Match = DataFlowMatchKind.Contains, Category = "file", Description = "Stream copy", SinkParameters = ["this", "destination"], SkipInMemoryDestination = true },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.IO.MemoryStream.WriteTo", Match = DataFlowMatchKind.Contains, Category = "file", Description = "Memory stream written to a stream", SinkParameters = ["this", "stream"], SkipInMemoryDestination = true },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.IO.FileInfo.CopyTo", Match = DataFlowMatchKind.Contains, Category = "file", Description = "File copy to a caller-chosen path", SinkParameters = ["destFileName"] },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.AspNetCore.Http.IFormFile.CopyTo", Match = DataFlowMatchKind.Contains, Category = "file", Description = "Uploaded file copy", SinkParameters = ["this", "target"], SkipInMemoryDestination = true },
            // An unresolved call has no declaring type to match, so its bare name and its text
            // stay the only file-copy evidence there alone: on a bound tree the same name is
            // string.CopyTo, Array.CopyTo or the app's own copy, an in-memory move no file
            // receives, and a TryCopyTo( text is indistinguishable from a CopyTo( one (issue
            // #163).
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Pattern = "CopyTo", Match = DataFlowMatchKind.Exact, Category = "file", Description = "Unresolved stream/file copy", UnboundOnly = true, SkipInMemoryDestination = true },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Code, Pattern = "SaveAs(", Match = DataFlowMatchKind.Contains, Category = "file", Description = "File upload save" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Code, Pattern = "CopyTo(", Match = DataFlowMatchKind.Contains, Category = "file", Description = "Unresolved stream/file copy", UnboundOnly = true, SkipInMemoryDestination = true },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Code, Pattern = "Server.MapPath", Match = DataFlowMatchKind.Contains, Category = "file", Description = "Server path mapping" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Net.Http.HttpClient.", Match = DataFlowMatchKind.Contains, Category = "network", Description = "Outbound HTTP request" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Net.Http.Json.HttpClientJsonExtensions.", Match = DataFlowMatchKind.Contains, Category = "network", Description = "Outbound HTTP JSON request", SinkParameters = ["requestUri"] },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.Net\.Http\.HttpRequestMessage\.(\.ctor|set_RequestUri)\(", Match = DataFlowMatchKind.Regex, Category = "network", Description = "Outbound HTTP request target", SinkParameters = ["requestUri", "value"] },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.Net\.(WebRequest|HttpWebRequest)\.Create(Http|Default)?\(", Match = DataFlowMatchKind.Regex, Category = "network", Description = "Outbound WebRequest" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.Net\.WebClient\.(Download|Upload|Open)\w*\(", Match = DataFlowMatchKind.Regex, Category = "network", Description = "Outbound WebClient request", SinkParameters = ["address"] },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Response.Redirect", Match = DataFlowMatchKind.Contains, Category = "redirect", Description = "HTTP redirect" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Pattern = "Redirect", Match = DataFlowMatchKind.Exact, Category = "redirect", Description = "HTTP redirect" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "GetGrain", Match = DataFlowMatchKind.Contains, Category = "rpc", Description = "Orleans grain dispatch" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Pattern = "GetGrain", Match = DataFlowMatchKind.Exact, Category = "rpc", Description = "Orleans grain dispatch" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Data.SqlClient.SqlCommand", Match = DataFlowMatchKind.Contains, Category = "sql", Description = "SQL command" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "Microsoft.Data.SqlClient.SqlCommand", Match = DataFlowMatchKind.Contains, Category = "sql", Description = "SQL command" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "MySqlCommand", Match = DataFlowMatchKind.Contains, Category = "sql", Description = "MySQL command" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "SqliteCommand", Match = DataFlowMatchKind.Contains, Category = "sql", Description = "SQLite command" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Pattern = "ExecuteNonQuery", Match = DataFlowMatchKind.Exact, Category = "sql", Description = "SQL command execution" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Pattern = "ExecuteReader", Match = DataFlowMatchKind.Exact, Category = "sql", Description = "SQL query execution" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "ExecuteSqlRaw", Match = DataFlowMatchKind.Contains, Category = "sql", Description = "Entity Framework raw SQL execution", SinkParameters = ["sql"] },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "FromSqlRaw", Match = DataFlowMatchKind.Contains, Category = "sql", Description = "Entity Framework raw SQL query", SinkParameters = ["sql"] },
            // Only the SQL text is dangerous: the trailing parameter values are bound, never spliced.
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "SqlQueryRaw", Match = DataFlowMatchKind.Contains, Category = "sql", Description = "Entity Framework raw SQL query (SqlQueryRaw)", SinkParameters = ["sql"] },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Data.Common.DbDataSource.CreateCommand", Match = DataFlowMatchKind.Contains, Category = "sql", Description = "ADO.NET data-source command text" },
            // Property stores run setters: `cmd.CommandText = q` on the provider-neutral command types.
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.Data\.(Common\.DbCommand|IDbCommand)\.set_CommandText\(", Match = DataFlowMatchKind.Regex, Category = "sql", Description = "SQL command text assignment" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.Data\.(Common\.DbBatchCommand)\.set_CommandText\(", Match = DataFlowMatchKind.Regex, Category = "sql", Description = "SQL batch command text assignment" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Reflection.Assembly.Load", Match = DataFlowMatchKind.Contains, Category = "reflection", Description = "Dynamic assembly loading" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Type.GetType", Match = DataFlowMatchKind.Contains, Category = "reflection", Description = "Dynamic type lookup" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.Reflection\.Assembly\.GetType\(string", Match = DataFlowMatchKind.Regex, Category = "reflection", Description = "Dynamic type lookup in an assembly" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Activator.CreateInstance", Match = DataFlowMatchKind.Contains, Category = "reflection", Description = "Dynamic instantiation" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "System.Runtime.Loader.AssemblyLoadContext.LoadFrom", Match = DataFlowMatchKind.Contains, Category = "reflection", Description = "Dynamic assembly loading (AssemblyLoadContext)" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Method, Pattern = "BinaryFormatter.Deserialize", Match = DataFlowMatchKind.Contains, Category = "deserialization", Description = "BinaryFormatter deserialization" },
            new() { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Name, Pattern = "Deserialize", Match = DataFlowMatchKind.Exact, Category = "deserialization", Description = "Object deserialization" }
        ],
        Passthroughs =
        [
            new() { Target = DataFlowPatternTarget.Passthrough, Kind = DataFlowPatternKind.Method, Pattern = "System.String.Concat", Match = DataFlowMatchKind.Contains, Category = "string" },
            new() { Target = DataFlowPatternTarget.Passthrough, Kind = DataFlowPatternKind.Method, Pattern = "System.String.Format", Match = DataFlowMatchKind.Contains, Category = "string" },
            new() { Target = DataFlowPatternTarget.Passthrough, Kind = DataFlowPatternKind.Method, Pattern = "ToString", Match = DataFlowMatchKind.Contains, Category = "string" },
            new() { Target = DataFlowPatternTarget.Passthrough, Kind = DataFlowPatternKind.Method, Pattern = "Trim", Match = DataFlowMatchKind.Contains, Category = "string" },
            new() { Target = DataFlowPatternTarget.Passthrough, Kind = DataFlowPatternKind.Method, Pattern = "Replace", Match = DataFlowMatchKind.Contains, Category = "string" }
        ],
        Sanitizers =
        [
            // Encoders neutralize the sinks they encode for, not every sink: an HTML-encoded value
            // still injects a shell command or a path. HtmlEncoder/JavaScriptEncoder/UrlEncoder
            // calls bind to the inherited TextEncoder.Encode, and every TextEncoder escapes control
            // characters, so CR/LF injection is covered too.
            new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "System.Text.Encodings.Web.TextEncoder.Encode", Match = DataFlowMatchKind.Contains, Category = "html-encoding", Description = "Web text encoding (HtmlEncoder/JavaScriptEncoder/UrlEncoder)", SanitizesCategories = ["xss", "header", "log"] },
            new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "System.Text.Encodings.Web.HtmlEncoder.Encode", Match = DataFlowMatchKind.Contains, Category = "html-encoding", Description = "HTML encoding", SanitizesCategories = ["xss", "header", "log"] },
            new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "System.Net.WebUtility.HtmlEncode", Match = DataFlowMatchKind.Contains, Category = "html-encoding", Description = "HTML encoding", SanitizesCategories = ["xss"] },
            new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "System.Web.HttpUtility.HtmlEncode", Match = DataFlowMatchKind.Contains, Category = "html-encoding", Description = "HTML encoding", SanitizesCategories = ["xss"] },
            new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "System.Uri.EscapeDataString", Match = DataFlowMatchKind.Contains, Category = "url-encoding", Description = "URL component encoding", SanitizesCategories = ["xss", "header", "log", "redirect"] },
            // A parsed number, date or id carries no injectable text.
            new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = @"^(System\.(Byte|SByte|Int16|UInt16|Int32|UInt32|Int64|UInt64|Int128|UInt128|Half|Single|Double|Decimal|Boolean|Guid|DateTime|DateTimeOffset|DateOnly|TimeOnly|TimeSpan)|byte|sbyte|short|ushort|int|uint|long|ulong|float|double|decimal|bool)\.Parse(Exact)?\(", Match = DataFlowMatchKind.Regex, Category = "type-conversion", Description = "Parse into a non-text type" },
            new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = @"^System\.Convert\.To(Byte|SByte|Int16|UInt16|Int32|UInt32|Int64|UInt64|Single|Double|Decimal|Boolean|DateTime)\(", Match = DataFlowMatchKind.Regex, Category = "type-conversion", Description = "Convert into a non-text type" },
            new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "System.Text.RegularExpressions.Regex.Escape", Match = DataFlowMatchKind.Contains, Category = "regex-escaping", Description = "Regex metacharacter escaping", SanitizesCategories = ["redos"] },
            new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Method, Pattern = "System.Text.RegularExpressions.Regex.IsMatch", Match = DataFlowMatchKind.Contains, Category = "validation", Description = "Regex validator used as a guard" },
            new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Name, Pattern = "IsMatch", Match = DataFlowMatchKind.Exact, Category = "validation", Description = "Validator method used as a guard or sanitizer" },
            new() { Target = DataFlowPatternTarget.Sanitizer, Kind = DataFlowPatternKind.Name, Pattern = "TryParse", Match = DataFlowMatchKind.Exact, Category = "validation", Description = "Parse validator" }
        ]
    };

    private static List<string> GetSourceFiles(string path)
    {
        var attributes = File.GetAttributes(path);
        if (!attributes.HasFlag(FileAttributes.Directory))
        {
            var extension = Path.GetExtension(path);
            return extension.Equals(Constants.CSharpSourceExtension, StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase) ||
                   IsLanguageFrontendExtension(extension)
                ? [path]
                : [];
        }

        // Enumeration is best-effort: scanned trees can contain unreadable or over-long
        // subtrees; those are skipped with a console warning and the readable remainder is
        // returned instead of crashing the scan.
        var sourceFiles = new List<string>();
        foreach (var file in SafeFileRead.EnumerateTreeFiles(path))
        {
            var extension = Path.GetExtension(file);
            if (!extension.Equals(Constants.CSharpSourceExtension, StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase) &&
                !IsLanguageFrontendExtension(extension))
            {
                continue;
            }
            // Build output, an npm package's sources (issue #153) and generator output: the
            // rule methods and crypto apply too.
            if (PathSegments.IsBuildOutputOrGeneratedSource(path, file))
            {
                continue;
            }
            sourceFiles.Add(file);
        }
        return sourceFiles;
    }

    private static bool IsLanguageFrontendExtension(string extension) => extension.Equals(Constants.FSharpSourceExtension, StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(Constants.FSharpSignatureExtension, StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(Constants.FSharpScriptExtension, StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(Constants.RSourceExtension, StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".rmd", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".qmd", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(Constants.CSourceExtension, StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(Constants.CppSourceExtension, StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".cc", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".cxx", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(Constants.CppHeaderExtension, StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".hpp", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".hh", StringComparison.OrdinalIgnoreCase);

    private static void AnalyzeLanguageFrontendDataFlows(string basePath, IEnumerable<string> files, DataFlowPatternSet patterns, DataFlowResult result)
    {
        var nodeCounter = result.Nodes.Count;
        var edgeCounter = result.Edges.Count;
        var sliceCounter = result.Slices.Count;
        foreach (var file in files.Where(file => IsLanguageFrontendExtension(Path.GetExtension(file))))
        {
            var language = DetectLanguageFrontend(file);
            var tainted = new Dictionary<string, DataFlowNode>(StringComparer.OrdinalIgnoreCase);
            var lines = SafeFileRead.TryReadAllLines(file);
            if (lines is null)
            {
                continue;
            }
            string? currentMethod = null;
            string? currentClass = Path.GetFileNameWithoutExtension(file);
            string? currentNamespace = language;
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index];
                if (string.IsNullOrWhiteSpace(line))
                {
                    // A blank line carries no source, sink or assignment, and a hostile file
                    // of blank lines must not pay the per-line scan budget.
                    continue;
                }
                UpdateLanguageContext(line, language, ref currentNamespace, ref currentClass, ref currentMethod);
                var sourceMatch = MatchLanguageSource(line, language, patterns);
                var assignedName = ExtractAssignedName(line, language);
                if (sourceMatch is not null)
                {
                    var sourceNode = CreateLanguageNode(result, ref nodeCounter, "Source", assignedName ?? sourceMatch.Pattern, true, false, sourceMatch, basePath, file, index + 1, Math.Max(1, line.IndexOf(sourceMatch.Pattern, StringComparison.OrdinalIgnoreCase) + 1), currentNamespace, currentClass, currentMethod, line);
                    sourceNode.Properties["language"] = language;
                    sourceNode.Properties["analysis"] = "language-frontend";
                    if (!string.IsNullOrWhiteSpace(assignedName)) tainted[assignedName] = sourceNode;
                }

                var sinkMatch = MatchLanguageSink(line, language, patterns);
                if (sinkMatch is null) continue;
                var taintedInputs = tainted.Where(kvp => line.Contains(kvp.Key, StringComparison.OrdinalIgnoreCase)).Select(kvp => kvp.Value).ToList();
                if (taintedInputs.Count == 0 && sourceMatch is not null)
                {
                    taintedInputs.Add(result.Nodes.Last());
                }
                if (taintedInputs.Count == 0) continue;

                var sinkNode = CreateLanguageNode(result, ref nodeCounter, "Sink", sinkMatch.Pattern, false, true, sinkMatch, basePath, file, index + 1, Math.Max(1, line.IndexOf(sinkMatch.Pattern, StringComparison.OrdinalIgnoreCase) + 1), currentNamespace, currentClass, currentMethod, line);
                sinkNode.Properties["language"] = language;
                sinkNode.Properties["analysis"] = "language-frontend";
                foreach (var source in taintedInputs.DistinctBy(node => node.Id))
                {
                    var edge = new DataFlowEdge
                    {
                        Id = $"dfl{++edgeCounter}",
                        SourceId = source.Id,
                        TargetId = sinkNode.Id,
                        Kind = "LanguageFrontendFlow",
                        Label = assignedName,
                        SourcePurl = source.Purl,
                        TargetPurl = sinkNode.Purl,
                        Path = Directory.Exists(basePath) ? SourceDocumentPaths.RelativePath(basePath, file) : Path.GetFileName(file),
                        FileName = Path.GetFileName(file),
                        LineNumber = index + 1,
                        ColumnNumber = 1
                    };
                    result.Edges.Add(edge);
                    result.Slices.Add(new DataFlowSlice
                    {
                        Id = $"dfsl{++sliceCounter}",
                        SourceId = source.Id,
                        SinkId = sinkNode.Id,
                        NodeIds = [source.Id, sinkNode.Id],
                        EdgeIds = [edge.Id],
                        SourceCategory = source.Category,
                        SinkCategory = sinkNode.Category,
                        SinkArgument = line.Trim(),
                        SinkArgumentIndex = 0,
                        TaintKinds = sourceMatch?.TaintKinds.Concat(sinkMatch.TaintKinds).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? sinkMatch.TaintKinds,
                        Confidence = "Low",
                        Summary = $"{language} frontend data flow from {source.Name} to {sinkNode.Name}."
                    });
                }
            }
        }
    }

    private static DataFlowNode CreateLanguageNode(DataFlowResult result, ref int nodeCounter, string kind, string name, bool isSource, bool isSink, DataFlowPattern pattern, string basePath, string file, int line, int column, string? namespaceName, string? className, string? methodName, string code)
    {
        var node = new DataFlowNode
        {
            Id = $"dfln{++nodeCounter}",
            Kind = kind,
            Name = name,
            Path = Directory.Exists(basePath) ? SourceDocumentPaths.RelativePath(basePath, file) : Path.GetFileName(file),
            FileName = Path.GetFileName(file),
            Namespace = namespaceName,
            ClassName = className,
            MethodName = methodName,
            LineNumber = line,
            ColumnNumber = column,
            IsSource = isSource,
            IsSink = isSink,
            MatchedPatterns = [pattern.Pattern],
            Category = pattern.Category,
            Code = code.Trim().Length <= 240 ? code.Trim() : code.Trim()[..240] + "…",
            Evidence =
            [
                new AnalysisEvidence
                {
                    Kind = AnalysisEvidenceKind.LanguageFrontend,
                    Source = "language-frontend",
                    Description = "Data-flow node discovered by non-Roslyn language frontend.",
                    FileName = Path.GetFileName(file),
                    LineNumber = line,
                    ColumnNumber = column
                }
            ]
        };
        node.Properties["confidence"] = pattern.Confidence;
        if (pattern.TaintKinds.Count > 0) node.Properties["taintKinds"] = string.Join(",", pattern.TaintKinds);
        result.Nodes.Add(node);
        return node;
    }

    private static string DetectLanguageFrontend(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".fs" or ".fsi" or ".fsx" => "fsharp",
        ".r" or ".rmd" or ".qmd" => "r",
        _ => "vcpp"
    };

    private static void UpdateLanguageContext(string line, string language, ref string? namespaceName, ref string? className, ref string? methodName)
    {
        var trimmed = line.Trim();
        if (language == "fsharp")
        {
            var module = DataFlowLineRegexes.FSharpModuleLineRegex().Match(trimmed);
            if (module.Success) namespaceName = module.Groups[1].Value;
            var type = DataFlowLineRegexes.FSharpTypeLineRegex().Match(trimmed);
            if (type.Success) className = type.Groups[1].Value;
            var fn = DataFlowLineRegexes.FSharpFunctionLineRegex().Match(trimmed);
            if (fn.Success) methodName = fn.Groups[1].Value;
        }
        else if (language == "r")
        {
            var fn = DataFlowLineRegexes.RFunctionLineRegex().Match(trimmed);
            if (fn.Success) methodName = fn.Groups[1].Value;
        }
        else
        {
            var fn = DataFlowLineRegexes.CppFunctionLineRegex().Match(trimmed);
            if (fn.Success)
            {
                if (fn.Groups[1].Success) className = fn.Groups[1].Value;
                methodName = fn.Groups[2].Value;
            }
        }
    }

    private static string? ExtractAssignedName(string line, string language)
    {
        var match = language switch
        {
            "r" => DataFlowLineRegexes.RAssignmentLineRegex().Match(line),
            "fsharp" => DataFlowLineRegexes.FSharpAssignmentLineRegex().Match(line),
            _ => DataFlowLineRegexes.CppAssignmentLineRegex().Match(line)
        };
        return match.Success ? match.Groups[1].Value : null;
    }

    private static DataFlowPattern? MatchLanguageSource(string line, string language, DataFlowPatternSet patterns)
    {
        var defaults = language switch
        {
            "r" => new[] { "input$", "req$", "commandArgs", "Sys.getenv", "fileInput" },
            "fsharp" => new[] { "Request.Query", "Request.Form", "Request.Body", "HttpContext", "argv", "Console.ReadLine" },
            _ => new[] { "argv", "getenv", "std::cin", "recv(", "ReadFile", "InternetReadFile" }
        };
        var patternMatch = patterns.Sources.FirstOrDefault(pattern => PatternMatches(line, pattern));
        if (patternMatch is not null) return patternMatch;
        var token = defaults.FirstOrDefault(candidate => line.Contains(candidate, StringComparison.OrdinalIgnoreCase));
        return token is null
            ? null
            : new DataFlowPattern { Target = DataFlowPatternTarget.Source, Kind = DataFlowPatternKind.Code, Pattern = token, Category = language == "r" ? "r-input" : language == "fsharp" ? "fsharp-input" : "native-input", Description = "Language frontend input source", TaintKinds = ["user-input"], Confidence = "Low" };
    }

    private static DataFlowPattern? MatchLanguageSink(string line, string language, DataFlowPatternSet patterns)
    {
        var defaults = language switch
        {
            "r" => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["system("] = "command", ["system2("] = "command", ["shell("] = "command", ["eval("] = "eval", ["parse("] = "eval", ["dbGetQuery"] = "sql", ["dbExecute"] = "sql", ["httr::GET"] = "network", ["download.file"] = "network" },
            "fsharp" => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Process.Start"] = "command", ["SqlCommand"] = "sql", ["File."] = "file", ["HttpClient"] = "network", ["Deserialize"] = "deserialization" },
            _ => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["system("] = "command", ["popen("] = "command", ["CreateProcess"] = "command", ["SQLExecDirect"] = "sql", ["strcpy"] = "memory", ["sprintf"] = "memory", ["EVP_DecryptInit"] = "crypto", ["SSL_CTX_set_verify"] = "tls" }
        };
        var patternMatch = patterns.Sinks.FirstOrDefault(pattern => PatternMatches(line, pattern));
        if (patternMatch is not null) return patternMatch;
        foreach (var (token, category) in defaults)
        {
            if (line.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return new DataFlowPattern { Target = DataFlowPatternTarget.Sink, Kind = DataFlowPatternKind.Code, Pattern = token, Category = category, Description = "Language frontend sink", TaintKinds = [category], Confidence = "Low" };
            }
        }
        return null;
    }

    private static bool PatternMatches(string value, DataFlowPattern pattern)
    {
        return pattern.Match switch
        {
            DataFlowMatchKind.Exact => value.Equals(pattern.Pattern, StringComparison.OrdinalIgnoreCase),
            DataFlowMatchKind.Prefix => value.StartsWith(pattern.Pattern, StringComparison.OrdinalIgnoreCase),
            DataFlowMatchKind.Suffix => value.EndsWith(pattern.Pattern, StringComparison.OrdinalIgnoreCase),
            DataFlowMatchKind.Regex => UserPatternRegex.IsMatch(value, pattern),
            _ => value.Contains(pattern.Pattern, StringComparison.OrdinalIgnoreCase)
        };
    }

    /// <summary>
    ///     One reference list per family of the tree's <see cref="SourceFamilies" /> partition
    ///     (issue #146): each family's framework references with the tree's build-output and
    ///     restore-cache offers replayed into it, so the per-name unification (one reference per
    ///     assembly name, highest version first, issue #81) picks the same copy per family it
    ///     picked when the tree compiled as one. A single-family tree keeps exactly the set and
    ///     diagnostics order the previous single-set builder produced.
    /// </summary>
    private static List<(SourceFamilies.FamilyPlan Plan, List<PortableExecutableReference> References)> GetFamilyMetadataReferences(string path, List<string> diagnostics, PackageUrlResolver purlResolver, SourceFamilies.PartitionPlan partition, out Func<SourceFamilies.AliasPlan, IReadOnlyList<MetadataReference>> aliasReferences)
    {
        // The reference sweep is best-effort: an input file can live anywhere, including
        // shared temp directories whose trees contain paths beyond the OS limit or
        // unreadable subtrees. Unreadable subtrees are skipped and reported; the scan
        // continues with the readable remainder.
        // Never beside the source they were built from (see Dosai.GetSourceMethods), and
        // never one reached through a link out of the scan root: the source pass refuses
        // such an assembly, so the compilation must not take it from here either. The
        // refusal names the tree's own path once per distinct file.
        List<string> CollectBuildOutputs()
        {
            var buildOutputs = new List<string>();
            var rootDirectory = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
            {
                return buildOutputs;
            }

            var reportedOutside = new HashSet<string>(SafeFileRead.PathComparer);
            var outsideRoot = SafeFileRead.OutsideRootMemoFor(rootDirectory);
            foreach (var assemblyPath in SafeFileRead.EnumerateTreeFiles(rootDirectory, "*.dll", diagnostics.Add)
                         .Where(assemblyPath => !PathSegments.IsUnderNodeModules(rootDirectory, assemblyPath))
                         .Where(IsManagedAssembly)
                         .Where(assemblyPath => !TreeFrameworks.IsBuiltFromSource(path, assemblyPath)))
            {
                if (outsideRoot.IsOutside(assemblyPath))
                {
                    if (reportedOutside.Add(assemblyPath))
                    {
                        diagnostics.Add($"Skipping {assemblyPath}: the assembly resolves outside the scan root through a link, so it is neither inspected nor referenced.");
                    }
                    continue;
                }
                buildOutputs.Add(assemblyPath);
            }

            return buildOutputs;
        }

        void AddDiagnostic(string? diagnostic)
        {
            if (diagnostic is not null && !diagnostics.Contains(diagnostic, StringComparer.Ordinal))
            {
                diagnostics.Add(diagnostic);
            }
        }

        // A project whose references carry an extern alias compiles on its own (issue #157): its
        // family's base and offers, the assemblies under its own directory instead of other
        // aliased projects', and its aliases applied by assembly name.
        List<string>? aliasBuildOutputs = null;
        aliasReferences = plan =>
        {
            var family = partition.IsSingleFamily ? null : plan.Family;
            var familyBase = family is null ? FrameworkReferences.ForTree(path) : FrameworkReferences.ForFamily(path, family.Moniker);
            var set = new CompilationReferenceSet(familyBase.References, path) { RestoreOffers = NuGetRestoreCache.GetReferencePaths(path) };
            foreach (var offer in (aliasBuildOutputs ??= CollectBuildOutputs()).Where(offer => (family is null || partition.Offers(family, offer)) && partition.OffersAliasPlan(plan, offer)))
            {
                set.AddBuildOutput(offer);
            }

            var restoreOffers = family is null
                ? NuGetRestoreCache.GetReferencePaths(path)
                : partition.RestoreOffersFor(family, path, set);
            foreach (var offer in restoreOffers.Where(cacheAssembly => !TreeFrameworks.IsBuiltFromSource(path, cacheAssembly)))
            {
                set.AddRestoreCache(offer, NuGetRestoreCache.TryCreateUnpinnedReference);
            }

            purlResolver.RegisterKeptReferences(set, family?.Moniker);
            foreach (var diagnostic in set.Diagnostics())
            {
                AddDiagnostic(diagnostic);
            }

            return set.References(plan.Project.ByAssemblyName);
        };

        if (partition.IsSingleFamily)
        {
            var frameworkReferences = FrameworkReferences.ForTree(path);
            DebugLog.Count($"framework metadata references ({frameworkReferences.Source})", frameworkReferences.References.Count);
            AddDiagnostic(frameworkReferences.Diagnostic);
            var references = new CompilationReferenceSet(frameworkReferences.References, path) { RestoreOffers = NuGetRestoreCache.GetReferencePaths(path) };
            foreach (var offer in CollectBuildOutputs().Where(partition.OffersShared))
            {
                references.AddBuildOutput(offer);
            }

            // Restored-but-unbuilt trees: the NuGet cache carries the same assemblies the compiler
            // would reference (project.assets.json packageFolders + compile entries), unpinned from
            // bytes so the shared packages folder is never locked.
            foreach (var offer in NuGetRestoreCache.GetReferencePaths(path).Where(cacheAssembly => !TreeFrameworks.IsBuiltFromSource(path, cacheAssembly)))
            {
                references.AddRestoreCache(offer, NuGetRestoreCache.TryCreateUnpinnedReference);
            }
            foreach (var diagnostic in NuGetRestoreCache.GetDiagnostics(path))
            {
                AddDiagnostic(diagnostic);
            }

            purlResolver.RegisterKeptReferences([references]);
            foreach (var diagnostic in references.Diagnostics().Append(purlResolver.UnionBindingDiagnostic(references.TreeBindings())).OfType<string>())
            {
                AddDiagnostic(diagnostic);
            }

            return [(new SourceFamilies.FamilyPlan(SourceFamilies.FamilyKind.None, null, [], [], [], []), references.References())];
        }

        // The offers and their diagnostics are computed once; each family's set replays its own projects'.
        var buildOutputsOnce = CollectBuildOutputs();
        foreach (var diagnostic in NuGetRestoreCache.GetDiagnostics(path))
        {
            AddDiagnostic(diagnostic);
        }

        var familySets = new List<(SourceFamilies.FamilyPlan Plan, List<PortableExecutableReference> References)>();
        purlResolver.RegisterFamilyHomes(partition.HomeByFile.Select(home => KeyValuePair.Create(home.Key, home.Value.Moniker)));
        foreach (var plan in partition.Families)
        {
            var familyBase = FrameworkReferences.ForFamily(path, plan.Moniker);
            DebugLog.Count($"framework metadata references ({familyBase.Source}, family {plan.Moniker})", familyBase.References.Count);
            AddDiagnostic(familyBase.Diagnostic);
            var references = new CompilationReferenceSet(familyBase.References, path) { RestoreOffers = NuGetRestoreCache.GetReferencePaths(path) };
            // A family compiles against the output of its own projects only.
            foreach (var offer in buildOutputsOnce.Where(offer => partition.Offers(plan, offer) && partition.OffersShared(offer)))
            {
                references.AddBuildOutput(offer);
            }

            foreach (var offer in partition.RestoreOffersFor(plan, path, references).Where(cacheAssembly => !TreeFrameworks.IsBuiltFromSource(path, cacheAssembly)))
            {
                references.AddRestoreCache(offer, NuGetRestoreCache.TryCreateUnpinnedReference);
            }

            purlResolver.RegisterKeptReferences(references, plan.Moniker);
            foreach (var diagnostic in references.Diagnostics().Append(purlResolver.UnionBindingDiagnostic(references.TreeBindings(), directory => partition.OffersProject(plan, directory))).OfType<string>())
            {
                AddDiagnostic(diagnostic);
            }

            familySets.Add((plan, references.References()));
        }

        return familySets;
    }

    private static bool IsManagedAssembly(string filePath)
    {
        try
        {
            // FileShare.Delete matches the other metadata readers: probing a file must never
            // stop the owning build from replacing or deleting it. The confined open refuses
            // a tree file whose resolved location leaves the tree, and never blocks on a FIFO.
            using var stream = SafeFileRead.OpenRead(filePath);
            using var peReader = new PEReader(stream);
            return peReader is { HasMetadata: true, PEHeaders.CorHeader: not null };
        }
        catch
        {
            return false;
        }
    }

    // Machine-generated code can nest expressions thousands of levels deep; a recursive
    // Roslyn operation walk past that depth terminates the process with an unrecoverable
    // stack overflow. Descendants stop descending past MaxAnalysisDepth, or earlier when the
    // stack runs low, so analysis of pathological members degrades gracefully instead of
    // crashing the whole scan. The walkers run on the DedicatedStack thread, so the budget is a
    // cost bound rather than a stack bound: it has to cover real fluent chains (a registration
    // chain of ~450 calls reported in owasp-dep-scan/dosai#60), whose head - the deepest
    // operation - is usually the call that matters.
    internal abstract class DepthBoundedOperationWalker : OperationWalker
    {
        /// <summary>
        ///     Budget for the text-matching walkers (data flow, crypto), which render each visited
        ///     call's source text: a chain call's text spans the chain before it, so their cost
        ///     grows with depth times chain length.
        /// </summary>
        protected const int DefaultMaxAnalysisDepth = 1024;

        private int _depth;

        protected virtual int MaxAnalysisDepth => DefaultMaxAnalysisDepth;

        protected bool MaxDepthReached => _depth >= MaxAnalysisDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack();

        /// <summary>True once an operation was skipped for depth, so a caller can report the truncation.</summary>
        internal bool DepthBudgetExceeded { get; private set; }

        protected void EnterDepth() => _depth++;

        protected void ExitDepth() => _depth--;

        public override void Visit(IOperation? operation)
        {
            if (operation is null)
            {
                return;
            }

            if (MaxDepthReached)
            {
                DepthBudgetExceeded = true;
                return;
            }

            EnterDepth();
            try
            {
                base.Visit(operation);
            }
            catch (InsufficientExecutionStackException)
            {
                // Roslyn's own walker guard fired a few frames below the check above; drop this
                // subtree and keep walking its siblings.
                DepthBudgetExceeded = true;
            }
            finally
            {
                ExitDepth();
            }
        }
    }

    /// <summary>
    ///     Collects per-method data-flow summaries. Optionally records, for the summary fixpoint, an
    ///     index of callee summary key → enclosing caller methods and each visited method's root
    ///     operation, so subsequent rounds only re-walk callers of summaries that changed.
    /// </summary>
    private sealed partial class DataFlowSummaryCollector(SemanticModel model, string basePath, Dictionary<string, DataFlowMethodSummary> summaries, DataFlowPatternSet patterns, Dictionary<string, HashSet<string>>? callerIndex = null, Dictionary<string, (IOperation Root, SemanticModel Model)>? methodRoots = null, DataFlowMemberFacts? memberFacts = null) : DepthBoundedOperationWalker
    {
        // A local function is a root of its own (SelectDataFlowRoots); the walk of the
        // declaration that encloses it, or of top-level statements, must not enter it a second
        // time, or its slices and nodes would be reported twice.
        private ILocalFunctionOperation? _rootLocalFunction;

        // Precomputed once, against per-invocation Where enumerations (the data-flow
        // performance note routes repeated lookups through subsets): the sinks a bound call's
        // text may be judged by, the sources a resolved symbol may be judged by, and the
        // receiver-name fallbacks the receiver rule gates (issue #165). The graph walk holds
        // the same subsets in its DataFlowPatternIndex.
        private readonly DataFlowPattern[] _boundOnlySinks = patterns.Sinks.Where(pattern => !pattern.UnboundOnly).ToArray();
        private readonly DataFlowPattern[] _sourceSymbols = patterns.Sources.Where(pattern => !pattern.ReceiverNameOnly).ToArray();
        private readonly DataFlowPattern[] _sourceReceiverNames = patterns.Sources.Where(pattern => pattern.ReceiverNameOnly).ToArray();

        public void VisitRoot(IOperation operation)
        {
            if (operation is ILocalFunctionOperation localFunction)
            {
                _rootLocalFunction = localFunction;
            }

            Visit(operation);
        }

        public override void VisitLocalFunction(ILocalFunctionOperation operation)
        {
            if (ReferenceEquals(operation, _rootLocalFunction))
            {
                base.VisitLocalFunction(operation);
            }
        }

        private IMethodSymbol? _currentMethod;

        private BodyValues _values = new();

        /// <summary>The parameters, source categories and receiver members a value derives from.</summary>
        private sealed class Derivation
        {
            public HashSet<int> Parameters { get; } = [];
            public HashSet<string> Sources { get; } = new(StringComparer.Ordinal);
            public HashSet<string> Members { get; } = new(StringComparer.Ordinal);

            /// <summary>
            ///     Those of <see cref="Sources" /> that the value may still hold: no sanitizer cleans them, and
            ///     they do more than decide which value it is.
            /// </summary>
            public HashSet<string> SourcesLeft { get; } = new(StringComparer.Ordinal);

            /// <summary>
            ///     The lowest confidence of the source patterns behind <see cref="Sources" />, so a
            ///     returned value or out parameter seeded from a Low-confidence match keeps that
            ///     confidence where the categories travel (issue #167).
            /// </summary>
            public string SourceConfidence { get; set; } = "Medium";

            public void AddSources(ICollection<string> categories, string confidence)
            {
                if (categories.Count == 0)
                {
                    return;
                }

                Sources.UnionWith(categories);
                SourcesLeft.UnionWith(categories);
                SourceConfidence = TransparencyBuilder.LowerConfidence(SourceConfidence, confidence);
            }

            /// <summary>Adds what another value derives from; whether that was new.</summary>
            public bool UnionWith(Derivation other)
            {
                var before = Count;
                Parameters.UnionWith(other.Parameters);
                Sources.UnionWith(other.Sources);
                SourcesLeft.UnionWith(other.SourcesLeft);
                Members.UnionWith(other.Members);
                SourceConfidence = TransparencyBuilder.LowerConfidence(SourceConfidence, other.SourceConfidence);
                return Count > before;
            }

            private int Count => Parameters.Count + Sources.Count + SourcesLeft.Count + Members.Count;
        }

        public override void VisitMethodBodyOperation(IMethodBodyOperation operation)
        {
            var previousValues = _values;
            _values = new BodyValues();
            var previousMethod = _currentMethod;
            // The method-body operation's syntax is the whole declaration, whose span start sits
            // before the method name, GetEnclosingSymbol there returns the CONTAINING TYPE. Start
            // from the body/expression span instead, which is unambiguously inside the method.
            var innerSpanStart = operation.BlockBody?.Syntax.SpanStart ?? operation.ExpressionBody?.Syntax.SpanStart ?? operation.Syntax.SpanStart;
            _currentMethod = model.GetEnclosingSymbol(innerSpanStart) as IMethodSymbol
                             ?? model.GetEnclosingSymbol(operation.Syntax.FullSpan.End - 1) as IMethodSymbol;
            if (_currentMethod is not null && methodRoots is not null)
            {
                methodRoots.TryAdd(DescribeSymbol(_currentMethod), (operation, model));
            }
            WalkUntilSettled(operation, () => base.VisitMethodBodyOperation(operation));
            _currentMethod = previousMethod;
            _values = previousValues;
        }

        public override void VisitBlock(IBlockOperation operation)
        {
            var previousMethod = _currentMethod;
            if (_currentMethod is null)
            {
                _currentMethod = MethodOfBlock(model, operation);
            }

            // The fixpoint re-walks a caller only through its registered root; a root that is
            // not a method-body operation (an arrow body walked through VisitPinnedRoot)
            // resolves its method here, so those summaries can grow in later rounds too.
            // A block lambda inside a member initializer runs under the owner constructor's
            // method id but is not that constructor's body: the constructor registers itself.
            if (_currentMethod is not null && methodRoots is not null && _initializerDepth == 0)
            {
                methodRoots.TryAdd(DescribeSymbol(_currentMethod), (operation, model));
            }

            if (previousMethod is null)
            {
                WalkUntilSettled(operation, () => base.VisitBlock(operation));
            }
            else
            {
                base.VisitBlock(operation);
            }

            _currentMethod = previousMethod;
        }

        /// <summary>
        ///     Walks a member initializer pinned to the first constructor that runs it (issue
        ///     #131) and records the assignment as member facts with the initializer's origin,
        ///     so a read in another method mints its source where the initializer sits - the
        ///     same line the IL pass places the flow on.
        /// </summary>
        public void VisitMemberInitializer(Microsoft.CodeAnalysis.CSharp.Syntax.EqualsValueClauseSyntax initializer)
        {
            if (OperationDepthGuard.GetOperation(model, initializer) is not { } operation)
            {
                return;
            }

            var member = model.GetEnclosingSymbol(initializer.SpanStart);
            if (member is not (IFieldSymbol or IPropertySymbol or IEventSymbol))
            {
                return;
            }

            var previousMethod = _currentMethod;
            var previousValues = _values;
            _values = new BodyValues();
            var owners = Depscan.Dosai.InitializerOwnerConstructors(member);
            // No owner (a struct without a declared constructor): the walk still derives the
            // assignment, but no method summary can hold it, so nothing is recorded.
            _currentMethod = owners.Count > 0 ? owners[0] : null;
            _initializerDepth++;
            try
            {
                Visit(operation);
                if (_currentMethod is not null)
                {
                    var memberKey = member.IsStatic ? GlobalMemberPrefix + MemberName(member) : MemberName(member);
                    RecordMemberWrite(memberKey, operation);
                    // The origin is where a source was assigned: an initializer that derives no
                    // source of its own (a constant) is not one, whatever other writers of the
                    // member assign elsewhere.
                    if (memberFacts is not null && Derive(operation).Sources.Count > 0 && memberFacts.SourceCategories.TryGetValue(memberKey, out var categories) && categories.Count > 0)
                    {
                        var origin = initializer.Value.GetLocation().GetLineSpan().StartLinePosition;
                        memberFacts.Origins.TryAdd(memberKey, (initializer.SyntaxTree.FilePath, origin.Line + 1, initializer.Value, _currentMethod));
                    }
                }
            }
            finally
            {
                _initializerDepth--;
                _currentMethod = previousMethod;
                _values = previousValues;
            }
        }

        private int _initializerDepth;

        /// <summary>Walks a root whose enclosing symbol is the method it belongs to: a property or indexer arrow body (its getter), a primary constructor's base arguments.</summary>
        public void VisitPinnedRoot(SyntaxNode root)
        {
            if (OperationDepthGuard.GetOperation(model, root) is not { } operation)
            {
                return;
            }

            var previousMethod = _currentMethod;
            var previousValues = _values;
            _values = new BodyValues();
            _currentMethod = model.GetEnclosingSymbol(root.SpanStart) as IMethodSymbol;
            if (_currentMethod is not null && methodRoots is not null)
            {
                methodRoots.TryAdd(DescribeSymbol(_currentMethod), (operation, model));
            }

            try
            {
                Visit(operation);
            }
            finally
            {
                _currentMethod = previousMethod;
                _values = previousValues;
            }
        }

        /// <summary>
        ///     Summarizes top-level statements under the compiler-synthesized `<Main>$`. Each
        ///     statement is a standalone operation with no enclosing method-body operation, so the
        ///     usual current-method resolution never fires; pin it once from the first statement.
        /// </summary>
        public void VisitGlobalStatements(IEnumerable<Microsoft.CodeAnalysis.CSharp.Syntax.StatementSyntax> statements)
        {
            var statementList = statements.ToList();
            if (statementList.Count == 0 || model.GetEnclosingSymbol(statementList[0].SpanStart) is not IMethodSymbol topLevelMain)
            {
                return;
            }

            var previousMethod = _currentMethod;
            _currentMethod = topLevelMain;
            try
            {
                foreach (var statement in statementList)
                {
                    if (OperationDepthGuard.GetOperation(model, statement) is not { } operation)
                    {
                        continue;
                    }

                    // `<Main>$` is nobody's callee, so fixpoint rounds never need to re-walk it;
                    // the root is registered anyway when present so the invariant "visited methods
                    // have roots" holds for every summary key.
                    if (methodRoots is not null)
                    {
                        methodRoots.TryAdd(DescribeSymbol(topLevelMain), (operation, model));
                    }

                    Visit(operation);
                }
            }
            finally
            {
                _currentMethod = previousMethod;
            }
        }

        public override void VisitReturn(IReturnOperation operation)
        {
            if (_currentMethod is not null && operation.ReturnedValue is not null)
            {
                var derivation = Derive(operation.ReturnedValue);
                var summary = GetSummary(_currentMethod);
                foreach (var parameterIndex in derivation.Parameters)
                {
                    AddUnique(summary.ReturnParameterIndexes, parameterIndex);
                }

                AddAll(summary.ReturnMembers, derivation.Members);
                // A bool carries a decision about the source, not the source (the walker's rule).
                if (_currentMethod.ReturnType.SpecialType != SpecialType.System_Boolean)
                {
                    AddAll(summary.ReturnSourceCategories, derivation.Sources);
                    if (derivation.Sources.Count > 0)
                    {
                        summary.ReturnSourceConfidence = TransparencyBuilder.LowerConfidence(summary.ReturnSourceConfidence, derivation.SourceConfidence);
                    }
                }
            }
            base.VisitReturn(operation);
        }

        public override void VisitVariableDeclarator(IVariableDeclaratorOperation operation)
        {
            if (operation.GetVariableInitializer()?.Value is { } initializer)
            {
                DeriveLocal(operation.Symbol, Derive(initializer));
            }

            base.VisitVariableDeclarator(operation);
        }

        public override void VisitCompoundAssignment(ICompoundAssignmentOperation operation)
        {
            RecordWrite(operation.Target, operation.Value);
            RecordOutWrite(operation.Target, operation.Value);
            base.VisitCompoundAssignment(operation);
        }

        public override void VisitCoalesceAssignment(ICoalesceAssignmentOperation operation)
        {
            RecordWrite(operation.Target, operation.Value);
            RecordOutWrite(operation.Target, operation.Value);
            base.VisitCoalesceAssignment(operation);
        }

        public override void VisitDeconstructionAssignment(IDeconstructionAssignmentOperation operation)
        {
            // Every target may take any element: flow-insensitive, like the values of the body.
            foreach (var target in DeconstructionTargets(operation.Target))
            {
                RecordWrite(target, operation.Value);
                RecordOutWrite(target, operation.Value);
            }

            base.VisitDeconstructionAssignment(operation);
        }

        public override void VisitForEachLoop(IForEachLoopOperation operation)
        {
            var derivation = Derive(operation.Collection);
            foreach (var local in DeclaredOrReferencedLocals(operation.LoopControlVariable))
            {
                DeriveLocal(local, derivation);
            }

            base.VisitForEachLoop(operation);
        }

        public override void VisitIsPattern(IIsPatternOperation operation)
        {
            DerivePatternLocals(operation.Value, [operation.Pattern]);
            base.VisitIsPattern(operation);
        }

        public override void VisitSwitch(ISwitchOperation operation)
        {
            DerivePatternLocals(operation.Value, operation.Cases.SelectMany(@case => @case.Clauses.OfType<IPatternCaseClauseOperation>()).Select(clause => clause.Pattern));
            base.VisitSwitch(operation);
        }

        public override void VisitSwitchExpression(ISwitchExpressionOperation operation)
        {
            DerivePatternLocals(operation.Value, operation.Arms.Select(arm => arm.Pattern));
            base.VisitSwitchExpression(operation);
        }

        private void DerivePatternLocals(IOperation operand, IEnumerable<IOperation?> patterns)
        {
            var derivation = Derive(operand);
            foreach (var local in patterns.SelectMany(PatternDeclaredSymbols))
            {
                DeriveLocal(local, derivation);
            }
        }

        private void DeriveLocal(ISymbol local, Derivation derivation) => _values.AddLocal(local, derivation);

        /// <summary>The locals a deconstruction target or loop variable declares or names, through nested tuples.</summary>
        private static IEnumerable<ILocalSymbol> DeclaredOrReferencedLocals(IOperation? operation)
        {
            switch (operation is null ? null : Strip(operation))
            {
                case ILocalReferenceOperation local:
                    yield return local.Local;
                    break;
                case IVariableDeclaratorOperation declarator:
                    yield return declarator.Symbol;
                    break;
                case IDeclarationExpressionOperation declaration:
                    foreach (var nested in DeclaredOrReferencedLocals(declaration.Expression)) yield return nested;
                    break;
                case ITupleOperation tuple:
                    foreach (var nested in tuple.Elements.SelectMany(DeclaredOrReferencedLocals)) yield return nested;
                    break;
                case IVariableDeclarationOperation declarationOperation:
                    foreach (var declarator in declarationOperation.Declarators) yield return declarator.Symbol;
                    break;
                case IVariableDeclarationGroupOperation group:
                    foreach (var declarator in group.Declarations.SelectMany(declaration => declaration.Declarators)) yield return declarator.Symbol;
                    break;
            }
        }

        /// <summary>
        ///     What a value is computed from: parameters of the current method, sources, and
        ///     receiver members, followed through the locals map, through calls to summarized
        ///     methods that return a source or a receiver member, and through member reads that
        ///     another method assigned from a source. Like the parameter search it replaces, any
        ///     operand counts: a summary over-approximates rather than miss a flow.
        /// </summary>
        private Derivation Derive(IOperation? operation)
        {
            var result = new Derivation();
            if (operation is null || _currentMethod is null)
            {
                return result;
            }

            var notLeft = new Derivation();
            var writesAVariable = new Lazy<bool>(() => WritesAVariable(operation));
            var pending = new Stack<(IOperation Operation, bool IsLeft)>();
            pending.Push((operation, true));
            while (pending.TryPop(out var next))
            {
                var current = Strip(next.Operation);
                if (IsCompileTimeOnly(current))
                {
                    continue;
                }

                var isLeft = next.IsLeft && !IsSanitizerCall(current) &&
                    (current.Type?.SpecialType != SpecialType.System_Boolean || writesAVariable.Value);
                var derivation = isLeft ? result : notLeft;
                switch (current)
                {
                    case IParameterReferenceOperation parameterReference:
                        var index = ParameterIndex(_currentMethod, parameterReference.Parameter);
                        // What the method wrote into the parameter, beside or instead of what came in.
                        if (_values.TryReadLocal(parameterReference.Parameter, out var writtenValue))
                        {
                            derivation.UnionWith(writtenValue);
                        }

                        if (index >= 0)
                        {
                            if (!Overwrites.IsOverwritten(parameterReference))
                            {
                                derivation.Parameters.Add(index);
                            }
                        }
                        else if (ReceiverMemberKey(current, _currentMethod) is { } capturedKey)
                        {
                            derivation.Members.Add(capturedKey);
                        }

                        break;
                    case ILocalReferenceOperation localReference when _values.TryReadLocal(localReference.Local, out var localDerivation):
                        derivation.UnionWith(localDerivation);
                        break;
                    case IFieldReferenceOperation or IPropertyReferenceOperation when ReceiverMemberKey(current, _currentMethod) is { } memberKey:
                        derivation.Members.Add(memberKey);
                        if (_values.TryReadMember(memberKey, out var storedParameters))
                        {
                            derivation.Parameters.UnionWith(storedParameters);
                        }

                        memberFacts?.AddReader(memberKey, DescribeSymbol(_currentMethod));
                        if (memberFacts is not null && memberFacts.SourceCategories.TryGetValue(memberKey, out var memberSources))
                        {
                            derivation.AddSources(memberSources,
                                memberFacts.SourceConfidence.GetValueOrDefault(memberKey, "Medium"));
                        }

                        if (current is IPropertyReferenceOperation { Property.GetMethod: { } getter } && TryGetCalleeSummary(getter, out var getterSummary))
                        {
                            derivation.Members.UnionWith(getterSummary.ReturnMembers);
                            derivation.AddSources(getterSummary.ReturnSourceCategories,
                                getterSummary.ReturnSourceConfidence);
                        }

                        break;
                    case IInvocationOperation invocation when TryGetCalleeSummary(invocation.TargetMethod, out var calleeSummary):
                        derivation.AddSources(calleeSummary.ReturnSourceCategories,
                            calleeSummary.ReturnSourceConfidence);
                        if (IsOwnReceiver(invocation.Instance))
                        {
                            derivation.Members.UnionWith(calleeSummary.ReturnMembers);
                        }

                        break;
                }

                foreach (var pattern in MatchSourceExpression(current).Where(pattern => pattern.Kind is not (DataFlowPatternKind.Parameter or DataFlowPatternKind.Attribute) && !string.IsNullOrWhiteSpace(pattern.Category)))
                {
                    derivation.AddSources([pattern.Category!], pattern.Confidence);
                }

                var lookedAt = current is ISwitchExpressionOperation choice && !writesAVariable.Value
                    ? choice.Value
                    : null;
                var children = current.ChildOperations.ToList();
                for (var i = children.Count - 1; i >= 0; i--)
                {
                    pending.Push((children[i], isLeft && !ReferenceEquals(children[i], lookedAt)));
                }
            }

            notLeft.SourcesLeft.Clear();
            result.UnionWith(notLeft);
            return result;
        }

        private bool TryGetCalleeSummary(IMethodSymbol method, out DataFlowMethodSummary summary) =>
            summaries.TryGetValue(DescribeSymbol(StaticForm(method)), out summary!) ||
            summaries.TryGetValue(DescribeSymbol(StaticForm(method).OriginalDefinition), out summary!);

        /// <summary>
        ///     Records what an assignment writes: a local takes the value's derivation, and a
        ///     receiver member (<c>this.field</c>, a static, an auto property) records which
        ///     parameters are stored into it and which sources it is assigned from.
        /// </summary>
        private void RecordWrite(IOperation target, IOperation value)
        {
            if (_currentMethod is null)
            {
                return;
            }

            var stripped = Strip(target);
            if (stripped is ILocalReferenceOperation local)
            {
                DeriveLocal(local.Local, Derive(value));
                return;
            }

            if (stripped is IParameterReferenceOperation parameter)
            {
                DeriveLocal(parameter.Parameter, Derive(value));
                return;
            }

            if (stripped is IDeclarationExpressionOperation or ITupleOperation)
            {
                var derivation = Derive(value);
                foreach (var tupleLocal in DeclaredOrReferencedLocals(stripped))
                {
                    DeriveLocal(tupleLocal, derivation);
                }

                return;
            }

            if (ReceiverMemberKey(stripped, _currentMethod) is not { } memberKey)
            {
                return;
            }

            RecordMemberWrite(memberKey, value);
        }

        /// <summary>
        ///     Records a member assignment into the current method's summary and the shared
        ///     member facts: which parameters are stored into the member and which source
        ///     categories it is assigned from. The initializer path (issue #131) records the
        ///     same write with the initializer's value.
        /// </summary>
        private void RecordMemberWrite(string memberKey, IOperation value)
        {
            if (_currentMethod is null)
            {
                return;
            }

            var written = Derive(value);
            if (written.Parameters.Count == 0 && written.Sources.Count == 0)
            {
                // Nothing to record: an initializer of constants must not leave an empty
                // .ctor/.cctor summary behind.
                return;
            }

            _values.AddMember(memberKey, written.Parameters);
            var summary = GetSummary(_currentMethod);
            foreach (var parameterIndex in written.Parameters)
            {
                var members = summary.MemberWrites.TryGetValue(parameterIndex, out var existing) ? existing : summary.MemberWrites[parameterIndex] = [];
                AddAll(members, [memberKey]);
            }

            if (written.Sources.Count > 0)
            {
                var categories = summary.MemberSources.TryGetValue(memberKey, out var existingCategories) ? existingCategories : summary.MemberSources[memberKey] = [];
                AddAll(categories, written.Sources);
                memberFacts?.AddSources(memberKey, written.Sources, written.SourceConfidence);
            }
        }

        private static void AddAll(List<string> target, IEnumerable<string> values)
        {
            foreach (var value in values)
            {
                if (!target.Contains(value, StringComparer.Ordinal))
                {
                    target.Add(value);
                }
            }
        }

        public override void VisitInvocation(IInvocationOperation operation)
        {
            var (target, arguments) = DeclaredCall(operation);
            var receiver = target.IsStatic || TakesExtensionReceiver(target) ? null : operation.Instance;
            RecordSinkSummary(operation, target, arguments.Select(argument => (argument.Value, argument.Parameter)),
                receiver);
            HandOverCallDerivation(operation, operation.TargetMethod, operation.Arguments, operation.Instance);
            PropagateCalleeSummary(target, arguments, IsOwnReceiver(receiver));
            RecordByReferenceWrites(operation, target, arguments, receiver);
            IndexCaller(target);
            base.VisitInvocation(operation);
        }

        // A call that does not bind reaches the sinks the graph walk gives it: those of the
        // candidates Roslyn names, by their qualified names, and only without any candidate the
        // ones its text names.
        public override void VisitInvalid(IInvalidOperation operation)
        {
            HandOverUnboundCallDerivation(operation);
            var enclosingTextSinks = _enclosingTextSinks;
            if (!RecordCandidateSummary(operation, lateBound: false))
            {
                RecordTextSinkSummary(operation);
            }

            base.VisitInvalid(operation);
            _enclosingTextSinks = enclosingTextSinks;
        }

        // The patterns the calls around the current one matched by text. A derivation covers
        // every operand below it, so what a call reaches through one of these is recorded
        // already, and a chain of such calls is derived once and not once for each link.
        private ImmutableHashSet<DataFlowPattern> _enclosingTextSinks = [];

        public override void VisitDynamicInvocation(IDynamicInvocationOperation operation)
        {
            HandOverUnboundCallDerivation(operation);
            RecordCandidateSummary(operation, lateBound: true);
            base.VisitDynamicInvocation(operation);
        }

        public override void VisitDynamicObjectCreation(IDynamicObjectCreationOperation operation)
        {
            HandOverUnboundCallDerivation(operation);
            RecordCandidateSummary(operation, lateBound: true);
            base.VisitDynamicObjectCreation(operation);
        }

        private readonly UnboundCallMemo _unboundCallMemo = new();
        private Func<IMethodSymbol, bool>? _inCallerProject;

        /// <summary>Records what the candidates of an unbound call do with its arguments; whether Roslyn named any.</summary>
        private bool RecordCandidateSummary(IOperation operation, bool lateBound)
        {
            if (!UnboundCalls.IsCallShape(operation.Syntax))
            {
                return false;
            }

            _inCallerProject ??= UnboundCalls.CallerProjectFilter(basePath, operation.Syntax.SyntaxTree.FilePath);
            var call = UnboundCalls.Classify(model, operation.Syntax, Dosai.FormatMethodSignature, lateBound, _unboundCallMemo, _inCallerProject);
            if (call.Kind != UnboundCallKind.Candidates)
            {
                return call.Candidates.Count > 0;
            }

            foreach (var candidate in call.Narrowed)
            {
                var target = StaticForm(candidate);
                var arguments = CandidateArguments(operation, call, candidate);
                var receiver = candidate.ReducedFrom is null && !TakesExtensionReceiver(candidate)
                    ? CandidateReceiver(operation)
                    : null;
                RecordSinkSummary(MatchSymbol(target, operation.Syntax, patterns.Sinks).ToList(), arguments.Select(argument => (argument.Value, argument.Parameter)).ToList(), receiver);
                PropagateCalleeSummary(target, arguments, IsOwnReceiver(receiver));
                IndexCaller(target);
            }

            return true;
        }

        private void RecordTextSinkSummary(IInvalidOperation operation)
        {
            if (_currentMethod is null)
            {
                return;
            }

            var sinkPatterns = MatchCode(BoundedSinkText(operation.Syntax, SafeSyntaxText.Text), patterns.Sinks).Where(pattern => !_enclosingTextSinks.Contains(pattern)).ToList();
            if (sinkPatterns.Count == 0)
            {
                return;
            }

            _enclosingTextSinks = _enclosingTextSinks.Union(sinkPatterns);
            var summary = GetSummary(_currentMethod);
            foreach (var child in operation.ChildOperations)
            {
                RecordSinkValue(summary, sinkPatterns, Derive(child));
            }
        }

        /// <summary>Records that the enclosing method invokes <paramref name="targetMethod"/>, keyed by the summary keys PropagateCalleeSummary consults.</summary>
        private void IndexCaller(IMethodSymbol? targetMethod)
        {
            if (_currentMethod is null || targetMethod is null || callerIndex is null)
            {
                return;
            }

            var callerKey = DescribeSymbol(_currentMethod);
            if (callerIndex.TryGetValue(DescribeSymbol(targetMethod), out var callers))
            {
                callers.Add(callerKey);
            }
            else
            {
                callerIndex[DescribeSymbol(targetMethod)] = [callerKey];
            }

            var originalKey = DescribeSymbol(targetMethod.OriginalDefinition);
            if (originalKey != DescribeSymbol(targetMethod))
            {
                if (callerIndex.TryGetValue(originalKey, out var originalCallers))
                {
                    originalCallers.Add(callerKey);
                }
                else
                {
                    callerIndex[originalKey] = [callerKey];
                }
            }
        }

        public override void VisitObjectCreation(IObjectCreationOperation operation)
        {
            RecordSinkSummary(operation, operation.Constructor, operation.Arguments, null);
            HandOverCallDerivation(operation, operation.Constructor, operation.Arguments, null);
            PropagateCalleeSummary(operation.Constructor, BoundArguments(operation.Arguments), onOwnReceiver: false);
            IndexCaller(operation.Constructor);
            base.VisitObjectCreation(operation);
        }

        public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
        {
            RecordWrite(operation.Target, operation.Value);
            if (Strip(operation.Target) is IPropertyReferenceOperation { Property.SetMethod: { } setter } property)
            {
                // `cmd.CommandText = q` runs the setter: a sink like any other call.
                RecordSinkSummary(operation, setter, [(operation.Value, setter.Parameters.LastOrDefault())], property.Instance);
            }

            RecordOutWrite(operation.Target, operation.Value);
            base.VisitSimpleAssignment(operation);
        }

        /// <summary>
        ///     An assignment to an <c>out</c>/<c>ref</c> parameter is the write-back contract:
        ///     record the parameter index, and when the assigned value is itself a source-shaped
        ///     expression (a pattern-matched field/property/method/type), remember the categories
        ///     under that index so call sites can mint that source for the caller's out local.
        ///     By-value parameters are skipped: `void F(string s) { s = Secret; }` writes nothing
        ///     the caller can observe, and recording it would let an unrelated out parameter of the
        ///     same method inherit the category and mint a finding that cannot happen at runtime.
        /// </summary>
        private void RecordOutWrite(IOperation target, IOperation value)
        {
            if (_currentMethod is null ||
                Strip(target) is not IParameterReferenceOperation { Parameter: var parameter } ||
                parameter.RefKind is not (RefKind.Out or RefKind.Ref))
            {
                return;
            }

            var parameterIndex = ParameterIndex(_currentMethod, parameter);
            if (parameterIndex >= 0)
            {
                var summary = GetSummary(_currentMethod);
                AddUnique(summary.OutParameterIndexes, parameterIndex);
                RecordOutSources(summary, parameterIndex, value);
                AddOutInputs(summary, parameterIndex, Derive(value).Parameters);
            }
        }

        public override void VisitNameOf(INameOfOperation operation)
        {
            // The operand names a symbol; nothing reads it.
        }

        private IEnumerable<DataFlowPattern> MatchSourceExpression(IOperation value)
        {
            if (IsCompileTimeOnly(Strip(value)))
            {
                yield break;
            }

            if (ForwardedHeaders.MatchSource(value) is { } forwardedHeaderPattern)
            {
                yield return forwardedHeaderPattern;
            }

            // The receiver rule the graph walk's matcher applies (issue #165), so a summary
            // carries across a method boundary the same source a direct read would: the
            // receiver-name fallback judges only a member read whose receiver is a field or
            // binds nothing, it is held back until the resolved symbol and the type have had
            // their say, and a binding of its category supersedes it.
            List<DataFlowPattern>? nameFallbacks = null;
            if (_sourceReceiverNames.Length > 0 && ReceiverIsFieldOrUnbound(value))
            {
                var expressionText = value.Syntax.ToString();
                foreach (var pattern in _sourceReceiverNames)
                {
                    if (PatternMatches(expressionText, pattern))
                    {
                        (nameFallbacks ??= []).Add(pattern);
                    }
                }
            }

            if (GetReferencedSymbol(value) is { } symbol)
            {
                foreach (var pattern in MatchSymbol(symbol, value.Syntax, _sourceSymbols))
                {
                    if (ExcludesReceiver(pattern, value))
                    {
                        continue;
                    }

                    nameFallbacks?.RemoveAll(fallback => fallback.Category == pattern.Category);
                    yield return pattern;
                }
            }

            var typeName = Normalize(value.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty);
            foreach (var pattern in patterns.Sources.Where(pattern => pattern.Kind == DataFlowPatternKind.Type && PatternMatches(typeName, pattern)))
            {
                nameFallbacks?.RemoveAll(fallback => fallback.Category == pattern.Category);
                yield return pattern;
            }

            if (nameFallbacks is not null)
            {
                foreach (var pattern in nameFallbacks)
                {
                    yield return pattern;
                }
            }
        }

        private static ISymbol? GetReferencedSymbol(IOperation operation) => operation switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            IFieldReferenceOperation field => field.Field,
            IPropertyReferenceOperation property => property.Property,
            IInvocationOperation invocation => invocation.TargetMethod,
            _ => null
        };

        /// <summary>
        ///     Absorb the callee's summary into the caller's summary. A wrapper calling another
        ///     wrapper that reaches a sink inherits the sink parameter indexes; a wrapper returning the
        ///     callee's tainted return inherits the return parameter indexes. Combined with the fixpoint
        ///     loop this attributes multi-hop chains to the outermost method. Callees without summaries
        ///     (recursion, metadata-only) simply contribute nothing, so cycles converge via the cap.
        /// </summary>
        private void PropagateCalleeSummary(IMethodSymbol? targetMethod, IReadOnlyList<CallArgument> arguments, bool onOwnReceiver)
        {
            if (_currentMethod is null || targetMethod is null)
            {
                return;
            }

            if (!summaries.TryGetValue(DescribeSymbol(targetMethod), out var calleeSummary) &&
                !summaries.TryGetValue(DescribeSymbol(targetMethod.OriginalDefinition), out calleeSummary))
            {
                return;
            }

            var callerSummary = GetSummary(_currentMethod);
            if (onOwnReceiver)
            {
                // `this.Go()` from another method: the callee's receiver facts are the caller's.
                AddAll(callerSummary.ReceiverSinkMembers, calleeSummary.ReceiverSinkMembers);
            }

            RecordSinkMembers(callerSummary, calleeSummary, onOwnReceiver);
            foreach (var argument in arguments)
            {
                var parameterIndex = argument.Index;
                var derivation = Derive(argument.Value);
                RecordCalleeMemberWrites(calleeSummary, parameterIndex, derivation, onOwnReceiver);
                if (calleeSummary.SinkParameterIndexes.Contains(parameterIndex))
                {
                    AddAll(callerSummary.ReceiverSinkMembers, derivation.Members);
                }

                if (onOwnReceiver && calleeSummary.MemberWrites.TryGetValue(parameterIndex, out var calleeMembers))
                {
                    foreach (var callerParameter in derivation.Parameters)
                    {
                        var members = callerSummary.MemberWrites.TryGetValue(callerParameter, out var existing) ? existing : callerSummary.MemberWrites[callerParameter] = [];
                        AddAll(members, calleeMembers);
                    }
                }

                var indexes = derivation.Parameters.ToList();
                if (indexes.Count == 0)
                {
                    continue;
                }

                if (calleeSummary.SinkParameterIndexes.Contains(parameterIndex))
                {
                    foreach (var callerIndex in indexes)
                    {
                        AddUnique(callerSummary.SinkParameterIndexes, callerIndex);
                    }

                    foreach (var category in calleeSummary.SinkCategories.Where(category => !string.IsNullOrWhiteSpace(category)))
                    {
                        if (!callerSummary.SinkCategories.Contains(category!, StringComparer.Ordinal))
                        {
                            callerSummary.SinkCategories.Add(category!);
                        }
                    }
                }

                if (calleeSummary.MemoryDestinationParameterIndexes.Contains(parameterIndex))
                {
                    // The argument this method forwards into the callee's copy destination
                    // slot is its own destination, whatever the sink argument is.
                    foreach (var callerIndex in indexes)
                    {
                        AddUnique(callerSummary.MemoryDestinationParameterIndexes, callerIndex);
                    }
                }

                if (calleeSummary.ReturnParameterIndexes.Contains(parameterIndex))
                {
                    foreach (var callerIndex in indexes)
                    {
                        AddUnique(callerSummary.ReturnParameterIndexes, callerIndex);
                    }
                }
            }

            foreach (var taintKind in calleeSummary.TaintKinds.Where(taintKind => !callerSummary.TaintKinds.Contains(taintKind, StringComparer.Ordinal)))
            {
                callerSummary.TaintKinds.Add(taintKind);
            }
        }

        private void RecordSinkSummary(IOperation operation, IMethodSymbol? targetMethod, IEnumerable<IArgumentOperation> arguments, IOperation? instance) =>
            RecordSinkSummary(operation, targetMethod, arguments.Select(argument => (argument.Value, argument.Parameter)), instance);

        private void RecordSinkSummary(IOperation operation, IMethodSymbol? targetMethod, IEnumerable<(IOperation Value, IParameterSymbol? Parameter)> arguments, IOperation? instance)
        {
            if (_currentMethod is null || targetMethod is null)
            {
                return;
            }

            // The text fallback of an unbound-only pattern judges only a call that binds nothing,
            // where no declaring type exists to resolve it on (issue #163).
            IEnumerable<DataFlowPattern> sinkCode = BindsNothing(targetMethod)
                ? patterns.Sinks
                : _boundOnlySinks;
            RecordSinkSummary(MatchSymbol(targetMethod, operation.Syntax, patterns.Sinks).Concat(MatchCode(SafeSyntaxText.Text(operation.Syntax), sinkCode)).ToList(), arguments.ToList(), instance);
        }

        private void RecordSinkSummary(List<DataFlowPattern> allSinkPatterns, List<(IOperation Value, IParameterSymbol? Parameter)> arguments, IOperation? instance)
        {
            var sinkPatterns = ExcludeInMemoryCopySinks(allSinkPatterns, CopyDestinationType(arguments));
            if (_currentMethod is null || allSinkPatterns.Count == 0)
            {
                return;
            }

            var summary = GetSummary(_currentMethod);
            if (allSinkPatterns.Any(pattern => pattern.SkipInMemoryDestination))
            {
                // The wrapper forwards one of its parameters as the copy destination: a
                // caller passing a MemoryStream there writes no file, which only the call
                // site can judge — record the destination indexes beside the sink indexes.
                foreach (var (value, parameter) in arguments)
                {
                    if (IsCopyDestination(parameter?.Name))
                    {
                        foreach (var destinationIndex in Derive(value).Parameters)
                        {
                            AddUnique(summary.MemoryDestinationParameterIndexes, destinationIndex);
                        }
                    }
                }
            }

            if (sinkPatterns.Count == 0)
            {
                return;
            }
            // A receiver member reaching the sink, as an argument or as the sink's own receiver
            // (`_command.ExecuteReader()`), makes calls on a receiver holding taint there a flow.
            if (IsSinkArgument(sinkPatterns, null))
            {
                AddAll(summary.ReceiverSinkMembers, Derive(instance).Members);
            }

            foreach (var argument in arguments.Where(argument => IsSinkArgument(sinkPatterns, argument.Parameter)))
            {
                RecordSinkValue(summary, sinkPatterns, Derive(argument.Value));
            }
        }

        /// <summary>Records that what <paramref name="derivation" /> came from reaches a sink of <paramref name="sinkPatterns" />.</summary>
        private static void RecordSinkValue(DataFlowMethodSummary summary, List<DataFlowPattern> sinkPatterns, Derivation derivation)
        {
            AddAll(summary.ReceiverSinkMembers, derivation.Members);
            foreach (var parameterIndex in derivation.Parameters)
            {
                AddUnique(summary.SinkParameterIndexes, parameterIndex);
                foreach (var category in sinkPatterns.Select(pattern => pattern.Category).Where(category => !string.IsNullOrWhiteSpace(category)).Distinct(StringComparer.Ordinal))
                {
                    if (!summary.SinkCategories.Contains(category!, StringComparer.Ordinal))
                    {
                        summary.SinkCategories.Add(category!);
                    }
                }

                // Surface the taint kinds the sink patterns stamp so multi-hop flows keep
                // their category payload (e.g. secret/crypto-key surviving wrapper chains);
                // kinds default to the sink category like the walker's seed logic.
                foreach (var taintKind in sinkPatterns
                             .SelectMany(pattern => pattern.TaintKinds.Count > 0 ? pattern.TaintKinds : [pattern.Category ?? "user-input"])
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!summary.TaintKinds.Contains(taintKind, StringComparer.Ordinal))
                    {
                        summary.TaintKinds.Add(taintKind);
                    }
                }
            }
        }

        private DataFlowMethodSummary GetSummary(IMethodSymbol method)
        {
            var key = DescribeSymbol(method);
            if (!summaries.TryGetValue(key, out var summary))
            {
                summary = new DataFlowMethodSummary
                {
                    Method = key,
                    EvidenceKind = AnalysisEvidenceKind.SourceRoslynSummary,
                    Identity = MethodIdentityFactory.FromParts(key, key, null, key, SourceAssemblyDisplays.AssemblyDisplay(method.ContainingAssembly), SourceAssemblyDisplays.ModuleDisplay(method.ContainingModule), method.ContainingNamespace?.ToDisplayString(), method.ContainingType?.Name, method.Name, 0, null, AnalysisEvidenceKind.SourceRoslynSummary),
                    Evidence =
                    [
                        new AnalysisEvidence
                        {
                            Kind = AnalysisEvidenceKind.SourceRoslynSummary,
                            Source = "roslyn-source",
                            Description = "Method summary inferred from Roslyn operation analysis."
                        }
                    ]
                };
                summaries[key] = summary;
            }
            return summary;
        }


        private static void AddUnique(List<int> values, int value)
        {
            if (!values.Contains(value))
            {
                values.Add(value);
                values.Sort();
            }
        }

        private static IEnumerable<DataFlowPattern> MatchSymbol(ISymbol symbol, SyntaxNode syntax, IEnumerable<DataFlowPattern> candidatePatterns)
        {
            var normalizedSymbol = PatternSymbolText(symbol, DescribeSymbol(symbol));
            var name = symbol.Name ?? string.Empty;
            var containingType = Normalize((symbol.ContainingType ?? symbol as INamedTypeSymbol)?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty);
            var namespaceName = symbol.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            // The same bound rule the walker's matcher applies: a summary is only derived for an
            // unresolved call from a pattern that matches nothing resolved.
            var bindsNothing = DataFlowAnalyzer.BindsNothing(symbol);
            // Rendered only for a Code pattern: the text of a call in a fluent chain spans the whole
            // chain before it, so rendering it eagerly made every chain quadratic.
            string? code = null;

            foreach (var pattern in candidatePatterns)
            {
                if ((pattern.UnboundOnly && !bindsNothing) || (name.Length == 0 && MatchesByName(pattern)))
                {
                    continue;
                }

                var value = pattern.Kind switch
                {
                    DataFlowPatternKind.Method => normalizedSymbol,
                    DataFlowPatternKind.Symbol => normalizedSymbol,
                    DataFlowPatternKind.Type => containingType,
                    DataFlowPatternKind.Namespace => namespaceName,
                    DataFlowPatternKind.Name => name,
                    DataFlowPatternKind.Code => code ??= syntax.ToString(),
                    DataFlowPatternKind.Attribute => string.Join(' ', symbol.GetAttributes().Select(a => a.AttributeClass?.Name ?? string.Empty)),
                    _ => normalizedSymbol
                };

                if (PatternMatches(value, pattern))
                {
                    yield return pattern;
                }
            }
        }

        private static IEnumerable<DataFlowPattern> MatchCode(string code, IEnumerable<DataFlowPattern> candidatePatterns)
        {
            foreach (var pattern in candidatePatterns)
            {
                var canMatchCode = pattern.Kind is DataFlowPatternKind.Code or DataFlowPatternKind.Method or DataFlowPatternKind.Symbol or DataFlowPatternKind.Name;
                if (canMatchCode && PatternMatches(code, pattern))
                {
                    yield return pattern;
                }
            }
        }

        private static bool PatternMatches(string value, DataFlowPattern pattern)
        {
            return pattern.Match switch
            {
                DataFlowMatchKind.Exact => value.Equals(pattern.Pattern, StringComparison.OrdinalIgnoreCase),
                DataFlowMatchKind.Prefix => value.StartsWith(pattern.Pattern, StringComparison.OrdinalIgnoreCase),
                DataFlowMatchKind.Suffix => value.EndsWith(pattern.Pattern, StringComparison.OrdinalIgnoreCase),
                DataFlowMatchKind.Regex => UserPatternRegex.IsMatch(value, pattern),
                _ => value.Contains(pattern.Pattern, StringComparison.OrdinalIgnoreCase)
            };
        }

        private static IOperation Strip(IOperation operation)
        {
            operation = Accessed(operation);
            while (operation is IConversionOperation conversion)
            {
                operation = Accessed(conversion.Operand);
            }
            return operation;
        }

        private static string DescribeSymbol(ISymbol symbol)
        {
            if (symbol is IMethodSymbol methodSymbol)
            {
                var containingType = Normalize(methodSymbol.ContainingType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty);
                var methodName = methodSymbol.MethodKind == MethodKind.Constructor ? ".ctor" : methodSymbol.Name ?? string.Empty;
                var parameters = string.Join(",", methodSymbol.Parameters.Select(p => Normalize(p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))));
                return $"{containingType}.{methodName}({parameters})";
            }

            return Normalize(symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        }
    }

    private sealed partial class DataFlowOperationWalker(SemanticModel model, DataFlowGraphBuilder graph, DataFlowPatternSet patterns, Dictionary<string, DataFlowMethodSummary> summaries, string basePath, string sourceFilePath, FrameworkTaintSeedIndex? frameworkSeeds = null, DataFlowMemberFacts? memberFacts = null) : DepthBoundedOperationWalker
    {
        // A local function is a root of its own (SelectDataFlowRoots); the walk of the
        // declaration that encloses it, or of top-level statements, must not enter it a second
        // time, or its slices and nodes would be reported twice.
        private ILocalFunctionOperation? _rootLocalFunction;

        public void VisitRoot(IOperation operation)
        {
            if (operation is ILocalFunctionOperation localFunction)
            {
                _rootLocalFunction = localFunction;
            }

            Visit(operation);
        }

        public override void VisitLocalFunction(ILocalFunctionOperation operation)
        {
            if (ReferenceEquals(operation, _rootLocalFunction))
            {
                base.VisitLocalFunction(operation);
            }
        }

        private readonly Dictionary<string, TaintTrace> _taintedSymbols = new(StringComparer.Ordinal);
        private readonly DataFlowPatternIndex _patternIndex = new(patterns);
        private readonly FrameworkTaintSeedIndex? _frameworkSeeds = frameworkSeeds;
        private readonly Dictionary<SyntaxNode, string> _syntaxTextCache = new();
        private readonly Dictionary<SyntaxNode, TaintTrace> _awaitTaintBySyntax = new();
        private readonly HashSet<string> _suppressedGuardKeys = new(StringComparer.Ordinal);
        // Symbol keys of XmlReaderSettings/XmlDocument instances proven hardened in an earlier
        // statement (XmlResolver = null / DtdProcessing.Prohibit|Ignore), the idiomatic form the
        // sink-invocation text cannot show.
        private readonly HashSet<string> _hardenedSymbols = new(StringComparer.Ordinal);
        private bool _depthBudgetReported;
        private IMethodSymbol? _currentMethod;

        // Members of a receiver last assigned a clean value (`o.Safe = "x"`, or an object
        // initializer's clean member): reading them is clean even when the receiver as a whole
        // carries taint from another member or a constructor argument.
        private readonly HashSet<string> _cleanMembers = new(StringComparer.Ordinal);

        // Member keys (`member@receiver`) by receiver, so reassigning the receiver drops the
        // state of the object it used to hold without scanning every key.
        private readonly Dictionary<string, HashSet<string>> _memberKeysByReceiver = new(StringComparer.Ordinal);

        /// <summary>Spacing-tolerant hardening marker, shared by the declarator and assignment hooks.</summary>
        private static readonly Regex HardeningMarkerRegex = new(@"XmlResolver\s*=\s*null|DtdProcessing\s*=\s*(DtdProcessing\s*\.\s*)?(Prohibit|Ignore)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

        public override void Visit(IOperation? operation)
        {
            // Silent truncation understates results; report the budget once per walker with the
            // enclosing method so users can tell analysis depth from a finding gap.
            if (MaxDepthReached && !_depthBudgetReported)
            {
                _depthBudgetReported = true;
                graph.RecordDiagnostic($"Data-flow walker hit the {MaxAnalysisDepth}-level nesting budget near {DescribeMethodContext(_currentMethod)}; deeper operations in that member were skipped.");
            }

            if (operation is not null)
            {
                graph.ReachSeeds?.Add(operation);
                HandOverUnwrittenCallTaint(operation);
            }

            base.Visit(operation);
        }

        private static string DescribeMethodContext(IMethodSymbol? method) => method is null
            ? "an unattributed member"
            : $"{method.ContainingType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? "<unknown>"}.{method.Name}";

        public override void VisitNameOf(INameOfOperation operation)
        {
            // The operand names a symbol; nothing reads it.
        }

        public override void VisitMethodBodyOperation(IMethodBodyOperation operation)
        {
            var previousMethod = _currentMethod;
            _currentMethod = model.GetEnclosingSymbol(operation.Syntax.SpanStart) as IMethodSymbol;
            if (_currentMethod is not null)
            {
                SeedMethodParameters(_currentMethod, operation.Syntax);
            }
            base.VisitMethodBodyOperation(operation);
            _currentMethod = previousMethod;
        }

        /// <summary>
        ///     Seeds inline lambda handler parameters from framework seeds only - minimal-API
        ///     handlers, including .NET 11's union-typed JSON bodies, are anonymous functions, so
        ///     <see cref="SeedMethodParameters" /> never reaches them. Matching is anchored to the
        ///     parameter's own (file, name, line), so query lambdas and LINQ projections stay
        ///     untouched: pattern matching stays off lambda parameters entirely, keeping the
        ///     phantom-source behavior documented there.
        ///     While the lambda's body runs it is the innermost function of every node the walk
        ///     creates: the graph records it beside the enclosing method's id (a minimal-API route
        ///     handler is a lambda, and its flow belongs to the route's entry point, not to the
        ///     program's top-level method, issue #140).
        /// </summary>
        public override void VisitAnonymousFunction(IAnonymousFunctionOperation operation)
        {
            var lambda = operation.Symbol;
            var previousFunction = graph.CurrentFunction;
            // The body runs when the function is invoked, so nothing it throws is thrown here.
            var enclosingThrown = _thrown;
            _thrown = null;
            if (lambda is not null)
            {
                graph.CurrentFunction = lambda;
            }

            try
            {
                if (lambda is not null && _frameworkSeeds is not null)
                {
                    foreach (var parameter in lambda.Parameters)
                    {
                        var parameterLine = parameter.Locations.FirstOrDefault()?.GetLineSpan().StartLinePosition.Line + 1;
                        if (parameterLine is not { } line || _frameworkSeeds.FindAtLine(Path.GetFileName(sourceFilePath), parameter.Name, line) is not { } seed)
                        {
                            continue;
                        }

                        var parameterSyntax = parameter.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
                        var seedNode = graph.AddNode("Source", parameter.Name, parameterSyntax ?? operation.Syntax, model, basePath, sourceFilePath, lambda,
                            isSource: true,
                            isSink: false,
                            matchedPatterns: [],
                            category: seed.TaintKind,
                            symbol: parameter.ToDisplayString(),
                            typeName: Normalize(parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
                            code: parameter.Name);
                        _taintedSymbols[SymbolKey(parameter)] = new TaintTrace([seedNode.Id], [seed.TaintKind, seed.BindingSource], []);
                    }
                }

                base.VisitAnonymousFunction(operation);
            }
            finally
            {
                graph.CurrentFunction = previousFunction;
                _thrown = enclosingThrown;
            }
        }

        public override void VisitBlock(IBlockOperation operation)
        {
            if (_currentMethod is null && MethodOfBlock(model, operation) is { } methodSymbol)
            {
                _currentMethod = methodSymbol;
                SeedMethodParameters(methodSymbol, operation.Syntax);
            }

            VisitStatements(operation.Operations);
        }

        /// <summary>
        ///     Visits statements in order, honouring early-exit guards: after
        ///     `if (!Regex.IsMatch(q, "^[a-z]+$")) return;` (or `throw`, `continue`, `break`) the
        ///     rest of the block only runs with a validated `q`, exactly like the true branch of
        ///     `if (Regex.IsMatch(q, …)) { … }`. The suppression ends with the block.
        /// </summary>
        private void VisitStatements(IEnumerable<IOperation> statements)
        {
            Dictionary<string, TaintTrace?>? saved = null;
            try
            {
                foreach (var statement in statements)
                {
                    Visit(statement);
                    if (statement is not IConditionalOperation { WhenFalse: null } guard || !AlwaysExits(guard.WhenTrue))
                    {
                        continue;
                    }

                    foreach (var key in GetSanitizedGuardKeys(guard.Condition, whenConditionIsTrue: false).Distinct(StringComparer.Ordinal))
                    {
                        saved ??= new Dictionary<string, TaintTrace?>(StringComparer.Ordinal);
                        if (!saved.ContainsKey(key))
                        {
                            saved[key] = _taintedSymbols.TryGetValue(key, out var trace) ? trace : null;
                            if (trace is not null)
                            {
                                graph.RecordSanitizedGuard(trace, guard.Condition.Syntax, sourceFilePath);
                            }
                        }

                        _taintedSymbols.Remove(key);
                        _suppressedGuardKeys.Add(key);
                    }
                }
            }
            finally
            {
                if (saved is not null)
                {
                    foreach (var (key, trace) in saved)
                    {
                        _suppressedGuardKeys.Remove(key);
                        if (trace is not null)
                        {
                            _taintedSymbols[key] = trace;
                        }
                    }
                }
            }
        }

        private static bool AlwaysExits(IOperation operation) => operation switch
        {
            IReturnOperation or IThrowOperation or IBranchOperation { BranchKind: BranchKind.Continue or BranchKind.Break } => true,
            IExpressionStatementOperation { Operation: IThrowOperation } => true,
            IBlockOperation block => block.Operations.Length > 0 && AlwaysExits(block.Operations[^1]),
            _ => false
        };

        /// <summary>
        ///     Analyzes top-level statements (the default `dotnet new console` template) under
        ///     the compiler-synthesized `<Main>$`. The statements carry no method-body operation, so
        ///     seeding and current-method resolution never fire on their own; one walker handles the
        ///     whole file so taint carries across statements exactly as inside a method body
        ///     (`var t = args[0]; Process.Start("ping", t);` spans two statements).
        /// </summary>
        public void VisitGlobalStatements(IEnumerable<Microsoft.CodeAnalysis.CSharp.Syntax.StatementSyntax> statements)
        {
            var statementList = statements.ToList();
            if (statementList.Count == 0 || model.GetEnclosingSymbol(statementList[0].SpanStart) is not IMethodSymbol topLevelMain)
            {
                return;
            }

            var previousMethod = _currentMethod;
            _currentMethod = topLevelMain;
            try
            {
                SeedMethodParameters(topLevelMain, statementList[0]);
                VisitStatements(statementList.Select(statement => OperationDepthGuard.GetOperation(model, statement)).OfType<IOperation>());
            }
            finally
            {
                _currentMethod = previousMethod;
            }
        }

        /// <summary>
        ///     Walks a member initializer pinned to the first constructor the compiler runs it in
        ///     (issue #130's owner resolution, issue #131), so its nodes carry that
        ///     constructor's method id like the IL pass's. The initializer is walked once, not
        ///     once per owner, which is what keeps node and slice counts stable.
        /// </summary>
        public void VisitMemberInitializer(Microsoft.CodeAnalysis.CSharp.Syntax.EqualsValueClauseSyntax initializer)
        {
            if (OperationDepthGuard.GetOperation(model, initializer) is not { } operation)
            {
                return;
            }

            var previousMethod = _currentMethod;
            var member = model.GetEnclosingSymbol(initializer.SpanStart);
            // A struct initializer without a declared constructor has no owner (its implicit
            // parameterless constructor only zeroes fields): walked unpinned, so its
            // intra-initializer flows are still found.
            if (member is IFieldSymbol or IPropertySymbol or IEventSymbol && Depscan.Dosai.InitializerOwnerConstructors(member) is { Count: > 0 } owners)
            {
                _currentMethod = owners[0];
            }

            try
            {
                Visit(operation);
            }
            finally
            {
                _currentMethod = previousMethod;
            }
        }

        /// <summary>Walks a root whose enclosing symbol is already the method it belongs to: a property or indexer arrow body (its getter), a primary constructor's base arguments.</summary>
        public void VisitPinnedRoot(SyntaxNode root)
        {
            if (OperationDepthGuard.GetOperation(model, root) is not { } operation)
            {
                return;
            }

            var previousMethod = _currentMethod;
            _currentMethod = model.GetEnclosingSymbol(root.SpanStart) as IMethodSymbol;
            try
            {
                Visit(operation);
            }
            finally
            {
                _currentMethod = previousMethod;
            }
        }

        public override void VisitVariableDeclarator(IVariableDeclaratorOperation operation)
        {
            if (operation.GetVariableInitializer()?.Value is { } initializer)
            {
                AssignSymbol(operation.Symbol, initializer, operation.Syntax, "VariableAssignment");
                MarkHardenedDeclarator(operation.Symbol, initializer);
            }
            base.VisitVariableDeclarator(operation);
        }

        /// <summary>
        ///     `var settings = new XmlReaderSettings { XmlResolver = null };`, the hardening
        ///     marker sits inside the initializer of an Xml-typed settings object, so later sinks
        ///     that take the variable are suppressed.
        /// </summary>
        private void MarkHardenedDeclarator(ISymbol symbol, IOperation initializer)
        {
            var typeName = GetSymbolType(symbol);
            if (!typeName.Contains("XmlReaderSettings", StringComparison.Ordinal) &&
                !typeName.Contains("XmlDocument", StringComparison.Ordinal) &&
                !typeName.Contains("XmlTextReader", StringComparison.Ordinal) &&
                !typeName.Contains("XmlUrlResolver", StringComparison.Ordinal))
            {
                return;
            }

            if (HardeningMarkerRegex.IsMatch(SyntaxText(initializer.Syntax)))
            {
                _hardenedSymbols.Add(SymbolKey(symbol));
            }
        }

        public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
        {
            // An object initializer's own member stores are written to the created object's
            // receiver by PropagateConstruction; its implicit receiver names no variable.
            if (!IsInitializerStore(operation))
            {
                AssignTarget(operation.Target, operation.Value, operation.Syntax, "Assignment");
                ProcessSetterSink(operation);
            }

            base.VisitSimpleAssignment(operation);
        }

        /// <summary><c>a ??= b</c> leaves the value <c>a</c> had, or <c>b</c>.</summary>
        public override void VisitCoalesceAssignment(ICoalesceAssignmentOperation operation)
        {
            if (Combine([GetTaint(operation.Target), GetTaint(operation.Value)]) is { } taint)
            {
                AssignTargetTaint(operation.Target, taint, operation.Syntax, "Assignment");
            }

            base.VisitCoalesceAssignment(operation);
        }

        /// <summary>
        ///     A property store runs the setter, so `cmd.CommandText = q`, `psi.Arguments = q` and
        ///     `request.RequestUri = u` reach a sink exactly as the equivalent call would. An object
        ///     initializer's stores are left to the created object: the sink that consumes it
        ///     (`Process.Start(new ProcessStartInfo { FileName = q })`) reports the flow once.
        /// </summary>
        private void ProcessSetterSink(ISimpleAssignmentOperation operation)
        {
            if (Strip(operation.Target) is IPropertyReferenceOperation { Property.SetMethod: { } setter } property)
            {
                ProcessValueSink(operation, setter, property.Property.Name, property.Property.Type, operation.Value);
            }
        }

        /// <summary>A user-defined conversion runs its operator: `(MarkupString)html` is a sink like `new MarkupString(html)`.</summary>
        public override void VisitConversion(IConversionOperation operation)
        {
            if (operation.OperatorMethod is { } conversionOperator && operation.Type is not null)
            {
                ProcessValueSink(operation, conversionOperator, conversionOperator.ContainingType?.Name ?? conversionOperator.Name, operation.Type, operation.Operand);
            }

            base.VisitConversion(operation);
        }

        /// <summary>A sink method that receives one value without an argument list: a property setter or a conversion operator.</summary>
        private void ProcessValueSink(IOperation operation, IMethodSymbol method, string name, ITypeSymbol type, IOperation value)
        {
            var matchedSinkPatterns = MatchSymbol(method, operation.Syntax, _patternIndex.Sinks).ToList();
            if (matchedSinkPatterns.Count == 0 || !IsSinkArgument(matchedSinkPatterns, method.Parameters.LastOrDefault()) || GetTaint(value) is not { } taint)
            {
                return;
            }

            var sinkCategory = matchedSinkPatterns[0].Category;
            if (SuppressedAtSink(taint, sinkCategory, operation.Syntax))
            {
                return;
            }

            var sinkNode = graph.AddNode("Sink", name, operation, model, basePath, sourceFilePath, _currentMethod,
                isSource: false,
                isSink: true,
                matchedPatterns: matchedSinkPatterns,
                category: sinkCategory,
                symbol: DescribeSymbol(method),
                typeName: Normalize(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
                code: SyntaxText(operation.Syntax));
            graph.AddEdges(taint.LastSteps, sinkNode.Id, "SinkArgument", value.Syntax, sourceFilePath, method.Parameters.LastOrDefault()?.Name ?? "value");
            graph.AddSlice(taint, sinkNode, matchedSinkPatterns[0], SyntaxText(value.Syntax), 0);
        }

        private static bool IsInitializerStore(ISimpleAssignmentOperation operation) =>
            operation.Parent is IObjectOrCollectionInitializerOperation &&
            Strip(operation.Target) is IMemberReferenceOperation { Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver } };

        /// <summary>
        ///     Deconstruction (<c>var (a, b) = (x, 1)</c>, <c>(a, b) = (b, a)</c>,
        ///     <c>var (name, _) = record</c>) writes each target from its own element when the
        ///     value is a tuple literal; any other value (a <c>Deconstruct</c> call, a tuple-typed
        ///     variable) gives every target its taint, as the IL pass does for Deconstruct's out
        ///     parameters. Every element is read before any target is written, so a swap reads the
        ///     old values.
        /// </summary>
        public override void VisitDeconstructionAssignment(IDeconstructionAssignmentOperation operation)
        {
            var writes = new List<(IOperation Target, TaintTrace? Taint)>();
            CollectDeconstructionWrites(operation.Target, operation.Value, null, writes);
            foreach (var (target, taint) in writes)
            {
                AssignTargetTaint(target, taint, operation.Syntax, "Deconstruction");
            }

            base.VisitDeconstructionAssignment(operation);
        }

        private void CollectDeconstructionWrites(IOperation target, IOperation? value, TaintTrace? inherited, List<(IOperation Target, TaintTrace? Taint)> writes)
        {
            target = Strip(target);
            if (target is IDeclarationExpressionOperation declaration)
            {
                target = Strip(declaration.Expression);
            }

            if (target is not ITupleOperation targetTuple)
            {
                if (target is not IDiscardOperation)
                {
                    writes.Add((target, value is null ? inherited : GetTaint(value)));
                }

                return;
            }

            if (value is not null && Strip(value) is ITupleOperation valueTuple && valueTuple.Elements.Length == targetTuple.Elements.Length)
            {
                for (var index = 0; index < targetTuple.Elements.Length; index++)
                {
                    CollectDeconstructionWrites(targetTuple.Elements[index], valueTuple.Elements[index], null, writes);
                }

                return;
            }

            var whole = value is null ? inherited : GetTaint(value);
            foreach (var element in targetTuple.Elements)
            {
                CollectDeconstructionWrites(element, null, whole, writes);
            }
        }

        public override void VisitCompoundAssignment(ICompoundAssignmentOperation operation)
        {
            AssignTarget(operation.Target, operation.Value, operation.Syntax, "CompoundAssignment");
            base.VisitCompoundAssignment(operation);
        }

        public override void VisitConditional(IConditionalOperation operation)
        {
            var trueGuardedKeys = GetSanitizedGuardKeys(operation.Condition, whenConditionIsTrue: true).ToList();
            var falseGuardedKeys = GetSanitizedGuardKeys(operation.Condition, whenConditionIsTrue: false).ToList();
            Visit(operation.Condition);
            if (trueGuardedKeys.Count == 0)
            {
                Visit(operation.WhenTrue);
            }
            else
            {
                VisitWithSuppressedTaint(trueGuardedKeys, operation.Condition, operation.WhenTrue);
            }

            if (falseGuardedKeys.Count == 0 || operation.WhenFalse is null)
            {
                Visit(operation.WhenFalse);
            }
            else
            {
                VisitWithSuppressedTaint(falseGuardedKeys, operation.Condition, operation.WhenFalse);
            }
        }

        private void VisitWithSuppressedTaint(IEnumerable<string> keys, IOperation guardCondition, IOperation operation)
        {
            var saved = new Dictionary<string, TaintTrace?>(StringComparer.Ordinal);
            foreach (var key in keys.Distinct(StringComparer.Ordinal))
            {
                saved[key] = _taintedSymbols.TryGetValue(key, out var trace) ? trace : null;
                _taintedSymbols.Remove(key);
                // The guard also suppresses pattern-minted sources for these keys, otherwise
                // a parameter like `input` re-materializes as a fresh source inside the guarded
                // branch and the validation guard silently stops guarding.
                _suppressedGuardKeys.Add(key);
            }

            try
            {
                // A guard that suppresses a live taint is negative evidence, record which flow the
                // validator killed, where, and why the branch below reports nothing.
                foreach (var trace in saved.Values.Where(trace => trace is not null).Cast<TaintTrace>().Take(8))
                {
                    graph.RecordSanitizedGuard(trace, guardCondition.Syntax, sourceFilePath);
                }

                Visit(operation);
            }
            finally
            {
                foreach (var (key, trace) in saved)
                {
                    _suppressedGuardKeys.Remove(key);
                    if (trace is null)
                    {
                        _taintedSymbols.Remove(key);
                    }
                    else
                    {
                        _taintedSymbols[key] = trace;
                    }
                }
            }
        }

        public override void VisitInvocation(IInvocationOperation operation)
        {
            var (target, arguments) = DeclaredCall(operation);
            var receiver = target.IsStatic || TakesExtensionReceiver(target) ? null : operation.Instance;
            RecordMethodEdge(target);
            SeedLambdaArguments(operation);
            PropagateCollectionMutation(operation);
            PropagateCopyIntoMemory(operation);
            PropagateOutArgumentTaint(operation, target, arguments, receiver);
            var argumentTaints = ProcessSink(operation, target, arguments, receiver);
            HandOverCallTaint(operation, target, arguments, argumentTaints, receiver);
            ProcessReceiverMemberSink(operation);
            ProcessCodeSink(operation, operation.Arguments);
            if (operation.Instance is not null)
            {
                ApplyMemberWrites(target, ReceiverKeyFor(operation.Instance), TaintsByOrdinal(target, arguments),
                    operation.Syntax, operation);
            }

            base.VisitInvocation(operation);
        }

        /// <summary>
        ///     Out/ref arguments are write-back channels the old walker dropped:
        ///     `int.TryParse(tainted, out var v)` and `dict.TryGetValue(tainted, out v)` lost the
        ///     out-var taint. Two rules: (a) any tainted in-argument or receiver taints the
        ///     out/ref local (the derived-value rule that covers the TryParse/TryGetValue shapes
        ///     for metadata-only callees); (b) a callee summary that writes a parameter from a
        ///     pattern-matched source mints that source at the call site. Neither rule fires for a
        ///     call with clean arguments and no source-writing summary, no phantom taint.
        /// </summary>
        private void PropagateOutArgumentTaint(IInvocationOperation operation, IMethodSymbol target,
            IReadOnlyList<CallArgument> arguments, IOperation? receiver)
        {
            var writeBacks = arguments
                .Where(argument => argument.Parameter is { RefKind: RefKind.Out or RefKind.Ref })
                .Select(argument => (Argument: argument, Symbol: ResolveWrittenSymbol(argument.Value)))
                .Where(writeBack => writeBack.Symbol is not null)
                .ToList();
            if (writeBacks.Count == 0)
            {
                return;
            }

            var inTaint = Combine(arguments
                .Where(argument => argument.Parameter is not { RefKind: RefKind.Out or RefKind.Ref })
                .Select(argument => GetTaint(argument.Value))
                .Append(GetTaint(receiver)));
            TryGetSummary(StaticForm(target), out var summary);

            // A forwarded-header TryGetValue fills its out local with the header value: the
            // forwarded source is minted on the written symbol, ahead of the receiver's generic
            // header taint, so the flow reports the header it actually read.
            if (ForwardedHeaders.MatchSource(operation) is { } forwardedTryGetValue)
            {
                foreach (var (argument, symbol) in writeBacks)
                {
                    var forwardedNode = graph.AddNode("Source", symbol!.Name, argument.Syntax, model,
                        basePath, sourceFilePath,
                        _currentMethod,
                        isSource: true,
                        isSink: false,
                        matchedPatterns: [forwardedTryGetValue],
                        category: ForwardedHeaders.Category,
                        symbol: symbol.ToDisplayString(),
                        typeName: GetSymbolType(symbol),
                        code: SafeSyntaxText.Text(argument.Syntax));
                    forwardedNode.Properties[ForwardedHeaders.HeaderProperty] = ForwardedHeaders.HeaderOf(forwardedTryGetValue)!;
                    _taintedSymbols[SymbolKey(symbol)] = new TaintTrace([forwardedNode.Id], forwardedTryGetValue.TaintKinds, []);
                }

                return;
            }

            // A validator's out value is what it validated into (`int.TryParse(q, out var n)`
            // writes a number): the write-back is clean, and it replaces whatever the slot held.
            var sanitizers = MatchSymbol(operation.TargetMethod, operation.Syntax, _patternIndex.Sanitizers)
                .Where(pattern => pattern.RemovesTaintKinds.Count == 0 && pattern.SanitizesCategories.Count == 0)
                .ToList();
            if (sanitizers.Count > 0)
            {
                foreach (var (_, symbol) in writeBacks)
                {
                    _taintedSymbols.Remove(SymbolKey(symbol!));
                }

                if (inTaint is not null)
                {
                    graph.RecordSanitizedFlow("SanitizerMatch", inTaint, sanitizers, operation.Syntax, sourceFilePath);
                }

                return;
            }

            var written = writeBacks.ConvertAll(writeBack =>
                Combine([inTaint, ReferenceInputTaint(summary, arguments, writeBack.Argument)]));
            foreach (var ((argument, symbol), taint) in writeBacks.Zip(written))
            {
                if (taint is not null)
                {
                    var node = graph.AddNode("OutArgument", argument.Parameter?.Name ?? "out", argument.Syntax, model,
                        basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [],
                        category: null, symbol: symbol!.ToDisplayString(), typeName: GetSymbolType(symbol),
                        code: SafeSyntaxText.Text(argument.Syntax));
                    graph.AddEdges(taint.LastSteps, node.Id, "OutArgument", argument.Syntax, sourceFilePath, argument.Parameter?.Name ?? "out");
                    _taintedSymbols[SymbolKey(symbol)] = taint.Append(node.Id);
                    continue;
                }

                var parameterIndex = argument.Index;
                // Only the categories recorded for *this* parameter index seed it, a sibling out
                // parameter fed from a source must not taint one that only receives a literal.
                if (summary is null ||
                    parameterIndex < 0 ||
                    !summary.OutSourceCategories.TryGetValue(parameterIndex, out var categories) ||
                    categories.Count == 0)
                {
                    continue;
                }

                var category = categories[0];
                var sourcePattern = new DataFlowPattern
                {
                    Target = DataFlowPatternTarget.Source,
                    Kind = DataFlowPatternKind.Method,
                    Pattern = summary.Method,
                    Category = category,
                    // The matched write's own confidence travels with the seed, so a
                    // Low-confidence pattern keeps demoting the slices the out local starts
                    // (issue #167).
                    Confidence = summary.OutSourceConfidence.GetValueOrDefault(parameterIndex, "Medium"),
                    Description = "Out parameter seeded from a source-matched write in the callee summary"
                };
                var sourceNode = graph.AddNode("Source", symbol!.Name, argument.Syntax, model, basePath, sourceFilePath,
                    _currentMethod,
                    isSource: true,
                    isSink: false,
                    matchedPatterns: [sourcePattern],
                    category: category,
                    symbol: symbol.ToDisplayString(),
                    typeName: GetSymbolType(symbol),
                    code: SafeSyntaxText.Text(argument.Syntax));
                _taintedSymbols[SymbolKey(symbol)] = new TaintTrace([sourceNode.Id], [category], []);
            }
        }

        /// <summary>What the callee writes to one argument from the others that it takes by reference.</summary>
        private TaintTrace? ReferenceInputTaint(DataFlowMethodSummary? summary, IReadOnlyList<CallArgument> arguments,
            CallArgument written) =>
            summary is not null && summary.OutParameterInputs.TryGetValue(written.Index, out var inputs)
                ? Combine(arguments
                    .Where(argument => argument.Parameter?.RefKind == RefKind.Ref && inputs.Contains(argument.Index))
                    .Select(argument => GetTaint(argument.Value)))
                : null;

        /// <summary>
        ///     The local/parameter/field/property a write-back argument fills: `out v`, `out var v`,
        ///     `ref field`. In this Roslyn version `out var v` is a declaration expression wrapping a
        ///     bare local reference (single-variable designation), not a variable declaration.
        /// </summary>
        private static ISymbol? ResolveWrittenSymbol(IOperation operation)
        {
            operation = Strip(operation);
            if (operation is IDeclarationExpressionOperation { Expression: { } declarationExpression })
            {
                operation = Strip(declarationExpression);
            }

            return GetReferencedSymbol(operation);
        }

        public override void VisitObjectCreation(IObjectCreationOperation operation)
        {
            RecordMethodEdge(operation.Constructor);
            var arguments = BoundArguments(operation.Arguments);
            var argumentTaints = ProcessSink(operation, operation.Constructor, arguments, receiver: null);
            HandOverCallTaint(operation, operation.Constructor, arguments, argumentTaints, null);
            ProcessCodeSink(operation, operation.Arguments);
            base.VisitObjectCreation(operation);
        }

        /// <summary>
        ///     Awaiting a tainted <c>Task&lt;T&gt;</c>/<c>ValueTask&lt;T&gt;</c> yields the taint of T. Child
        ///     propagation already carries the operand's taint; the explicit Await node keeps the
        ///     asynchronous boundary visible in slices (aligned with the IL mode's state-machine
        ///     reconstruction, which preseeds MoveNext fields).
        /// </summary>
        public override void VisitAwait(IAwaitOperation operation)
        {
            if (GetTaint(operation.Operation) is { } taint)
            {
                var awaitNode = graph.AddNode("Await", "await", operation, model, basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null);
                graph.AddEdges(taint.LastSteps, awaitNode.Id, "Await", operation.Syntax, sourceFilePath, "await");
                _awaitTaintBySyntax[operation.Syntax] = taint.Append(awaitNode.Id);
            }

            base.VisitAwait(operation);
        }

        /// <summary>
        ///     Records a caller→callee edge between method signatures. Keyed with the same
        ///     GenerateMethodSignature format as entry-point MethodIds, so exploit-chain resolution
        ///     can walk concrete graph paths instead of file/line heuristics.
        /// </summary>
        private void RecordMethodEdge(IMethodSymbol? targetMethod)
        {
            if (_currentMethod is null || targetMethod is null)
            {
                return;
            }

            var caller = Dosai.FormatMethodSignature(_currentMethod);
            var callee = Dosai.FormatMethodSignature(targetMethod);
            if (string.IsNullOrWhiteSpace(caller) || string.IsNullOrWhiteSpace(callee) || string.Equals(caller, callee, StringComparison.Ordinal))
            {
                return;
            }

            graph.AddMethodEdge(caller, callee);
            graph.RecordMethodLocation(Path.GetFileName(sourceFilePath), targetMethod.Name, callee);
        }

        /// <summary>
        ///     Seed lambda parameters when the lambda is passed to a call whose receiver or other
        ///     arguments are tainted, `tainted.ForEach(x => Sink(x))`, `tainted.Select(Transform)`.
        ///     Parameters are seeded directly into the taint map (not via pattern matching), so the
        ///     phantom-source guard for lambda parameters in MatchOperationSource still holds.
        /// </summary>
        private void SeedLambdaArguments(IInvocationOperation operation)
        {
            var lambdas = operation.Arguments
                .Select(argument => UnwrapLambda(argument.Value))
                .OfType<IAnonymousFunctionOperation>()
                .ToList();
            if (lambdas.Count == 0)
            {
                return;
            }

            var combined = Combine(new[] { GetTaint(operation.Instance) }
                .Concat(operation.Arguments.Where(argument => UnwrapLambda(argument.Value) is not IAnonymousFunctionOperation).Select(argument => GetTaint(argument.Value))));
            if (combined is null)
            {
                return;
            }

            foreach (var lambda in lambdas)
            {
                foreach (var parameter in lambda.Symbol.Parameters)
                {
                    _taintedSymbols[SymbolKey(parameter)] = combined;
                }
            }
        }

        /// <summary>
        ///     Lambdas reach call arguments wrapped in conversions and delegate creations; unwrap all
        ///     of them to find the anonymous function (Strip only handles conversions).
        /// </summary>
        private static IOperation UnwrapLambda(IOperation operation)
        {
            while (true)
            {
                switch (operation)
                {
                    case IConversionOperation conversion:
                        operation = conversion.Operand;
                        continue;
                    case IDelegateCreationOperation { Target: var target }:
                        operation = target;
                        continue;
                    case IParenthesizedOperation parenthesized:
                        operation = parenthesized.Operand;
                        continue;
                    default:
                        return operation;
                }
            }
        }

        public override void VisitInvalid(IInvalidOperation operation)
        {
            // The text match is the fallback for a call with no candidates only: a call whose
            // candidates Roslyn named is matched by their qualified names (issue #144).
            if (!ProcessCandidateSink(operation, lateBound: false))
            {
                ProcessInvalidCodeSink(operation);
            }

            HandOverUnboundCallTaint(operation);
            base.VisitInvalid(operation);
        }

        public override void VisitDynamicInvocation(IDynamicInvocationOperation operation)
        {
            ProcessCandidateSink(operation, lateBound: true);
            HandOverUnboundCallTaint(operation);
            base.VisitDynamicInvocation(operation);
        }

        public override void VisitDynamicObjectCreation(IDynamicObjectCreationOperation operation)
        {
            ProcessCandidateSink(operation, lateBound: true);
            HandOverUnboundCallTaint(operation);
            base.VisitDynamicObjectCreation(operation);
        }

        private readonly UnboundCallMemo unboundCallMemo = new();
        private Func<IMethodSymbol, bool>? inCallerProject;

        /// <summary>
        ///     A call that did not bind cleanly but whose candidates Roslyn named (issue #144): an
        ///     argument the compilation cannot type, or a late-bound <c>dynamic</c> call. The sink
        ///     patterns are matched against the candidates' qualified names through the pattern
        ///     index, as for a bound call: the call's text (<c>Process.Start(...)</c>) does not
        ///     match a qualified pattern. An argument is a sink argument when the parameter it
        ///     passes to is one in any admitted candidate. Returns whether the call named
        ///     candidates, which retires the text fallback.
        /// </summary>
        private bool ProcessCandidateSink(IOperation operation, bool lateBound)
        {
            if (!UnboundCalls.IsCallShape(operation.Syntax))
            {
                return false;
            }

            inCallerProject ??= UnboundCalls.CallerProjectFilter(basePath, sourceFilePath);
            var call = UnboundCalls.Classify(model, operation.Syntax, Dosai.FormatMethodSignature, lateBound, unboundCallMemo, inCallerProject);
            if (call.Candidates.Count == 0)
            {
                return false;
            }

            if (call.Kind != UnboundCallKind.Candidates)
            {
                return true;
            }

            foreach (var candidate in call.Narrowed)
            {
                graph.ReachSeeds?.AddCall(candidate);
                var passed = CandidateArguments(operation, call, candidate);
                ProcessInterproceduralSink(operation, StaticForm(candidate), passed, passed.Select(argument => GetTaint(argument.Value)).ToList());
            }

            if (call.IsLateBound)
            {
                foreach (var candidate in call.Narrowed)
                {
                    RecordMethodEdge(candidate);
                }
            }
            else if (!call.IsGuess)
            {
                // Exploit chains follow method edges, so a guess between several candidates
                // gives none: only a call with one admitted target, or every target of a
                // late-bound call, is an edge.
                RecordMethodEdge(call.Target);
            }

            var matchedSinkPatterns = new List<DataFlowPattern>();
            IMethodSymbol? representative = null;
            foreach (var candidate in call.Narrowed)
            {
                foreach (var pattern in MatchSymbol(candidate, operation.Syntax, _patternIndex.Sinks))
                {
                    representative ??= candidate;
                    if (!matchedSinkPatterns.Contains(pattern))
                    {
                        matchedSinkPatterns.Add(pattern);
                    }
                }
            }

            if (representative is null)
            {
                return true;
            }

            var values = call.Arguments
                .Select(argument => operation.ChildOperations.FirstOrDefault(child => child.Syntax == argument.Expression))
                .ToList();
            var operationText = SyntaxText(operation.Syntax);
            var argumentTaints = values.Select(value => value is null ? null : GetTaint(value)).ToList();
            if (IsHardenedSink(operationText, matchedSinkPatterns, values.OfType<IOperation>(), out var hardening))
            {
                foreach (var taint in argumentTaints.OfType<TaintTrace>())
                {
                    graph.RecordSanitizedFlow("SanitizerMatch", taint, [hardening!], operation.Syntax, sourceFilePath);
                }

                return true;
            }

            var parametersByCandidate = call.Narrowed.Select(candidate => UnboundCalls.ParametersFor(candidate, call.Arguments)).ToList();
            var representativeParameters = UnboundCalls.ParametersFor(representative, call.Arguments);
            var sinkCategory = matchedSinkPatterns[0].Category;
            // An extension call is described as its static method, whose first argument is the
            // receiver, as the invocation operation of a call that binds describes it.
            var described = representative.GetConstructedReducedFrom() ?? representative;
            var argumentOffset = representative.ReducedFrom is null ? 0 : 1;
            for (var index = 0; index < call.Arguments.Count; index++)
            {
                if (argumentTaints[index] is not { } taint
                    || !parametersByCandidate.Any(parameters => parameters[index] is { } parameter && IsSinkArgument(matchedSinkPatterns, parameter))
                    || SuppressedAtSink(taint, sinkCategory, operation.Syntax))
                {
                    continue;
                }

                var argumentSyntax = call.Arguments[index];
                var sinkNode = graph.AddNode("Sink", described.Name, operation, model, basePath, sourceFilePath, _currentMethod,
                    isSource: false,
                    isSink: true,
                    matchedPatterns: matchedSinkPatterns,
                    category: sinkCategory,
                    symbol: DescribeSymbol(described),
                    typeName: Normalize(described.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
                    code: operationText);
                graph.AddEdges(taint.LastSteps, sinkNode.Id, "SinkArgument", argumentSyntax, sourceFilePath, representativeParameters[index]?.Name ?? $"arg{index + argumentOffset}");
                graph.AddSlice(taint, sinkNode, matchedSinkPatterns[0], SyntaxText(argumentSyntax), index + argumentOffset);
            }

            // The receiver can carry the taint too. An instance call's receiver reaches a sink
            // whose patterns admit the receiver; an extension call's receiver is the first
            // argument of its static method, and reaches a sink that admits that parameter.
            var receiverParameter = representative.ReducedFrom is null ? null : described.Parameters.FirstOrDefault();
            var receiverIsSinkArgument = representative.ReducedFrom is null
                ? IsSinkArgument(matchedSinkPatterns, null)
                : call.Narrowed.Any(candidate => (candidate.GetConstructedReducedFrom() ?? candidate).Parameters.FirstOrDefault() is { } first && IsSinkArgument(matchedSinkPatterns, first));
            if (receiverIsSinkArgument
                && ReceiverSyntax(operation.Syntax) is { } receiverSyntax
                && operation.ChildOperations.FirstOrDefault(child => child.Syntax == receiverSyntax) is { } receiverOperation
                && GetTaint(receiverOperation) is { } receiverTaint
                && !SuppressedAtSink(receiverTaint, sinkCategory, operation.Syntax))
            {
                var receiverSinkNode = graph.AddNode("Sink", described.Name, operation, model, basePath, sourceFilePath, _currentMethod,
                    isSource: false,
                    isSink: true,
                    matchedPatterns: matchedSinkPatterns,
                    category: sinkCategory,
                    symbol: DescribeSymbol(described),
                    typeName: Normalize(described.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
                    code: operationText);
                graph.AddEdges(receiverTaint.LastSteps, receiverSinkNode.Id, receiverParameter is null ? "SinkReceiver" : "SinkArgument", receiverSyntax, sourceFilePath, receiverParameter?.Name ?? "receiver");
                graph.AddSlice(receiverTaint, receiverSinkNode, matchedSinkPatterns[0], SyntaxText(receiverSyntax), receiverParameter is null ? -1 : 0);
            }

            return true;
        }

        public override void VisitReturn(IReturnOperation operation)
        {
            if (operation.ReturnedValue is not null && GetTaint(operation.ReturnedValue) is { } taint)
            {
                var returnNode = graph.AddNode("Return", "return", operation, model, basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null);
                graph.AddEdges(taint.LastSteps, returnNode.Id, "Return", operation.Syntax, sourceFilePath, "returned value");
            }
            base.VisitReturn(operation);
        }

        private void SeedMethodParameters(IMethodSymbol methodSymbol, SyntaxNode syntax)
        {
            // Lambda parameters are not framework entry-point parameters: binding them here made
            // query lambdas (claims =>...) inherit the enclosing action's [HttpGet] attribute
            // pattern and mint phantom sources. Their values arrive through the enclosing flow.
            if (methodSymbol.MethodKind is MethodKind.LambdaMethod or MethodKind.AnonymousFunction)
            {
                return;
            }

            // Index the enclosing method so entry points without a MethodId can be resolved to
            // a concrete graph node by (file, method name).
            graph.RecordMethodLocation(Path.GetFileName(sourceFilePath), methodSymbol.Name, Dosai.FormatMethodSignature(methodSymbol));

            foreach (var parameter in methodSymbol.Parameters)
            {
                var matched = MatchParameterSource(parameter, methodSymbol).ToList();
                if (matched.Count > 0)
                {
                    var node = graph.AddNode("Source", parameter.Name, syntax, model, basePath, sourceFilePath, methodSymbol,
                        isSource: true,
                        isSink: false,
                        matchedPatterns: matched,
                        category: matched.FirstOrDefault()?.Category,
                        symbol: parameter.ToDisplayString(),
                        typeName: Normalize(parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
                        code: parameter.Name);
                    if (ForwardedHeaders.HeaderOf(matched[0]) is { } parameterForwardedHeader)
                    {
                        node.Properties[ForwardedHeaders.HeaderProperty] = parameterForwardedHeader;
                    }

                    _taintedSymbols[SymbolKey(parameter)] = new TaintTrace([node.Id], matched.SelectMany(pattern => pattern.TaintKinds.Count > 0 ? pattern.TaintKinds : [pattern.Category ?? "user-input"]).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), []);
                    continue;
                }

                // Framework entry points taint their bound parameters: a controller action's plain
                // string id, an rpc request message, a hub method argument. These are symbol-anchored
                // seeds from the framework providers, not name matches.
                if (_frameworkSeeds?.Find(Path.GetFileName(sourceFilePath), methodSymbol, parameter.Name) is not { } seed)
                {
                    continue;
                }

                var seedNode = graph.AddNode("Source", parameter.Name, syntax, model, basePath, sourceFilePath, methodSymbol,
                    isSource: true,
                    isSink: false,
                    matchedPatterns: [],
                    category: seed.TaintKind,
                    symbol: parameter.ToDisplayString(),
                    typeName: Normalize(parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
                    code: parameter.Name);
                _taintedSymbols[SymbolKey(parameter)] = new TaintTrace([seedNode.Id], [seed.TaintKind, seed.BindingSource], []);
            }
        }

        private IEnumerable<DataFlowPattern> MatchParameterSource(IParameterSymbol parameter, IMethodSymbol methodSymbol)
        {
            // [FromHeader(Name = "X-Forwarded-For")] binds straight from the forwarded header:
            // the forwarded pattern is yielded first, so the parameter is proxy-derived, not http.
            if (ForwardedHeaders.FromHeaderParameterSource(parameter) is { } forwardedHeaderParameter)
            {
                yield return forwardedHeaderParameter;
            }

            var parameterText = $"{parameter.Name} {Normalize(parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))}";
            foreach (var pattern in _patternIndex.SourceParameters.Where(p => PatternMatches(parameter.Name, p) || PatternMatches(parameterText, p)))
            {
                yield return pattern;
            }

            if (TransparencyBuilder.IsCliEntryPointName(methodSymbol.Name) && parameter.Name.Equals("args", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var pattern in _patternIndex.SourceParameters.Where(p => PatternMatches("Main", p)))
                {
                    yield return pattern;
                }
            }

            var methodAttributes = methodSymbol.GetAttributes().Concat(parameter.GetAttributes()).Select(a => a.AttributeClass?.Name ?? string.Empty).ToList();
            foreach (var pattern in _patternIndex.SourceAttributes.Where(p => methodAttributes.Any(attribute => PatternMatches(attribute, p))))
            {
                yield return pattern;
            }

            var parameterType = Normalize(parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            foreach (var pattern in _patternIndex.SourceTypes.Where(p => PatternMatches(parameterType, p)))
            {
                yield return pattern;
            }
        }

        private void AssignSymbol(ISymbol symbol, IOperation value, SyntaxNode syntax, string edgeKind)
        {
            ForgetReceiver(SymbolKey(symbol));
            PropagateConstruction(SymbolKey(symbol), value);
            if (GetTaint(value) is not { } taint)
            {
                _taintedSymbols.Remove(SymbolKey(symbol));
                return;
            }

            var valueText = _patternIndex.SinkCodeLike.Count == 0 ? null : SyntaxText(value.Syntax);
            var matchedSinkPatterns = valueText is null ? [] : MatchCode(valueText, SinkCodeFor(value)).ToList();
            if (matchedSinkPatterns.Count > 0)
            {
                var sinkNode = graph.AddNode("Sink", GetOperationName(value), value, model, basePath, sourceFilePath, _currentMethod,
                    isSource: false,
                    isSink: true,
                    matchedPatterns: matchedSinkPatterns,
                    category: matchedSinkPatterns.FirstOrDefault()?.Category,
                    symbol: GetOperationSymbol(value),
                    typeName: Normalize(value.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty),
                    code: valueText);
                graph.AddEdges(taint.LastSteps, sinkNode.Id, "SinkExpression", value.Syntax, sourceFilePath, symbol.Name);
                graph.AddSlice(taint, sinkNode, matchedSinkPatterns.FirstOrDefault(), valueText, 0);
            }

            var assignmentNode = graph.AddNode("Assignment", symbol.Name, syntax, model, basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null, symbol: symbol.ToDisplayString(), typeName: GetSymbolType(symbol), code: SyntaxText(syntax));
            graph.AddEdges(taint.LastSteps, assignmentNode.Id, edgeKind, syntax, sourceFilePath, symbol.Name);
            _taintedSymbols[SymbolKey(symbol)] = taint.Append(assignmentNode.Id);
        }

        private void AssignTarget(IOperation target, IOperation value, SyntaxNode syntax, string edgeKind)
        {
            MarkHardenedAssignment(target, value);
            if (GetReferencedSymbol(Strip(target)) is { } receiverSymbol && Strip(target) is not IPropertyReferenceOperation { Property.IsIndexer: true })
            {
                ForgetReceiver(SymbolKey(receiverSymbol));
                PropagateConstruction(SymbolKey(receiverSymbol), value);
            }

            var taint = GetTaint(value);
            AssignTargetTaint(target, taint, syntax, edgeKind);
            // A setter with a body stores `value` into backing members a later call may read.
            if (taint is not null && Strip(target) is IPropertyReferenceOperation { Property: { IsIndexer: false, SetMethod: { } setter } } property)
            {
                ApplyMemberWrites(setter, ReceiverKeyFor(property.Instance), [taint], syntax);
            }
        }

        private void AssignTargetTaint(IOperation target, TaintTrace? valueTaint, SyntaxNode syntax, string edgeKind)
        {
            // Element/indexer stores (`arr[i] = tainted`, `dict[key] = tainted`) taint the
            // container so later reads stay tainted. Ordinary property stores do NOT, member
            // taint keys keep field sensitivity (obj.Safe = x must not taint obj.Secret).
            if (ContainerOf(target) is { } container && GetReferencedSymbol(container) is { } containerSymbol && valueTaint is { } containerTaint && TaintKey(container) is { } containerKey)
            {
                var elementStoreNode = graph.AddNode("Assignment", containerSymbol.Name, syntax, model, basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null, symbol: containerSymbol.ToDisplayString(), typeName: GetSymbolType(containerSymbol), code: SyntaxText(syntax));
                graph.AddEdges(containerTaint.LastSteps, elementStoreNode.Id, "ElementStore", syntax, sourceFilePath, containerSymbol.Name);
                _taintedSymbols[containerKey] = containerTaint.Append(elementStoreNode.Id);
            }

            var symbol = GetReferencedSymbol(target);
            if (symbol is null)
            {
                return;
            }

            var taintKey = TaintKey(target) ?? SymbolKey(symbol);
            var isMemberStore = Strip(target) is IFieldReferenceOperation or IPropertyReferenceOperation { Property.IsIndexer: false };
            if (valueTaint is not { } taint)
            {
                _taintedSymbols.Remove(taintKey);
                if (taintKey != SymbolKey(symbol)) _taintedSymbols.Remove(SymbolKey(symbol));
                if (isMemberStore && taintKey.Contains('@', StringComparison.Ordinal))
                {
                    MarkMember(taintKey, clean: true);
                }

                return;
            }

            if (isMemberStore && taintKey.Contains('@', StringComparison.Ordinal))
            {
                MarkMember(taintKey, clean: false);
            }

            var assignmentNode = graph.AddNode("Assignment", symbol.Name, syntax, model, basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null, symbol: symbol.ToDisplayString(), typeName: GetSymbolType(symbol), code: SyntaxText(syntax));
            if (taint.TaintKinds.Count > 0) assignmentNode.Properties["taintKinds"] = string.Join(',', taint.TaintKinds);
            if (taint.FieldPaths.Count > 0) assignmentNode.Properties["fieldPaths"] = string.Join(',', taint.FieldPaths);
            graph.AddEdges(taint.LastSteps, assignmentNode.Id, edgeKind, syntax, sourceFilePath, symbol.Name);
            _taintedSymbols[taintKey] = taint.Append(assignmentNode.Id).WithFieldPath(TaintKey(target));
        }

        /// <summary>Records that a member key now holds taint (or a clean value), indexed by its receiver.</summary>
        private void MarkMember(string memberKey, bool clean)
        {
            if (clean)
            {
                _cleanMembers.Add(memberKey);
            }
            else
            {
                _cleanMembers.Remove(memberKey);
            }

            var at = memberKey.IndexOf('@', StringComparison.Ordinal);
            if (at < 0)
            {
                return;
            }

            var receiver = memberKey[(at + 1)..];
            if (!_memberKeysByReceiver.TryGetValue(receiver, out var keys))
            {
                _memberKeysByReceiver[receiver] = keys = new HashSet<string>(StringComparer.Ordinal);
            }

            keys.Add(memberKey);
        }

        /// <summary>A receiver that is assigned a new object loses what was known about the members of the old one.</summary>
        private void ForgetReceiver(string receiverKey)
        {
            if (!_memberKeysByReceiver.Remove(receiverKey, out var keys))
            {
                return;
            }

            foreach (var key in keys)
            {
                _taintedSymbols.Remove(key);
                _cleanMembers.Remove(key);
            }
        }

        private void SetMemberTaint(string memberKey, TaintTrace taint, string name, IOperation at, SyntaxNode syntax, string edgeKind)
        {
            var node = graph.AddNode("Assignment", name, at, model, basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null, symbol: memberKey, code: SyntaxText(syntax));
            graph.AddEdges(taint.LastSteps, node.Id, edgeKind, syntax, sourceFilePath, name);
            _taintedSymbols[memberKey] = taint.Append(node.Id).WithFieldPath(memberKey);
            MarkMember(memberKey, clean: false);
        }

        /// <summary>
        ///     The receiver key member taint keys use: <c>this</c> for the containing instance, the
        ///     symbol of a variable, field or property, and for an object created inline
        ///     (<c>new Runner(input).Go()</c>) a key of its own, filled from its constructor and
        ///     initializer first.
        /// </summary>
        private string? ReceiverKeyFor(IOperation? instance)
        {
            if (instance is null)
            {
                return null;
            }

            var stripped = Strip(instance);
            switch (stripped)
            {
                case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }:
                    return "this";
                case IObjectCreationOperation creation:
                    var inlineKey = $"new@{creation.Syntax.SpanStart}";
                    PropagateConstruction(inlineKey, creation);
                    return inlineKey;
                default:
                    return GetReferencedSymbol(stripped) is { } symbol ? SymbolKey(symbol) : null;
            }
        }

        /// <summary>The taint key of a summarized member on a receiver; a static member needs none.</summary>
        private static string? MemberKeyAt(string member, string? receiverKey) =>
            member.StartsWith(GlobalMemberPrefix, StringComparison.Ordinal) ? member[GlobalMemberPrefix.Length..]
            : receiverKey is null ? null
            : $"{member}@{receiverKey}";

        private static string MemberDisplayName(string member)
        {
            var name = member.StartsWith(GlobalMemberPrefix, StringComparison.Ordinal) ? member[GlobalMemberPrefix.Length..] : member;
            var space = name.LastIndexOf(' ');
            if (space >= 0)
            {
                name = name[(space + 1)..];
            }

            var dot = name.LastIndexOf('.');
            return dot >= 0 ? name[(dot + 1)..] : name;
        }

        /// <summary>
        ///     A call that stores its arguments into its receiver (a constructor, a setter,
        ///     <c>runner.Set(input)</c>) taints those members at the call site, so a later call
        ///     reading them into a sink (<c>runner.Go()</c>) is a flow. The taints are indexed by
        ///     parameter ordinal, so named and reordered arguments land on the right member.
        /// </summary>
        private void ApplyMemberWrites(IMethodSymbol method, string? receiverKey, IReadOnlyList<TaintTrace?> taintsByOrdinal, SyntaxNode syntax, IOperation? at = null)
        {
            if (!TryGetSummary(method, out var summary) || summary.MemberWrites.Count == 0)
            {
                return;
            }

            foreach (var (ordinal, members) in summary.MemberWrites)
            {
                if (ordinal >= taintsByOrdinal.Count || taintsByOrdinal[ordinal] is not { } taint)
                {
                    continue;
                }

                foreach (var member in members)
                {
                    if (MemberKeyAt(member, receiverKey) is { } key && at is not null)
                    {
                        SetMemberTaint(key, taint, MemberDisplayName(member), at, syntax, "MemberWrite");
                    }
                    else if (MemberKeyAt(member, receiverKey) is { } plainKey)
                    {
                        _taintedSymbols[plainKey] = taint.WithFieldPath(plainKey);
                        MarkMember(plainKey, clean: false);
                    }
                }
            }
        }

        private List<TaintTrace?> TaintsByOrdinal(IMethodSymbol method, IEnumerable<CallArgument> arguments)
        {
            var taints = new List<TaintTrace?>(new TaintTrace?[method.Parameters.Length]);
            foreach (var argument in arguments)
            {
                if (argument.Index < taints.Count)
                {
                    taints[argument.Index] = Combine([taints[argument.Index], GetTaint(argument.Value)]);
                }
            }

            return taints;
        }

        /// <summary>
        ///     What constructing an object stores into it, under the receiver it is assigned to:
        ///     the constructor's member writes, a primary constructor's captured parameters (and a
        ///     record's positional properties), and the object initializer's members, field by
        ///     field, so <c>new Options { Name = input, Mode = "x" }</c> taints <c>Name</c> and
        ///     leaves <c>Mode</c> clean.
        /// </summary>
        private void PropagateConstruction(string receiverKey, IOperation value)
        {
            if (Strip(value) is not IObjectCreationOperation creation)
            {
                return;
            }

            if (creation.Constructor is { } constructor)
            {
                var taints = TaintsByOrdinal(constructor, BoundArguments(creation.Arguments));
                ApplyMemberWrites(constructor, receiverKey, taints, creation.Syntax, creation);
                if (IsPrimaryConstructor(constructor))
                {
                    foreach (var parameter in constructor.Parameters)
                    {
                        if (taints[parameter.Ordinal] is not { } taint)
                        {
                            continue;
                        }

                        SetMemberTaint($"{MemberName(parameter)}@{receiverKey}", taint, parameter.Name, creation, creation.Syntax, "PrimaryConstructorCapture");
                        if (constructor.ContainingType.IsRecord && constructor.ContainingType.GetMembers(parameter.Name).OfType<IPropertySymbol>().FirstOrDefault() is { } positional)
                        {
                            SetMemberTaint($"{MemberName(positional)}@{receiverKey}", taint, positional.Name, creation, creation.Syntax, "PrimaryConstructorCapture");
                        }
                    }
                }
            }

            if (creation.Initializer is { } initializer)
            {
                PropagateInitializer(receiverKey, initializer);
            }
        }

        private static bool IsPrimaryConstructor(IMethodSymbol constructor) =>
            constructor.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax);

        private void PropagateInitializer(string receiverKey, IObjectOrCollectionInitializerOperation initializer)
        {
            foreach (var element in initializer.Initializers)
            {
                switch (element)
                {
                    case ISimpleAssignmentOperation assignment when Strip(assignment.Target) is IMemberReferenceOperation member && member is not IPropertyReferenceOperation { Property.IsIndexer: true }:
                        var memberKey = member.Member.IsStatic ? SymbolKey(member.Member) : $"{SymbolKey(member.Member)}@{receiverKey}";
                        if (GetTaint(assignment.Value) is { } taint)
                        {
                            SetMemberTaint(memberKey, taint, member.Member.Name, assignment, assignment.Syntax, "InitializerStore");
                            if (member is IPropertyReferenceOperation { Property.SetMethod: { } setter })
                            {
                                ApplyMemberWrites(setter, receiverKey, [taint], assignment.Syntax, assignment);
                            }
                        }
                        else
                        {
                            _taintedSymbols.Remove(memberKey);
                            MarkMember(memberKey, clean: true);
                        }

                        // A nested object is read back as receiver.Member.Inner, keyed by Member.
                        PropagateConstruction(SymbolKey(member.Member), assignment.Value);
                        break;
                    case IMemberInitializerOperation { InitializedMember: IMemberReferenceOperation nestedMember, Initializer: { } nested }:
                        PropagateInitializer(SymbolKey(nestedMember.Member), nested);
                        break;
                }
            }
        }

        /// <summary>
        ///     The values an object or collection initializer puts into the object, for the taint
        ///     of the object as a whole: <c>Process.Start(new ProcessStartInfo { FileName = input })</c>
        ///     passes a tainted object even though the constructor took no argument.
        /// </summary>
        private IEnumerable<TaintTrace?> InitializerTaints(IObjectOrCollectionInitializerOperation? initializer)
        {
            if (initializer is null)
            {
                yield break;
            }

            foreach (var element in initializer.Initializers)
            {
                switch (element)
                {
                    case ISimpleAssignmentOperation assignment:
                        yield return GetTaint(assignment.Value);
                        break;
                    case IMemberInitializerOperation nested:
                        foreach (var taint in InitializerTaints(nested.Initializer))
                        {
                            yield return taint;
                        }

                        break;
                    case IInvocationOperation add:
                        foreach (var argument in add.Arguments)
                        {
                            yield return GetTaint(argument.Value);
                        }

                        break;
                    default:
                        yield return GetTaint(element);
                        break;
                }
            }
        }

        /// <summary>
        ///     A call whose callee reads receiver members into a sink (<c>runner.Go()</c> after
        ///     <c>runner.Set(input)</c>, or <c>new Service(input).Run()</c> over a primary
        ///     constructor) reaches that sink when the receiver holds taint in one of them.
        /// </summary>
        private void ProcessReceiverMemberSink(IInvocationOperation operation)
        {
            if (!TryGetSummary(operation.TargetMethod, out var summary) || summary.ReceiverSinkMembers.Count == 0)
            {
                return;
            }

            var receiverKey = ReceiverKeyFor(operation.Instance);
            var taint = Combine(summary.ReceiverSinkMembers
                .Select(member => MemberKeyAt(member, receiverKey))
                .Select(key => key is not null && _taintedSymbols.TryGetValue(key, out var memberTaint) ? memberTaint : null));
            var category = summary.SinkCategories.FirstOrDefault() ?? "interprocedural";
            if (taint is null || SuppressedAtSink(taint, category, operation.Syntax))
            {
                return;
            }

            var summaryPattern = new DataFlowPattern
            {
                Target = DataFlowPatternTarget.Sink,
                Kind = DataFlowPatternKind.Method,
                Pattern = DescribeSymbol(operation.TargetMethod),
                Category = category,
                Description = "Sink reached through a receiver member in a summarized callee"
            };
            var sinkNode = graph.AddNode("Sink", operation.TargetMethod.Name, operation, model, basePath, sourceFilePath, _currentMethod,
                isSource: false,
                isSink: true,
                matchedPatterns: [summaryPattern],
                category: category,
                symbol: DescribeSymbol(operation.TargetMethod),
                typeName: Normalize(operation.TargetMethod.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
                code: SyntaxText(operation.Syntax));
            sinkNode.Properties["summaryMethod"] = summary.Method;
            sinkNode.Properties["sinkMethodId"] = Dosai.FormatMethodSignature(operation.TargetMethod);
            graph.AddEdges(taint.LastSteps, sinkNode.Id, "InterproceduralSink", operation.Syntax, sourceFilePath, "receiver");
            graph.AddSlice(taint, sinkNode, summaryPattern, operation.Instance is null ? SyntaxText(operation.Syntax) : SyntaxText(operation.Instance.Syntax), -1);
        }

        /// <summary>
        ///     What a call's or property's return carries beyond its arguments: a source the
        ///     callee returns (a wrapper over <c>Console.ReadLine</c> or a request read), and the
        ///     receiver members the callee returns, read on this receiver or, for a member another
        ///     method assigned from a source, minted as that source.
        /// </summary>
        private TaintTrace? SummarizedReturnTaint(IMethodSymbol method, IOperation? instance, IOperation at)
        {
            if (!TryGetSummary(StaticForm(method), out var summary) || ReturnsDecisionOnly(method))
            {
                return null;
            }

            var traces = new List<TaintTrace?>();
            if (summary.ReturnSourceCategories.Count > 0)
            {
                traces.Add(MintSource(at, summary.Method, summary.ReturnSourceCategories, "Return value of a callee that returns a source", confidence: summary.ReturnSourceConfidence));
            }

            if (summary.ReturnMembers.Count > 0)
            {
                var receiverKey = ReceiverKeyFor(instance);
                foreach (var member in summary.ReturnMembers)
                {
                    if (MemberKeyAt(member, receiverKey) is { } key && _taintedSymbols.TryGetValue(key, out var memberTaint))
                    {
                        traces.Add(memberTaint);
                    }
                    else if (memberFacts is not null && memberFacts.SourceCategories.TryGetValue(member, out var categories))
                    {
                        traces.Add(MintSource(at, member, categories, "Member assigned from a source and returned by the callee", confidence: memberFacts.SourceConfidence.GetValueOrDefault(member, "Medium")));
                    }
                }
            }

            if (Combine(traces) is not { } combined)
            {
                return null;
            }

            var node = graph.AddNode("CallSummary", method.Name, at, model, basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null, symbol: DescribeSymbol(method), typeName: Normalize(at.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty), code: SyntaxText(at.Syntax));
            graph.AddEdges(combined.LastSteps, node.Id, "InterproceduralReturn", at.Syntax, sourceFilePath, method.Name);
            return combined.Append(node.Id);
        }

        private TaintTrace MintSource(IOperation at, string origin, IReadOnlyList<string> categories, string description, SyntaxNode? locationAnchor = null, IMethodSymbol? methodOverride = null, string? originFilePath = null, string? confidence = null)
        {
            var pattern = new DataFlowPattern
            {
                Target = DataFlowPatternTarget.Source,
                Kind = DataFlowPatternKind.Method,
                Pattern = origin,
                Category = categories[0],
                // The originating match's confidence, so a source minted for a summarized return
                // or a member fact keeps demoting the slices it starts (issue #167).
                Confidence = confidence ?? "Medium",
                Description = description
            };
            // An origin-carrying member fact mints at the initializer that assigned it, exactly
            // where the IL pass places the flow, under the owner constructor's method id
            // (issue #131); everything else mints at the read in the reading method.
            var syntax = locationAnchor ?? at.Syntax;
            var sourceNode = graph.AddNode("Source", GetOperationName(at), syntax, model, basePath, originFilePath ?? sourceFilePath, methodOverride ?? _currentMethod,
                isSource: true,
                isSink: false,
                matchedPatterns: [pattern],
                category: categories[0],
                symbol: GetOperationSymbol(at),
                typeName: Normalize(at.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty),
                code: SyntaxText(at.Syntax));
            return new TaintTrace([sourceNode.Id], categories.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), []);
        }

        /// <summary>
        ///     The receiver-independent taint of a member read: a member another method assigned
        ///     from a source (a constructor storing <c>Environment.GetEnvironmentVariable</c>), and
        ///     the members a property's getter returns.
        /// </summary>
        private TaintTrace? MemberReadTaint(IOperation operation)
        {
            var (member, instance) = operation switch
            {
                IFieldReferenceOperation field => ((ISymbol?)field.Field, field.Instance),
                IPropertyReferenceOperation { Property.IsIndexer: false } property => (property.Property, property.Instance),
                _ => (null, null)
            };
            if (member is null)
            {
                return null;
            }

            var traces = new List<TaintTrace?>();
            var factKey = member.IsStatic ? GlobalMemberPrefix + MemberName(member) : MemberName(member);
            if (memberFacts is not null && memberFacts.SourceCategories.TryGetValue(factKey, out var categories))
            {
                // A member-initializer origin moves the source node to the initializer (line and
                // file of the assignment), matching the IL pass's placement (issue #131).
                memberFacts.Origins.TryGetValue(factKey, out var origin);
                traces.Add(MintSource(operation, factKey, categories, "Member assigned from a source in another method", origin.Anchor, origin.Owner, origin.FilePath, memberFacts.SourceConfidence.GetValueOrDefault(factKey, "Medium")));
            }

            if (member is IPropertySymbol { GetMethod: { } getter })
            {
                traces.Add(SummarizedReturnTaint(getter, instance, operation));
            }

            return Combine(traces);
        }

        /// <summary>
        ///     The container operation whose element is being written: `arr[i]` → arr, `dict[k]` →
        ///     dict. Only genuine element stores match, plain property writes keep their
        ///     field-sensitive member taint key.
        /// </summary>
        private static IOperation? ContainerOf(IOperation target)
        {
            return Strip(target) switch
            {
                IArrayElementReferenceOperation arrayElement => arrayElement.ArrayReference,
                IPropertyReferenceOperation { Property.IsIndexer: true, Instance: not null } indexer => indexer.Instance,
                _ => null
            };
        }

        /// <summary>
        ///     A tainted collection taints the loop variable, `foreach (var x in tainted)
        ///     Process.Start(x)` previously lost the taint because the loop variable has no
        ///     initializer for VisitVariableDeclarator to observe.
        /// </summary>
        public override void VisitForEachLoop(IForEachLoopOperation operation)
        {
            if (GetTaint(operation.Collection) is { } collectionTaint)
            {
                foreach (var symbol in ForEachLoopVariables(operation.LoopControlVariable))
                {
                    var elementNode = graph.AddNode("Element", symbol.Name, operation.Collection, model, basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null, symbol: symbol.ToDisplayString(), typeName: GetSymbolType(symbol), code: SyntaxText(operation.Collection.Syntax));
                    graph.AddEdges(collectionTaint.LastSteps, elementNode.Id, "Element", operation.Collection.Syntax, sourceFilePath, "element");
                    _taintedSymbols[SymbolKey(symbol)] = collectionTaint.Append(elementNode.Id);
                }
            }

            base.VisitForEachLoop(operation);
        }

        private static IEnumerable<ILocalSymbol> ForEachLoopVariables(IOperation? loopControlVariable)
        {
            // In this Roslyn version the C# loop control variable is a bare declarator; the
            // declaration/group wrappers appear for deconstruction and multi-variable forms.
            var declarators = loopControlVariable switch
            {
                IVariableDeclaratorOperation declarator => [declarator],
                IVariableDeclarationOperation declaration => declaration.Declarators.ToArray(),
                IVariableDeclarationGroupOperation group => group.Declarations.SelectMany(declaration => declaration.Declarators).ToArray(),
                _ => []
            };
            if (declarators.Length == 0 && loopControlVariable is IDeclarationExpressionOperation or ITupleOperation)
            {
                // `foreach (var (key, value) in pairs)`: each deconstructed local takes the
                // element's taint, as a deconstruction of a non-tuple value does.
                return TupleLocals(loopControlVariable);
            }

            return declarators
                .Select(declarator => declarator.Symbol)
                .OfType<ILocalSymbol>();

            static IEnumerable<ILocalSymbol> TupleLocals(IOperation operation) => Strip(operation) switch
            {
                IDeclarationExpressionOperation declaration => TupleLocals(declaration.Expression),
                ITupleOperation tuple => tuple.Elements.SelectMany(TupleLocals),
                ILocalReferenceOperation local => [local.Local],
                _ => []
            };
        }

        /// <summary>
        ///     Pattern matching binds the matched value to fresh locals (`case var message:`,
        ///     `case string message:`, recursive patterns over union cases and positional
        ///     records such as `case Success(var message):`, and list patterns). Those locals
        ///     have no initializer for VisitVariableDeclarator to observe, so without this
        ///     propagation taint stops at the pattern and every sink consuming the extracted
        ///     payload goes unreported. All three matching forms need it: the switch statement,
        ///     the switch expression, and `is` patterns.
        /// </summary>
        public override void VisitSwitch(ISwitchOperation operation)
        {
            if (UnionSwitchAnalysis.Inspect(operation) is { } unionFinding)
            {
                graph.RecordUnionSwitch(unionFinding, sourceFilePath, GetTaint(operation.Value));
            }

            PropagateOperandTaintToPatternVariables(operation.Value, operation.Cases.SelectMany(@case => @case.Clauses.OfType<IPatternCaseClauseOperation>()).Select(clause => clause.Pattern));
            base.VisitSwitch(operation);
        }

        public override void VisitSwitchExpression(ISwitchExpressionOperation operation)
        {
            if (UnionSwitchAnalysis.Inspect(operation) is { } unionFinding)
            {
                graph.RecordUnionSwitch(unionFinding, sourceFilePath, GetTaint(operation.Value));
            }

            PropagateOperandTaintToPatternVariables(operation.Value, operation.Arms.Select(arm => arm.Pattern));
            base.VisitSwitchExpression(operation);
        }

        public override void VisitIsPattern(IIsPatternOperation operation)
        {
            PropagateOperandTaintToPatternVariables(operation.Value, [operation.Pattern]);
            base.VisitIsPattern(operation);
        }

        private void PropagateOperandTaintToPatternVariables(IOperation operand, IEnumerable<IOperation?> patterns)
        {
            if (GetTaint(operand) is not { } operandTaint)
            {
                return;
            }

            foreach (var symbol in patterns.SelectMany(PatternDeclaredSymbols).Distinct<ISymbol>(SymbolEqualityComparer.Default))
            {
                var bindingNode = graph.AddNode("PatternBinding", symbol.Name, operand, model, basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null, symbol: symbol.ToDisplayString(), typeName: GetSymbolType(symbol), code: SyntaxText(operand.Syntax));
                graph.AddEdges(operandTaint.LastSteps, bindingNode.Id, "PatternBinding", operand.Syntax, sourceFilePath, symbol.Name);
                _taintedSymbols[SymbolKey(symbol)] = operandTaint.Append(bindingNode.Id);
            }
        }

        /// <summary>
        ///     Storing a tainted value into a collection taints the collection, so the
        ///     flow survives being read back (values.Add(input); Sink(values[0])). The old bare-Name
        ///     "Add" sanitizer masked exactly this shape; without it the receiver needs the taint.
        /// </summary>
        private void PropagateCollectionMutation(IInvocationOperation operation)
        {
            if (operation.Instance is null)
            {
                return;
            }

            switch (operation.TargetMethod.Name)
            {
                case "Add" or "AddRange" or "Insert" or "Push" or "Enqueue" or "Append" or "Prepend" or "Concat":
                    break;
                default:
                    return;
            }

            var receiverType = Normalize(operation.Instance.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty);
            if (!receiverType.StartsWith("System.Collections", StringComparison.Ordinal) &&
                !receiverType.StartsWith("System.Text", StringComparison.Ordinal) &&
                receiverType != "string" && receiverType != "System.String")
            {
                return;
            }

            var argumentTaint = Combine(operation.Arguments.Select(argument => GetTaint(argument.Value)));
            if (argumentTaint is not null && TaintKey(operation.Instance) is { } receiverKey)
            {
                _taintedSymbols[receiverKey] = argumentTaint;
            }
        }

        /// <summary>
        ///     A copy into a <c>MemoryStream</c> is no file sink, but the stream holds the value
        ///     from then on, as a collection does, so the flow is reported where the stream is
        ///     written out (file.CopyTo(buffer); File.WriteAllBytes(path, buffer.ToArray())).
        /// </summary>
        private void PropagateCopyIntoMemory(IInvocationOperation operation)
        {
            var destination = operation.Arguments.FirstOrDefault(argument => IsCopyDestination(argument.Parameter?.Name))?.Value;
            if (!IsMemoryStream(UnwrappedArgumentType(destination)) ||
                !MatchSymbol(operation.TargetMethod, operation.Syntax, _patternIndex.Sinks).Any(pattern => pattern.SkipInMemoryDestination))
            {
                return;
            }

            if (GetTaint(operation.Instance) is { } copied && TaintKey(destination!) is { } destinationKey)
            {
                _taintedSymbols[destinationKey] = Combine([_taintedSymbols.GetValueOrDefault(destinationKey), copied])!;
            }
        }

        /// <summary>
        ///     `doc.XmlResolver = null;` / `settings.DtdProcessing = DtdProcessing.Prohibit;`
        ///     mark the hardened instance so it is remembered so sinks receiving it later are suppressed.
        /// </summary>
        private void MarkHardenedAssignment(IOperation target, IOperation value)
        {
            if (Strip(target) is not IPropertyReferenceOperation { Property.Name: "XmlResolver" or "DtdProcessing" } propertyReference)
            {
                return;
            }

            var valueText = SyntaxText(value.Syntax);
            var hardened = propertyReference.Property.Name == "XmlResolver"
                ? HardeningMarkerRegex.IsMatch($"XmlResolver = {valueText}")
                : valueText.Contains("Prohibit", StringComparison.Ordinal) || valueText.Contains("Ignore", StringComparison.Ordinal);
            if (!hardened)
            {
                return;
            }

            if (propertyReference.Instance is not null && GetReferencedSymbol(propertyReference.Instance) is { } instanceSymbol)
            {
                _hardenedSymbols.Add(SymbolKey(instanceSymbol));
            }
        }

        /// <summary>True when the operation references a symbol known to be hardened (cross-statement XXE guard).</summary>
        private bool ReferencesHardenedSymbol(IOperation? operation)
        {
            while (operation is not null)
            {
                switch (operation)
                {
                    case ILocalReferenceOperation local:
                        return _hardenedSymbols.Contains(SymbolKey(local.Local));
                    case IParameterReferenceOperation parameter:
                        return _hardenedSymbols.Contains(SymbolKey(parameter.Parameter));
                    case IPropertyReferenceOperation { Instance: not null } property:
                        operation = property.Instance;
                        break;
                    case IFieldReferenceOperation { Instance: not null } field:
                        operation = field.Instance;
                        break;
                    default:
                        return false;
                }
            }

            return false;
        }

        private IReadOnlyList<TaintTrace?> ProcessSink(IOperation operation, IMethodSymbol? targetMethod,
            IReadOnlyList<CallArgument> argumentList, IOperation? receiver)
        {
            if (targetMethod is null)
            {
                return [];
            }

            var argumentTaints = argumentList.Select(argument => GetTaint(argument.Value)).ToList();
            ProcessInterproceduralSink(operation, targetMethod, argumentList, argumentTaints);

            var matchedSinkPatterns = ExcludeInMemoryCopySinks(
                MatchSymbol(targetMethod, operation.Syntax, _patternIndex.Sinks).ToList(),
                CopyDestinationType(argumentList.Select(argument => (argument.Value, argument.Parameter))));
            if (matchedSinkPatterns.Count == 0)
            {
                return argumentTaints;
            }

            var operationText = SyntaxText(operation.Syntax);
            if (IsHardenedSink(operationText, matchedSinkPatterns, argumentList.Select(argument => argument.Value), out var hardening))
            {
                // the sink call carries hardening markers in its own text (e.g.
                // XmlReaderSettings created inline with a nulled resolver) or receives an instance
                // hardened in an earlier statement. The would-be flows are negative evidence.
                foreach (var taint in argumentTaints.Where(taint => taint is not null).Cast<TaintTrace>())
                {
                    graph.RecordSanitizedFlow("SanitizerMatch", taint, [hardening!], operation.Syntax, sourceFilePath);
                }

                return argumentTaints;
            }

            var sinkCategory = matchedSinkPatterns.FirstOrDefault()?.Category;
            if (receiver is not null && IsSinkArgument(matchedSinkPatterns, null) &&
                GetTaint(receiver) is { } receiverTaint &&
                !SuppressedAtSink(receiverTaint, sinkCategory, operation.Syntax))
            {
                var sinkNode = graph.AddNode("Sink", targetMethod.Name, operation, model, basePath, sourceFilePath, _currentMethod,
                    isSource: false,
                    isSink: true,
                    matchedPatterns: matchedSinkPatterns,
                    category: matchedSinkPatterns.FirstOrDefault()?.Category,
                    symbol: DescribeSymbol(targetMethod),
                    typeName: Normalize(targetMethod.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
                    code: operationText);
                graph.AddEdges(receiverTaint.LastSteps, sinkNode.Id, "SinkReceiver", receiver.Syntax, sourceFilePath,
                    "receiver");
                graph.AddSlice(receiverTaint, sinkNode, matchedSinkPatterns.FirstOrDefault(),
                    SyntaxText(receiver.Syntax), -1);
            }

            for (var index = 0; index < argumentList.Count; index++)
            {
                var argument = argumentList[index];
                if (argumentTaints[index] is not { } taint || !IsSinkArgument(matchedSinkPatterns, argument.Parameter) || SuppressedAtSink(taint, sinkCategory, operation.Syntax))
                {
                    continue;
                }

                var sinkNode = graph.AddNode("Sink", targetMethod.Name, operation, model, basePath, sourceFilePath, _currentMethod,
                    isSource: false,
                    isSink: true,
                    matchedPatterns: matchedSinkPatterns,
                    category: matchedSinkPatterns.FirstOrDefault()?.Category,
                    symbol: DescribeSymbol(targetMethod),
                    typeName: Normalize(targetMethod.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
                    code: operationText);
                graph.AddEdges(taint.LastSteps, sinkNode.Id, "SinkArgument", argument.Syntax, sourceFilePath, argument.Parameter?.Name ?? $"arg{index}");
                graph.AddSlice(taint, sinkNode, matchedSinkPatterns.FirstOrDefault(), SyntaxText(argument.Syntax), index);
            }

            return argumentTaints;
        }

        private void ProcessInterproceduralSink(IOperation operation, IMethodSymbol targetMethod, IReadOnlyList<CallArgument> arguments, IReadOnlyList<TaintTrace?> argumentTaints)
        {
            if (!TryGetSummary(targetMethod, out var summary) || summary.SinkParameterIndexes.Count == 0)
            {
                return;
            }

            for (var position = 0; position < arguments.Count; position++)
            {
                var argument = arguments[position];
                if (!summary.SinkParameterIndexes.Contains(argument.Index))
                {
                    continue;
                }

                if (arguments.Any(destination => summary.MemoryDestinationParameterIndexes.Contains(destination.Index) && IsMemoryStream(UnwrappedArgumentType(destination.Value))))
                {
                    // The callee copies into the destination this call site supplies: a
                    // MemoryStream there writes no file, so the summarized sink does not fire.
                    continue;
                }

                var category = summary.SinkCategories.FirstOrDefault() ?? "interprocedural";
                if (argumentTaints[position] is not { } taint || SuppressedAtSink(taint, category, operation.Syntax))
                {
                    continue;
                }

                var summaryPattern = new DataFlowPattern
                {
                    Target = DataFlowPatternTarget.Sink,
                    Kind = DataFlowPatternKind.Method,
                    Pattern = DescribeSymbol(targetMethod),
                    Category = category,
                    Description = "Sink reached through a summarized callee"
                };
                var sinkNode = graph.AddNode("Sink", targetMethod.Name, operation, model, basePath, sourceFilePath, _currentMethod,
                    isSource: false,
                    isSink: true,
                    matchedPatterns: [summaryPattern],
                    category: category,
                    symbol: DescribeSymbol(targetMethod),
                    typeName: Normalize(targetMethod.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
                    code: SyntaxText(operation.Syntax));
                sinkNode.Properties["summaryMethod"] = summary.Method;
                // The concrete sink frame (the summarized callee that reaches the real sink) in
                // GenerateMethodSignature form, so exploit chains can path all the way to it.
                sinkNode.Properties["sinkMethodId"] = Dosai.FormatMethodSignature(targetMethod);
                graph.AddEdges(taint.LastSteps, sinkNode.Id, "InterproceduralSink", argument.Syntax, sourceFilePath, argument.Parameter?.Name ?? $"arg{argument.Index}");
                graph.AddSlice(taint, sinkNode, summaryPattern, SyntaxText(argument.Syntax), argument.Index);
            }
        }

        /// <summary>
        ///     A flow a category-scoped sanitizer already neutralized for this sink's category
        ///     ends here as negative evidence.
        /// </summary>
        private bool SuppressedAtSink(TaintTrace taint, string? sinkCategory, SyntaxNode syntax)
        {
            if (!taint.IsSanitizedFor(sinkCategory))
            {
                return false;
            }

            var sanitizers = taint.Sanitizers?.Where(pattern => pattern.SanitizesCategories.Contains(sinkCategory!, StringComparer.OrdinalIgnoreCase)).ToList();
            if (sanitizers is { Count: > 0 })
            {
                graph.RecordSanitizedFlow("SanitizerMatch", taint, sanitizers, syntax, sourceFilePath);
            }

            return true;
        }

        private bool TryGetSummary(IMethodSymbol method, out DataFlowMethodSummary summary)
        {
            if (summaries.TryGetValue(DescribeSymbol(method), out summary!))
            {
                return true;
            }

            if (summaries.TryGetValue(DescribeSymbol(method.OriginalDefinition), out summary!))
            {
                return true;
            }

            summary = null!;
            return false;
        }

        private List<DataFlowPattern> MatchSanitizers(IOperation operation)
        {
            var matches = new List<DataFlowPattern>();
            if (operation is IInvocationOperation invocation)
            {
                matches.AddRange(MatchSymbol(invocation.TargetMethod, operation.Syntax, _patternIndex.Sanitizers));
            }

            if (operation is IObjectCreationOperation { Constructor: not null } objectCreation)
            {
                matches.AddRange(MatchSymbol(objectCreation.Constructor, operation.Syntax, _patternIndex.Sanitizers));
            }

            if (_patternIndex.SanitizerCodeLike.Count > 0)
            {
                matches.AddRange(MatchCode(SyntaxText(operation.Syntax), _patternIndex.SanitizerCodeLike));
            }

            return matches;
        }

        /// <summary>
        ///     Applies matched sanitizer patterns to a trace. A sanitizer with an empty
        ///     <see cref="DataFlowPattern.RemovesTaintKinds"/> keeps the historic remove-all
        ///     semantics; a sanitizer that names kinds (e.g. RandomNumberGenerator removes only
        ///     "insecure-random") strips exactly those kinds and lets the rest keep flowing.
        ///     Returns the surviving trace, or null when the flow is fully sanitized.
        /// </summary>
        private static TaintTrace? ApplySanitizers(List<DataFlowPattern> sanitizerPatterns, TaintTrace trace)
        {
            if (sanitizerPatterns.Any(pattern => pattern.RemovesTaintKinds.Count == 0 && pattern.SanitizesCategories.Count == 0))
            {
                return null;
            }

            // Category-scoped sanitizers (HtmlEncode neutralizes XSS, not command injection) keep
            // the flow live and mark it; the sink of a neutralized category records the negative
            // evidence and reports nothing.
            var scoped = sanitizerPatterns.Where(pattern => pattern.SanitizesCategories.Count > 0).ToList();
            if (scoped.Count > 0)
            {
                trace = trace with
                {
                    SanitizedFor = (trace.SanitizedFor ?? []).Concat(scoped.SelectMany(pattern => pattern.SanitizesCategories)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    Sanitizers = (trace.Sanitizers ?? []).Concat(scoped).Distinct().ToList()
                };
            }

            var removed = sanitizerPatterns.SelectMany(pattern => pattern.RemovesTaintKinds).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (removed.Count == 0)
            {
                return trace;
            }

            if (trace.TaintKinds.Count == 0 || trace.TaintKinds.All(kind => removed.Contains(kind)))
            {
                return null;
            }

            var kept = trace.TaintKinds.Where(kind => !removed.Contains(kind)).ToList();
            return kept.Count == trace.TaintKinds.Count ? trace : trace with { TaintKinds = kept };
        }

        private TaintTrace? FindExistingTaint(IOperation operation)
        {
            if (TaintKey(operation) is { } operationKey && _taintedSymbols.TryGetValue(operationKey, out var operationTaint))
            {
                return operationTaint;
            }

            if (GetReferencedSymbol(operation) is { } existingSymbol && _taintedSymbols.TryGetValue(SymbolKey(existingSymbol), out var existing))
            {
                return existing;
            }

            return null;
        }

        /// <summary>
        ///     The would-be flow through a sanitized expression: the taint of the sanitizer call's own
        ///     arguments/receiver. Only used for SanitizerMatch negative evidence, never returned as a
        ///     live flow.
        /// </summary>
        private TaintTrace? GetTaintThroughChildrenForSanitizerEvidence(IOperation operation) => operation switch
        {
            IInvocationOperation invocation => Combine(invocation.Arguments.Select(argument => GetTaint(argument.Value)).Append(GetTaint(invocation.Instance))),
            IObjectCreationOperation creation => Combine(creation.Arguments.Select(argument => GetTaint(argument.Value))),
            _ => Combine(operation.ChildOperations.Select(GetTaint))
        };

        private IEnumerable<string> GetSanitizedGuardKeys(IOperation condition, bool whenConditionIsTrue)
        {
            condition = StripGuardWrappers(condition);
            if (ImpliedBooleanOperand(condition, whenConditionIsTrue) is { } comparison)
            {
                if (comparison.Value is { } impliedValue)
                {
                    foreach (var key in GetSanitizedGuardKeys(comparison.Operand, impliedValue))
                    {
                        yield return key;
                    }
                }
                yield break;
            }

            if (condition is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } negated)
            {
                foreach (var key in GetSanitizedGuardKeys(negated.Operand, !whenConditionIsTrue))
                {
                    yield return key;
                }
                yield break;
            }

            if (condition is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.And } andOperation)
            {
                if (whenConditionIsTrue)
                {
                    foreach (var key in GetSanitizedGuardKeys(andOperation.LeftOperand, true).Concat(GetSanitizedGuardKeys(andOperation.RightOperand, true))) yield return key;
                }
                yield break;
            }

            if (condition is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr or BinaryOperatorKind.Or } orOperation)
            {
                if (!whenConditionIsTrue)
                {
                    foreach (var key in GetSanitizedGuardKeys(orOperation.LeftOperand, false).Concat(GetSanitizedGuardKeys(orOperation.RightOperand, false))) yield return key;
                }
                else
                {
                    var left = GetSanitizedGuardKeys(orOperation.LeftOperand, true).ToHashSet(StringComparer.Ordinal);
                    foreach (var key in GetSanitizedGuardKeys(orOperation.RightOperand, true).Where(left.Contains)) yield return key;
                }
                yield break;
            }

            if (whenConditionIsTrue && condition is IInvocationOperation invocation && MatchSymbol(invocation.TargetMethod, invocation.Syntax, _patternIndex.Sanitizers).Any())
            {
                foreach (var argument in invocation.Arguments)
                {
                    if (TaintKey(argument.Value) is { } key)
                    {
                        yield return key;
                    }
                    if (GetReferencedSymbol(argument.Value) is { } symbol)
                    {
                        yield return SymbolKey(symbol);
                    }
                }
            }
        }

        private static IOperation StripGuardWrappers(IOperation condition)
        {
            while (true)
            {
                condition = Strip(condition);
                switch (condition)
                {
                    case IParenthesizedOperation parenthesized:
                        condition = parenthesized.Operand;
                        break;
                    case IAwaitOperation awaited:
                        condition = awaited.Operation;
                        break;
                    case IConditionalAccessOperation conditionalAccess:
                        condition = conditionalAccess.WhenNotNull;
                        break;
                    default:
                        if (ReceiverOfAResultRead(condition) is not { } receiver)
                        {
                            return condition;
                        }

                        condition = receiver;
                        break;
                }
            }
        }

        private static IOperation? ReceiverOfAResultRead(IOperation operation) => operation switch
        {
            IInvocationOperation { Instance: { } task, TargetMethod: { Name: "ConfigureAwait" or "GetAwaiter" or "GetResult" } method } when IsTaskMember(method) => task,
            IPropertyReferenceOperation { Instance: { } task, Property: { Name: "Result" } property } when IsTaskMember(property) => task,
            IInvocationOperation { Instance: { } nullable, Arguments.Length: 0, TargetMethod: { Name: "GetValueOrDefault" } method } when IsNullableMember(method) => nullable,
            IPropertyReferenceOperation { Instance: { } nullable, Property: { Name: "Value" } property } when IsNullableMember(property) => nullable,
            _ => null
        };

        private static bool IsTaskMember(ISymbol member) =>
            member.ContainingNamespace?.ToDisplayString() is "System.Threading.Tasks" or "System.Runtime.CompilerServices";

        private static bool IsNullableMember(ISymbol member) =>
            member.ContainingType?.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;

        private static (IOperation Operand, bool? Value)? ImpliedBooleanOperand(IOperation condition, bool whenConditionIsTrue)
        {
            if (condition is ICoalesceOperation coalesce && BooleanConstant(coalesce.WhenNull) is { } whenNull)
            {
                return (coalesce.Value, whenNull == whenConditionIsTrue ? null : whenConditionIsTrue);
            }

            (IOperation Operand, bool Constant, bool IsEquality)? comparison = condition switch
            {
                IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } binary when BooleanConstant(binary.RightOperand) is { } right =>
                    (binary.LeftOperand, right, binary.OperatorKind == BinaryOperatorKind.Equals),
                IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } binary when BooleanConstant(binary.LeftOperand) is { } left =>
                    (binary.RightOperand, left, binary.OperatorKind == BinaryOperatorKind.Equals),
                IIsPatternOperation { Pattern: IConstantPatternOperation constant } isPattern when BooleanConstant(constant.Value) is { } value =>
                    (isPattern.Value, value, true),
                IIsPatternOperation { Pattern: INegatedPatternOperation { Pattern: IConstantPatternOperation constant } } isPattern when BooleanConstant(constant.Value) is { } value =>
                    (isPattern.Value, value, false),
                _ => null
            };
            if (comparison is not { } known)
            {
                return null;
            }

            if (known.IsEquality == whenConditionIsTrue)
            {
                return (known.Operand, known.Constant);
            }

            return (known.Operand, IsNullableBoolean(known.Operand) ? null : !known.Constant);
        }

        private static bool? BooleanConstant(IOperation operation) =>
            Strip(operation).ConstantValue is { HasValue: true, Value: bool value } ? value : null;

        private static bool IsNullableBoolean(IOperation operation) =>
            operation.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };

        /// <summary>
        ///     Paired hardening: a sink invocation is suppressed when its text matches a
        ///     "<c>&lt;category&gt;-hardening</c>" sanitizer marker (spacing-tolerant) or when any of
        ///     its arguments (or the receiver) references an instance hardened in an earlier
        ///     statement, the idiomatic `settings.XmlResolver = null;` form.
        /// </summary>
        private bool IsHardenedSink(string operationText, List<DataFlowPattern> matchedSinkPatterns, IEnumerable<IOperation> argumentValues, out DataFlowPattern? hardening)
        {
            hardening = null;
            foreach (var sinkCategory in matchedSinkPatterns.Select(pattern => pattern.Category).Where(category => !string.IsNullOrWhiteSpace(category)).Distinct(StringComparer.Ordinal))
            {
                if (!_patternIndex.HardeningSanitizersByCategory.TryGetValue(sinkCategory!, out var candidates))
                {
                    continue;
                }

                foreach (var sanitizer in candidates)
                {
                    if (PatternMatches(operationText, sanitizer))
                    {
                        hardening = sanitizer;
                        return true;
                    }
                }

                if (argumentValues.Any(ReferencesHardenedSymbol))
                {
                    hardening = new DataFlowPattern
                    {
                        Target = DataFlowPatternTarget.Sanitizer,
                        Kind = DataFlowPatternKind.Code,
                        Pattern = "hardened Xml settings instance (cross-statement)",
                        Category = $"{sinkCategory}-hardening",
                        Description = "XmlReaderSettings/XmlDocument hardened in an earlier statement"
                    };
                    return true;
                }
            }

            return false;
        }

        /// <summary>The code-like sinks a call may be judged by, its unresolved-only ones included only when it binds nothing.</summary>
        private IEnumerable<DataFlowPattern> SinkCodeFor(IOperation? operation) =>
            BindsNothing(operation) ? _patternIndex.SinkCodeLike : _patternIndex.SinkCodeLikeBoundOnly;

        /// <summary>
        ///     The sources a read's resolved symbol may be judged by. The receiver-name fallback is
        ///     not among them: it judges the operation's text, where the receiver rule applies, and
        ///     a binding-based match of the same category supersedes it there.
        /// </summary>
        private IEnumerable<DataFlowPattern> SourceSymbolsFor() =>
            _patternIndex.SourceSymbols;

        private void ProcessCodeSink(IOperation operation, IEnumerable<IArgumentOperation> arguments)
        {
            if (_patternIndex.SinkCodeLike.Count == 0)
            {
                return;
            }

            var operationText = SyntaxText(operation.Syntax);
            var matchedSinkPatterns = ExcludeInMemoryCopySinks(
                MatchCode(operationText, SinkCodeFor(operation)).ToList(),
                CopyDestinationType(arguments.Select(argument => (argument.Value, argument.Parameter))));
            if (matchedSinkPatterns.Count == 0)
            {
                return;
            }

            var codeSinkArguments = arguments.ToList();
            if (IsHardenedSink(operationText, matchedSinkPatterns, codeSinkArguments.Select(argument => argument.Value), out var hardening))
            {
                var hardenedTaints = codeSinkArguments.Select(argument => GetTaint(argument.Value)).Where(taint => taint is not null).Cast<TaintTrace>().ToList();
                foreach (var taint in hardenedTaints)
                {
                    graph.RecordSanitizedFlow("SanitizerMatch", taint, [hardening!], operation.Syntax, sourceFilePath);
                }

                if (hardenedTaints.Count > 0)
                {
                    return;
                }
            }

            var argumentList = codeSinkArguments;
            var argumentTaints = argumentList.Select(argument => GetTaint(argument.Value)).ToList();
            var sinkCategory = matchedSinkPatterns.FirstOrDefault()?.Category;
            if (operation is IInvocationOperation { Instance: not null } invocation && IsSinkArgument(matchedSinkPatterns, null) &&
                GetTaint(invocation.Instance) is { } receiverTaint && !SuppressedAtSink(receiverTaint, sinkCategory, operation.Syntax))
            {
                var sinkNode = graph.AddNode("Sink", GetOperationName(operation), operation, model, basePath, sourceFilePath, _currentMethod,
                    isSource: false,
                    isSink: true,
                    matchedPatterns: matchedSinkPatterns,
                    category: matchedSinkPatterns.FirstOrDefault()?.Category,
                    symbol: GetOperationSymbol(operation),
                    typeName: Normalize(operation.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty),
                    code: operationText);
                graph.AddEdges(receiverTaint.LastSteps, sinkNode.Id, "SinkReceiver", invocation.Instance.Syntax, sourceFilePath, "receiver");
                graph.AddSlice(receiverTaint, sinkNode, matchedSinkPatterns.FirstOrDefault(), SyntaxText(invocation.Instance.Syntax), -1);
            }

            for (var index = 0; index < argumentList.Count; index++)
            {
                var argument = argumentList[index];
                if (argumentTaints[index] is not { } taint || !IsSinkArgument(matchedSinkPatterns, argument.Parameter) || SuppressedAtSink(taint, sinkCategory, operation.Syntax))
                {
                    continue;
                }

                var sinkNode = graph.AddNode("Sink", GetOperationName(operation), operation, model, basePath, sourceFilePath, _currentMethod,
                    isSource: false,
                    isSink: true,
                    matchedPatterns: matchedSinkPatterns,
                    category: matchedSinkPatterns.FirstOrDefault()?.Category,
                    symbol: GetOperationSymbol(operation),
                    typeName: Normalize(operation.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty),
                    code: operationText);
                graph.AddEdges(taint.LastSteps, sinkNode.Id, "SinkArgument", argument.Syntax, sourceFilePath, argument.Parameter?.Name ?? $"arg{index}");
                graph.AddSlice(taint, sinkNode, matchedSinkPatterns.FirstOrDefault(), SyntaxText(argument.Syntax), index);
            }
        }

        private void ProcessInvalidCodeSink(IInvalidOperation operation)
        {
            if (_patternIndex.SinkCodeLike.Count == 0)
            {
                return;
            }

            var operationText = BoundedSinkText(operation.Syntax, SyntaxText);
            // The operation binds nothing by construction, so the unresolved-only code fallbacks
            // judge its text here.
            var matchedSinkPatterns = MatchCode(operationText, _patternIndex.SinkCodeLike).ToList();
            if (matchedSinkPatterns.Count == 0)
            {
                return;
            }

            var taint = Combine(operation.ChildOperations.Select(GetTaint));
            if (taint is null || SuppressedAtSink(taint, matchedSinkPatterns.FirstOrDefault()?.Category, operation.Syntax))
            {
                return;
            }

            var sinkNode = graph.AddNode("Sink", GetOperationName(operation), operation, model, basePath, sourceFilePath, _currentMethod,
                isSource: false,
                isSink: true,
                matchedPatterns: matchedSinkPatterns,
                category: matchedSinkPatterns.FirstOrDefault()?.Category,
                symbol: GetOperationSymbol(operation),
                typeName: Normalize(operation.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty),
                code: operationText);
            graph.AddEdges(taint.LastSteps, sinkNode.Id, "SinkExpression", operation.Syntax, sourceFilePath, operation.Kind.ToString());
            graph.AddSlice(taint, sinkNode, matchedSinkPatterns.FirstOrDefault(), operationText, 0);
        }

        private TaintTrace? GetTaint(IOperation? operation)
        {
            if (operation is null || MaxDepthReached)
            {
                return null;
            }

            EnterDepth();
            try
            {
                return GetTaintCore(operation);
            }
            finally
            {
                ExitDepth();
            }
        }

        private TaintTrace? GetTaintCore(IOperation operation)
        {
            operation = Strip(operation);
            if (IsCompileTimeOnly(operation))
            {
                return null;
            }

            if (_awaitTaintBySyntax.TryGetValue(operation.Syntax, out var awaitTaint))
            {
                return awaitTaint;
            }

            var sanitizerPatterns = MatchSanitizers(operation);
            if (sanitizerPatterns.Count > 0)
            {
                // When a sanitizer suppresses (or narrows) a live flow, record the negative
                // evidence instead of letting the flow silently disappear.
                var existingTaint = FindExistingTaint(operation) ?? GetTaintThroughChildrenForSanitizerEvidence(operation);
                var sanitized = existingTaint is null ? null : ApplySanitizers(sanitizerPatterns, existingTaint);
                // A category-scoped sanitizer only marks the flow: its negative evidence is
                // recorded at the sink it neutralizes, not here.
                var marksOnly = sanitized is not null && sanitizerPatterns.All(pattern => pattern.SanitizesCategories.Count > 0 && pattern.RemovesTaintKinds.Count == 0);
                if (existingTaint is not null && !ReferenceEquals(sanitized, existingTaint) && !marksOnly)
                {
                    graph.RecordSanitizedFlow("SanitizerMatch", existingTaint, sanitizerPatterns, operation.Syntax, sourceFilePath);
                }

                if (sanitized is null)
                {
                    return null;
                }

                if (!ReferenceEquals(sanitized, existingTaint))
                {
                    // Partially sanitized: only the surviving taint kinds keep flowing.
                    return sanitized;
                }

                // The sanitizer names kinds this flow does not carry; fall through so the canonical
                // trace (with its full node chain) is returned.
            }

            var operationKey = TaintKey(operation);
            if (operationKey is not null && _taintedSymbols.TryGetValue(operationKey, out var operationTaint))
            {
                return operationTaint;
            }

            if (operationKey is not null && _cleanMembers.Contains(operationKey))
            {
                return null;
            }

            if (GetReferencedSymbol(operation) is { } existingSymbol && _taintedSymbols.TryGetValue(SymbolKey(existingSymbol), out var existing))
            {
                return existing;
            }

            // A validation guard suppressed this symbol for the guarded branch: neither the seeded
            // map nor pattern minting may re-introduce the taint here.
            if (GetReferencedSymbol(operation) is { } guardedSymbol && _suppressedGuardKeys.Contains(SymbolKey(guardedSymbol)))
            {
                return null;
            }

            var matchedSourcePatterns = MatchOperationSource(operation).ToList();
            if (matchedSourcePatterns.Count > 0)
            {
                var sourceNode = graph.AddNode("Source", GetOperationName(operation), operation, model, basePath, sourceFilePath, _currentMethod,
                    isSource: true,
                    isSink: false,
                    matchedPatterns: matchedSourcePatterns,
                    category: matchedSourcePatterns.FirstOrDefault()?.Category,
                    symbol: GetOperationSymbol(operation),
                    typeName: Normalize(operation.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty),
                    code: SyntaxText(operation.Syntax));
                if (ForwardedHeaders.HeaderOf(matchedSourcePatterns[0]) is { } forwardedHeader)
                {
                    sourceNode.Properties[ForwardedHeaders.HeaderProperty] = forwardedHeader;
                }

                return new TaintTrace([sourceNode.Id], matchedSourcePatterns.SelectMany(pattern => pattern.TaintKinds.Count > 0 ? pattern.TaintKinds : [pattern.Category ?? "user-input"]).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), []);
            }

            if (operation is IFieldReferenceOperation or IPropertyReferenceOperation && MemberReadTaint(operation) is { } memberReadTaint)
            {
                return Combine([memberReadTaint, Combine(operation.ChildOperations.Select(GetTaint))]);
            }

            if (operation is IInvocationOperation summarizedInvocation && SummarizedReturnTaint(summarizedInvocation.TargetMethod, summarizedInvocation.Instance, operation) is { } summarizedReturn)
            {
                return Combine([summarizedReturn, InvocationTaint(summarizedInvocation)]);
            }

            if (operation is IInvocationOperation invocation)
            {
                return InvocationTaint(invocation);
            }

            if (operation is IObjectCreationOperation objectCreation)
            {
                return Combine(objectCreation.Arguments.Select(argument => GetTaint(argument.Value)).Concat(InitializerTaints(objectCreation.Initializer)));
            }

            var childTaint = Combine(operation.ChildOperations.Select(GetTaint));
            if (childTaint is not null && CreatesExpressionNode(operation))
            {
                var expressionNode = graph.AddNode("Expression", GetOperationName(operation), operation, model, basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null, symbol: GetOperationSymbol(operation), typeName: Normalize(operation.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty), code: SyntaxText(operation.Syntax));
                graph.AddEdges(childTaint.LastSteps, expressionNode.Id, "Expression", operation.Syntax, sourceFilePath, operation.Kind.ToString());
                return childTaint.Append(expressionNode.Id);
            }

            return childTaint;
        }

        private TaintTrace? InvocationTaint(IInvocationOperation invocation)
        {
            var operation = (IOperation)invocation;
            {
                var argumentList = invocation.Arguments.ToList();
                var argumentTaints = argumentList.Select(argument => GetTaint(argument.Value)).ToList();
                var argTaint = Combine(argumentTaints);
                var receiverTaint = GetTaint(invocation.Instance);
                if (receiverTaint is not null && ShouldPropagateReceiverThrough(invocation.TargetMethod))
                {
                    var node = graph.AddNode("Call", invocation.TargetMethod.Name, operation, model, basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null, symbol: DescribeSymbol(invocation.TargetMethod), typeName: Normalize(invocation.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty), code: SyntaxText(operation.Syntax));
                    graph.AddEdges(receiverTaint.LastSteps, node.Id, "ReceiverReturn", operation.Syntax, sourceFilePath, invocation.TargetMethod.Name);
                    return receiverTaint.Append(node.Id);
                }

                // Invoking a delegate variable (a lambda stored earlier) propagates argument and
                // captured taint to the invocation result, mirroring how the lambda's body was walked.
                if (invocation.TargetMethod.MethodKind == MethodKind.DelegateInvoke && (argTaint is not null || receiverTaint is not null))
                {
                    var delegateTaint = Combine([argTaint, receiverTaint]);
                    if (delegateTaint is not null)
                    {
                        var node = graph.AddNode("Call", "Invoke", operation, model, basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null, symbol: DescribeSymbol(invocation.TargetMethod), typeName: Normalize(invocation.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty), code: SyntaxText(operation.Syntax));
                        graph.AddEdges(delegateTaint.LastSteps, node.Id, "DelegateInvoke", operation.Syntax, sourceFilePath, "invoke");
                        return delegateTaint.Append(node.Id);
                    }
                }

                // Booleans carry a decision, not the payload, a `bool IsValid(string)` returning
                // "tainted true" minted phantom flows into every sink that consumed the check result.
                var propagatesPayload = !ReturnsDecisionOnly(invocation.TargetMethod);
                var (target, declaredArguments) = DeclaredCall(invocation);
                if (propagatesPayload && TryGetSummary(target, out var invocationSummary))
                {
                    // The taints above in the order of the declared arguments. Asking for them again
                    // would double the work at every level of a nested call.
                    List<TaintTrace?> declaredTaints = declaredArguments.Count > argumentTaints.Count
                        ? [receiverTaint, .. argumentTaints]
                        : argumentTaints;
                    var tainted = declaredArguments.Where((_, position) => declaredTaints[position] is not null)
                        .Select(argument => argument.Index)
                        .ToHashSet();
                    var matchingIndexes = invocationSummary.ReturnParameterIndexes.Where(tainted.Contains).ToList();
                    if (matchingIndexes.Count > 0 && Combine(declaredTaints) is { } declaredTaint)
                    {
                        var node = graph.AddNode("CallSummary", invocation.TargetMethod.Name, operation, model, basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null, symbol: DescribeSymbol(invocation.TargetMethod), typeName: Normalize(invocation.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty), code: SyntaxText(operation.Syntax));
                        graph.AddEdges(declaredTaint.LastSteps, node.Id, "InterproceduralReturn", operation.Syntax,
                            sourceFilePath, string.Join(",", matchingIndexes));
                        return declaredTaint.Append(node.Id);
                    }
                }
                if (argTaint is not null && propagatesPayload && ShouldPropagateThrough(invocation.TargetMethod))
                {
                    var node = graph.AddNode("Call", invocation.TargetMethod.Name, operation, model, basePath, sourceFilePath, _currentMethod, isSource: false, isSink: false, matchedPatterns: [], category: null, symbol: DescribeSymbol(invocation.TargetMethod), typeName: Normalize(invocation.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty), code: SyntaxText(operation.Syntax));
                    graph.AddEdges(argTaint.LastSteps, node.Id, "CallReturn", operation.Syntax, sourceFilePath, invocation.TargetMethod.Name);
                    return argTaint.Append(node.Id);
                }
                // A boolean result is a decision about the input, not the payload itself.
                return propagatesPayload ? argTaint : null;
            }
        }

        private IEnumerable<DataFlowPattern> MatchOperationSource(IOperation operation)
        {
            // A literal forwarded-header read outranks the generic collections: its pattern is
            // yielded first, so the node's category is proxy-derived, not http.
            if (ForwardedHeaders.MatchSource(operation) is { } forwardedHeaderPattern)
            {
                yield return forwardedHeaderPattern;
            }

            // A receiver-name fallback is held back until the resolved symbol has had its say: on
            // a bound control read the namespace patterns decide, and the field's name must not
            // demote the slice a rank below its unconventionally named siblings (issue #165).
            List<DataFlowPattern>? nameFallbacks = null;
            if (_patternIndex.SourceCode.Count > 0)
            {
                var operationText = WithoutNameOf(SyntaxText(operation.Syntax));
                foreach (var pattern in _patternIndex.SourceCode.Where(p => (!p.ReceiverNameOnly || ReceiverIsFieldOrUnbound(operation)) && PatternMatches(operationText, p)))
                {
                    if (pattern.ReceiverNameOnly)
                    {
                        (nameFallbacks ??= new List<DataFlowPattern>()).Add(pattern);
                    }
                    else
                    {
                        yield return pattern;
                    }
                }
            }

            if (operation is IParameterReferenceOperation parameterReference)
            {
                var ownerMethod = _currentMethod ?? parameterReference.Parameter.ContainingSymbol as IMethodSymbol ?? throw new InvalidOperationException("Parameter without containing method");
                // A lambda parameter must not be matched against the enclosing method's routing
                // attributes: `claims.Select(c =>...)` inside an [HttpGet] action made `c` a
                // phantom http source through exactly this path.
                if (SymbolEqualityComparer.Default.Equals(parameterReference.Parameter.ContainingSymbol, ownerMethod))
                {
                    foreach (var pattern in MatchParameterSource(parameterReference.Parameter, ownerMethod))
                    {
                        yield return pattern;
                    }
                }
            }

            if (GetReferencedSymbol(operation) is { } symbol)
            {
                foreach (var pattern in MatchSymbol(symbol, operation.Syntax, SourceSymbolsFor()))
                {
                    if (ExcludesReceiver(pattern, operation))
                    {
                        continue;
                    }

                    nameFallbacks?.RemoveAll(fallback => fallback.Category == pattern.Category);
                    yield return pattern;
                }
            }

            if (operation.Type is not null)
            {
                var typeName = Normalize(operation.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
                foreach (var pattern in _patternIndex.SourceTypes.Where(p => PatternMatches(typeName, p)))
                {
                    nameFallbacks?.RemoveAll(fallback => fallback.Category == pattern.Category);
                    yield return pattern;
                }
            }

            if (nameFallbacks is not null)
            {
                foreach (var pattern in nameFallbacks)
                {
                    yield return pattern;
                }
            }
        }

        private bool ShouldPropagateThrough(IMethodSymbol methodSymbol)
        {
            var symbolName = DescribeSymbol(methodSymbol);
            var containingType = Normalize(methodSymbol.ContainingType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty);
            var namespaceName = methodSymbol.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            var matchedPassthrough = _patternIndex.Passthroughs.Any(pattern => PatternMatches(pattern.Kind switch
            {
                DataFlowPatternKind.Method => symbolName,
                DataFlowPatternKind.Symbol => symbolName,
                DataFlowPatternKind.Type => containingType,
                DataFlowPatternKind.Namespace => namespaceName,
                DataFlowPatternKind.Name => methodSymbol.Name ?? string.Empty,
                _ => symbolName
            }, pattern));
            return matchedPassthrough || methodSymbol.ContainingNamespace?.ToDisplayString().StartsWith("System", StringComparison.Ordinal) == true || !methodSymbol.Locations.Any(location => location.IsInMetadata);
        }

        /// <summary>
        ///     A boolean return carries a decision about the input, not the input itself.
        ///     Validator-shaped methods (IsMatch/TryParse/IsValid/…) and every other bool-returning
        ///     method stop propagating argument taint to their result.
        /// </summary>
        private static bool ReturnsDecisionOnly(IMethodSymbol methodSymbol) =>
            methodSymbol.ReturnType?.SpecialType == SpecialType.System_Boolean;

        private static bool ShouldPropagateReceiverThrough(IMethodSymbol methodSymbol)
        {
            var type = Normalize(methodSymbol.ContainingType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty);
            var name = methodSymbol.Name ?? string.Empty;
            return type.StartsWith("System.Collections", StringComparison.Ordinal) ||
                   type.StartsWith("System.Linq", StringComparison.Ordinal) ||
                   // A reader over a tainted stream (`new StreamReader(Request.Body).ReadToEndAsync()`,
                   // `Console.In.ReadLineAsync()`) returns what the stream carried.
                   (type.StartsWith("System.IO.", StringComparison.Ordinal) && name.StartsWith("Read", StringComparison.Ordinal)) ||
                   type == "string" ||
                   type == "System.String" ||
                   name is "First" or "FirstOrDefault" or "Single" or "SingleOrDefault" or "Last" or "LastOrDefault" or "ElementAt" or "ToList" or "ToArray" or "Select" or "Where" or "Trim" or "Replace" or "Substring" or "ToString";
        }

        /// <summary>
        ///     The attribute names a symbol carries. A public settable property of a type marked
        ///     <c>[BindProperties]</c> is bound from the request exactly as if it carried
        ///     <c>[BindProperty]</c>, so it reads as one.
        /// </summary>
        private static string SymbolAttributeNames(ISymbol symbol)
        {
            var names = string.Join(' ', symbol.GetAttributes().Select(a => a.AttributeClass?.Name ?? string.Empty));
            if (symbol is IPropertySymbol { SetMethod.DeclaredAccessibility: Accessibility.Public, IsStatic: false } property &&
                property.ContainingType.GetAttributes().Any(attribute => attribute.AttributeClass?.Name is "BindPropertiesAttribute"))
            {
                names += " BindPropertyAttribute";
            }

            return names;
        }

        private IEnumerable<DataFlowPattern> MatchSymbol(ISymbol symbol, SyntaxNode syntax, IEnumerable<DataFlowPattern> candidatePatterns)
        {
            var normalizedSymbol = PatternSymbolText(symbol, DescribeSymbol(symbol));
            var name = symbol.Name ?? string.Empty;
            var containingType = Normalize((symbol.ContainingType ?? symbol as INamedTypeSymbol)?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty);
            var namespaceName = symbol.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            // Only the unbound-only fallbacks may match a call that binds nothing, where the
            // bare name is all that is left (issue #163).
            var bindsNothing = DataFlowAnalyzer.BindsNothing(symbol);
            string? code = null;
            string? attributes = null;

            foreach (var pattern in candidatePatterns)
            {
                if ((pattern.UnboundOnly && !bindsNothing) || (name.Length == 0 && MatchesByName(pattern)))
                {
                    continue;
                }

                var value = pattern.Kind switch
                {
                    DataFlowPatternKind.Method => normalizedSymbol,
                    DataFlowPatternKind.Symbol => normalizedSymbol,
                    DataFlowPatternKind.Type => containingType,
                    DataFlowPatternKind.Namespace => namespaceName,
                    DataFlowPatternKind.Name => name,
                    DataFlowPatternKind.Code => code ??= SyntaxText(syntax),
                    DataFlowPatternKind.Attribute => attributes ??= SymbolAttributeNames(symbol),
                    DataFlowPatternKind.Parameter => null,
                    _ => normalizedSymbol
                };

                if (value is not null && PatternMatches(value, pattern))
                {
                    yield return pattern;
                }
            }
        }

        private static IEnumerable<DataFlowPattern> MatchCode(string code, IEnumerable<DataFlowPattern> candidatePatterns)
        {
            foreach (var pattern in candidatePatterns)
            {
                var canMatchCode = pattern.Kind is DataFlowPatternKind.Code or DataFlowPatternKind.Method or DataFlowPatternKind.Symbol or DataFlowPatternKind.Name;
                if (canMatchCode && PatternMatches(code, pattern))
                {
                    yield return pattern;
                }
            }
        }

        private static bool PatternMatches(string value, DataFlowPattern pattern)
        {
            return pattern.Match switch
            {
                DataFlowMatchKind.Exact => value.Equals(pattern.Pattern, StringComparison.OrdinalIgnoreCase),
                DataFlowMatchKind.Prefix => value.StartsWith(pattern.Pattern, StringComparison.OrdinalIgnoreCase),
                DataFlowMatchKind.Suffix => value.EndsWith(pattern.Pattern, StringComparison.OrdinalIgnoreCase),
                DataFlowMatchKind.Regex => UserPatternRegex.IsMatch(value, pattern),
                _ => value.Contains(pattern.Pattern, StringComparison.OrdinalIgnoreCase)
            };
        }

        private static TaintTrace? Combine(IEnumerable<TaintTrace?> traces)
        {
            var nodeIds = new List<string>();
            var taintKinds = new List<string>();
            var fieldPaths = new List<string>();
            var seenNodeIds = new HashSet<string>(StringComparer.Ordinal);
            var lastSteps = new List<string>();
            var seenLastSteps = new HashSet<string>(StringComparer.Ordinal);
            var seenTaintKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenFieldPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // A value is neutralized for a sink category only when every part of it is.
            List<string>? sanitizedFor = null;
            List<DataFlowPattern>? sanitizers = null;

            foreach (var trace in traces)
            {
                if (trace is null)
                {
                    continue;
                }

                if (sanitizedFor is null)
                {
                    sanitizedFor = trace.SanitizedFor?.ToList() ?? [];
                    sanitizers = trace.Sanitizers?.ToList() ?? [];
                }
                else if (sanitizedFor.Count > 0)
                {
                    sanitizedFor.RemoveAll(category => trace.SanitizedFor?.Contains(category, StringComparer.OrdinalIgnoreCase) != true);
                    sanitizers!.AddRange(trace.Sanitizers ?? []);
                }

                foreach (var nodeId in trace.LastSteps)
                {
                    if (seenLastSteps.Add(nodeId)) lastSteps.Add(nodeId);
                }

                foreach (var nodeId in trace.NodeIds)
                {
                    if (seenNodeIds.Add(nodeId)) nodeIds.Add(nodeId);
                }

                foreach (var taintKind in trace.TaintKinds)
                {
                    if (seenTaintKinds.Add(taintKind)) taintKinds.Add(taintKind);
                }

                foreach (var fieldPath in trace.FieldPaths)
                {
                    if (seenFieldPaths.Add(fieldPath)) fieldPaths.Add(fieldPath);
                }
            }

            return nodeIds.Count == 0
                ? null
                : new TaintTrace(nodeIds, taintKinds, fieldPaths,
                    sanitizedFor is { Count: > 0 } ? sanitizedFor : null,
                    sanitizedFor is { Count: > 0 } ? sanitizers!.Where(pattern => pattern.SanitizesCategories.Any(category => sanitizedFor.Contains(category, StringComparer.OrdinalIgnoreCase))).Distinct().ToList() : null)
                {
                    LastSteps = lastSteps
                };
        }

        private string SyntaxText(SyntaxNode syntax)
        {
            if (_syntaxTextCache.TryGetValue(syntax, out var text))
            {
                return text;
            }

            text = SafeSyntaxText.Text(syntax);
            _syntaxTextCache[syntax] = text;
            return text;
        }

        private static IOperation Strip(IOperation operation)
        {
            operation = Accessed(operation);
            while (operation is IConversionOperation conversion)
            {
                operation = Accessed(conversion.Operand);
            }
            return operation;
        }

        private static bool CreatesExpressionNode(IOperation operation) => operation is IBinaryOperation or IInterpolatedStringOperation or IArrayCreationOperation or ICoalesceOperation;

        private static ISymbol? GetReferencedSymbol(IOperation operation) => operation switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            IFieldReferenceOperation field => field.Field,
            IPropertyReferenceOperation property => property.Property,
            IInvocationOperation invocation => invocation.TargetMethod,
            IObjectCreationOperation creation => creation.Constructor,
            _ => null
        };

        private static string GetSymbolType(ISymbol symbol) => symbol switch
        {
            ILocalSymbol local => Normalize(local.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
            IParameterSymbol parameter => Normalize(parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
            IFieldSymbol field => Normalize(field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
            IPropertySymbol property => Normalize(property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
            _ => string.Empty
        };

        private static string SymbolKey(ISymbol symbol) => DescribeSymbol(symbol);

        private static string? TaintKey(IOperation operation)
        {
            operation = Strip(operation);
            return operation switch
            {
                ILocalReferenceOperation local => SymbolKey(local.Local),
                IParameterReferenceOperation parameter => SymbolKey(parameter.Parameter),
                IFieldReferenceOperation field => MemberTaintKey(field.Field, field.Instance),
                IPropertyReferenceOperation property => MemberTaintKey(property.Property, property.Instance),
                _ => null
            };
        }

        private static string MemberTaintKey(ISymbol member, IOperation? instance)
        {
            if (instance is null)
            {
                return SymbolKey(member);
            }

            instance = Strip(instance);
            if (instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
            {
                // `this.x` and an implicit `x` are one member: key both on the receiver `this`.
                return $"{SymbolKey(member)}@this";
            }

            if (GetReferencedSymbol(instance) is { } instanceSymbol)
            {
                return $"{SymbolKey(member)}@{SymbolKey(instanceSymbol)}";
            }

            return $"{SymbolKey(member)}@{instance.Syntax}";
        }

        private static string GetOperationName(IOperation operation) => GetReferencedSymbol(operation)?.Name ?? operation.Kind.ToString();

        private static string? GetOperationSymbol(IOperation operation) => GetReferencedSymbol(operation) is { } symbol ? DescribeSymbol(symbol) : null;

        private static string DescribeSymbol(ISymbol symbol)
        {
            if (symbol is IMethodSymbol methodSymbol)
            {
                var containingType = Normalize(methodSymbol.ContainingType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty);
                var methodName = methodSymbol.MethodKind == MethodKind.Constructor ? ".ctor" : methodSymbol.Name ?? string.Empty;
                var parameters = string.Join(",", methodSymbol.Parameters.Select(p => Normalize(p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))));
                return $"{containingType}.{methodName}({parameters})";
            }

            return Normalize(symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        }
    }

    /// <param name="SanitizedFor">
    ///     Sink categories a category-scoped sanitizer (<see cref="DataFlowPattern.SanitizesCategories"/>)
    ///     already neutralized on every path into this value; the flow stays live for every other sink.
    /// </param>
    /// <param name="Sanitizers">The category-scoped sanitizer patterns behind <paramref name="SanitizedFor"/>, for negative evidence.</param>
    private sealed record TaintTrace(List<string> NodeIds, List<string> TaintKinds, List<string> FieldPaths, IReadOnlyList<string>? SanitizedFor = null, IReadOnlyList<DataFlowPattern>? Sanitizers = null)
    {
        /// <summary>The steps this value can have passed last. Its next step gets an edge from each of them.</summary>
        public List<string> LastSteps { get; init; } = NodeIds;

        public TaintTrace Append(string nodeId)
        {
            if (NodeIds.Contains(nodeId, StringComparer.Ordinal))
            {
                return LastSteps is [var last] && last == nodeId ? this : this with { LastSteps = [nodeId] };
            }

            var nodeIds = new List<string>(NodeIds.Count + 1);
            nodeIds.AddRange(NodeIds);
            nodeIds.Add(nodeId);
            return this with { NodeIds = nodeIds, LastSteps = [nodeId] };
        }

        public TaintTrace WithFieldPath(string? fieldPath) => string.IsNullOrWhiteSpace(fieldPath) || FieldPaths.Contains(fieldPath, StringComparer.Ordinal)
            ? this
            : this with { FieldPaths = FieldPaths.Concat([fieldPath]).ToList() };

        public bool IsSanitizedFor(string? sinkCategory) =>
            sinkCategory is not null && SanitizedFor is { Count: > 0 } categories && categories.Contains(sinkCategory, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class DataFlowPatternIndex
    {
        public DataFlowPatternIndex(DataFlowPatternSet patterns)
        {
            Sources = patterns.Sources.Where(HasSignal).ToList();
            Sinks = patterns.Sinks.Where(HasSignal).ToList();
            Passthroughs = patterns.Passthroughs.Where(HasSignal).ToList();
            Sanitizers = patterns.Sanitizers.Where(HasSignal).ToList();
            SourceParameters = Sources.Where(pattern => pattern.Kind == DataFlowPatternKind.Parameter).ToArray();
            SourceAttributes = Sources.Where(pattern => pattern.Kind == DataFlowPatternKind.Attribute).ToArray();
            SourceTypes = Sources.Where(pattern => pattern.Kind == DataFlowPatternKind.Type).ToArray();
            SourceCode = Sources.Where(pattern => pattern.Kind == DataFlowPatternKind.Code).ToArray();
            SourceSymbols = Sources.Where(pattern => !pattern.ReceiverNameOnly).ToArray();
            SourceReceiverNames = Sources.Where(pattern => pattern.ReceiverNameOnly).ToArray();
            SinkCodeLike = Sinks.Where(IsCodeLike).ToArray();
            SinkCodeLikeBoundOnly = Sinks.Where(pattern => IsCodeLike(pattern) && !pattern.UnboundOnly).ToArray();
            SanitizerCodeLike = Sanitizers.Where(IsCodeLike).ToArray();
            HardeningSanitizersByCategory = Sanitizers
                .Where(pattern => pattern.Category is not null && pattern.Category.EndsWith("-hardening", StringComparison.Ordinal))
                .GroupBy(pattern => pattern.Category![..^"-hardening".Length], StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        }

        public IReadOnlyList<DataFlowPattern> Sources { get; }
        public IReadOnlyList<DataFlowPattern> Sinks { get; }
        public IReadOnlyList<DataFlowPattern> Passthroughs { get; }
        public IReadOnlyList<DataFlowPattern> Sanitizers { get; }
        public IReadOnlyList<DataFlowPattern> SourceParameters { get; }
        public IReadOnlyList<DataFlowPattern> SourceAttributes { get; }
        public IReadOnlyList<DataFlowPattern> SourceTypes { get; }
        public IReadOnlyList<DataFlowPattern> SourceCode { get; }
        public IReadOnlyList<DataFlowPattern> SourceSymbols { get; }
        public IReadOnlyList<DataFlowPattern> SourceReceiverNames { get; }
        public IReadOnlyList<DataFlowPattern> SinkCodeLike { get; }
        public IReadOnlyList<DataFlowPattern> SinkCodeLikeBoundOnly { get; }
        public IReadOnlyList<DataFlowPattern> SanitizerCodeLike { get; }
        public IReadOnlyDictionary<string, List<DataFlowPattern>> HardeningSanitizersByCategory { get; }

        private static bool IsCodeLike(DataFlowPattern pattern) => pattern.Kind is DataFlowPatternKind.Code or DataFlowPatternKind.Method or DataFlowPatternKind.Symbol or DataFlowPatternKind.Name;

        /// <summary>
        ///     Port of the IL-mode noise filter (DataFlowAssembly's IsAssemblySourceMemberPattern)
        ///     so both modes agree, a bare Name/Contains pattern shorter than four characters matches
        ///     too much of the dictionary to be a signal (key, url, id,...).
        /// </summary>
        private static bool HasSignal(DataFlowPattern pattern) => pattern.Kind switch
        {
            DataFlowPatternKind.Name when pattern is { Match: DataFlowMatchKind.Contains, Pattern.Length: < 4 } => false,
            _ => true
        };
    }

    private sealed class DataFlowGraphBuilder(DataFlowResult result, PackageUrlResolver purlResolver, string basePath)
    {
        private int _nodeCounter;
        private int _edgeCounter;
        private int _sliceCounter;
        private int _sanitizedFlowCounter;
        private readonly HashSet<string> _edgeKeys = new(StringComparer.Ordinal);
        private readonly HashSet<string> _sliceKeys = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SinkStatementSpan> _sinkStatementSpans = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SyntaxNode> _sinkSites = new(StringComparer.Ordinal);
        private readonly HashSet<string> _sanitizedFlowKeys = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DataFlowNode> _nodesById = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<DataFlowEdge>> _outgoingEdgesBySource = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _methodEdges = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _methodIdsByFileMethod = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string Kind, string Path, int Line, int Character), WeaknessCandidate> _unionSwitchFindings = new();

        private readonly SourceConfidenceTable _sourceConfidence = new();

        /// <summary>Caller method id → callee method ids, recorded during the operation walk.</summary>
        public IReadOnlyDictionary<string, HashSet<string>> MethodEdges => _methodEdges;

        /// <summary>"file|methodName" → method id, for resolving entry points without a MethodId.</summary>
        public IReadOnlyDictionary<string, string> MethodIdsByFileMethod => _methodIdsByFileMethod;

        public SourceReachSeeds? ReachSeeds => result.ReachSeeds;

        /// <summary>
        ///     The innermost anonymous or local function whose body the current walk is inside,
        ///     set by the operation walker around lambda bodies. The graph walk is sequential, so
        ///     one slot serves every node it creates; nodes inside the function record its id
        ///     beside the enclosing method's, so a flow can name the function's own entry point
        ///     (a minimal-API route handler, issue #140) while its summary context stays the
        ///     enclosing member's.
        /// </summary>
        public IMethodSymbol? CurrentFunction { get; set; }

        /// <summary>How many enclosing functions a node records; deeper nesting keeps the innermost ones.</summary>
        private const int MaxEnclosingFunctions = 8;

        /// <summary>
        ///     Writes <c>functionId</c> (the innermost anonymous or local function around the node,
        ///     other than <paramref name="method" /> itself) and, when that function is nested in
        ///     further ones, <c>enclosingFunctionIds</c>: a JSON array of their ids, nearest first.
        ///     A local function analyzed as its own root has no <see cref="CurrentFunction" />, so
        ///     the walk starts from the method and records the functions it is declared in.
        /// </summary>
        private void RecordEnclosingFunctions(DataFlowNode node, IMethodSymbol method)
        {
            List<string>? ids = null;
            ISymbol? current = CurrentFunction ?? method;
            while (current is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction } function &&
                   (ids?.Count ?? 0) < MaxEnclosingFunctions)
            {
                if (!SymbolEqualityComparer.Default.Equals(function, method))
                {
                    (ids ??= []).Add(Dosai.FormatMethodSignature(function));
                }

                current = function.ContainingSymbol;
            }

            if (ids is null)
            {
                return;
            }

            node.Properties["functionId"] = ids[0];
            if (ids.Count > 1)
            {
                node.Properties["enclosingFunctionIds"] = JsonSerializer.Serialize(ids.GetRange(1, ids.Count - 1));
            }
        }

        public void RecordDiagnostic(string message)
        {
            if (!result.Diagnostics.Contains(message, StringComparer.Ordinal))
            {
                result.Diagnostics.Add(message);
            }
        }

        /// <summary>
        ///     Records a union switch review finding once per kind and location (a local
        ///     function is walked both inside its declaring method and on its own). A switched
        ///     value that carries source data raises the finding's confidence: that value can be
        ///     the empty union a request or file produced.
        /// </summary>
        public void RecordUnionSwitch(UnionSwitchFinding finding, string sourceFilePath, TaintTrace? operandTaint)
        {
            var lineSpan = finding.Syntax.GetLocation().GetLineSpan().StartLinePosition;
            var path = UnionSwitchPath(sourceFilePath);
            var key = (finding.Kind, path, lineSpan.Line, lineSpan.Character);
            var sourceCategories = operandTaint is null
                ? []
                : operandTaint.NodeIds
                    .Select(nodeId => _nodesById.TryGetValue(nodeId, out var node) && node.IsSource ? node.Category : null)
                    .OfType<string>()
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToList();
            if (_unionSwitchFindings.TryGetValue(key, out var existing))
            {
                // A second walk of the same switch may see taint the first did not.
                if (sourceCategories.Count > 0 && existing.SourceCategory is null)
                {
                    _unionSwitchFindings[key] = BuildUnionSwitchWeakness(finding, path, lineSpan, sourceCategories);
                }

                return;
            }

            _unionSwitchFindings[key] = BuildUnionSwitchWeakness(finding, path, lineSpan, sourceCategories);
        }

        /// <summary>
        ///     The scan-relative path of a source file with forward slashes, or its file name when
        ///     the scan root is that file. Two files of one name in different directories keep
        ///     apart in ids, locations and diff keys.
        /// </summary>
        private string UnionSwitchPath(string sourceFilePath)
        {
            if (!Directory.Exists(basePath))
            {
                return Path.GetFileName(sourceFilePath);
            }

            return SourceDocumentPaths.RelativePath(basePath, sourceFilePath);
        }

        /// <summary>
        ///     Union switch findings ordered by path, line, column and kind. Ids are
        ///     content-derived (<c>union-switch-&lt;kind&gt;-&lt;path&gt;-&lt;line&gt;</c>, with
        ///     a counter only for a second switch of one kind on one line), so adding a switch
        ///     elsewhere leaves every other id, and any suppression naming it, unchanged.
        /// </summary>
        public List<WeaknessCandidate> UnionSwitchWeaknesses()
        {
            var ordered = _unionSwitchFindings
                .OrderBy(entry => entry.Key.Path, StringComparer.Ordinal)
                .ThenBy(entry => entry.Key.Line)
                .ThenBy(entry => entry.Key.Character)
                .ThenBy(entry => entry.Key.Kind, StringComparer.Ordinal)
                .ToList();
            var issued = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var ((kind, path, line, _), weakness) in ordered)
            {
                var slug = string.Create(CultureInfo.InvariantCulture, $"{UnionSwitchAnalysis.Category}-{kind}-{path.Replace('/', '-').Replace(' ', '-')}-{line + 1}");
                var occurrence = issued.TryGetValue(slug, out var count) ? count + 1 : 1;
                issued[slug] = occurrence;
                weakness.Id = occurrence == 1 ? slug : string.Create(CultureInfo.InvariantCulture, $"{slug}-{occurrence}");
            }

            return ordered.Select(entry => entry.Value).ToList();
        }

        private static WeaknessCandidate BuildUnionSwitchWeakness(UnionSwitchFinding finding, string path, Microsoft.CodeAnalysis.Text.LinePosition position, List<string> sourceCategories)
        {
            var location = string.Create(CultureInfo.InvariantCulture, $"{path}:{position.Line + 1}:{position.Character + 1}");
            var unionName = finding.Union.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
            var missing = string.Join(", ", finding.MissingCases.Select(caseType => caseType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
            var reasons = new List<string> { "Static check of the switch shape; whether an empty union reaches it is not proven." };
            if (sourceCategories.Count > 0)
            {
                reasons.Add($"The switched value carries data from a {string.Join("/", sourceCategories)} source.");
            }

            var nested = finding.EmptySlots.Any(slot => slot != UnionSwitchAnalysis.RootSlot);
            var summary = finding.Kind switch
            {
                UnionSwitchAnalysis.MissingNullArmKind when !nested =>
                    $"Switch expression over union {unionName} has no null arm: a default or empty {unionName} matches no arm and throws SwitchExpressionException. Add a `null` arm rather than a discard, so the compiler still reports a case added later.",
                UnionSwitchAnalysis.MissingNullArmKind =>
                    $"Switch expression has no arm for an empty union at {string.Join(", ", finding.EmptySlots)}: a value holding a default or empty union there matches no arm and throws SwitchExpressionException. Add an arm with `null` at that position.",
                _ => $"Switch statement over union {unionName} handles no {missing} and has no default clause: the compiler does not check switch statements, so those values are skipped silently."
            };
            var evidence = new List<string> { TrimCode(SafeSyntaxText.Text(finding.Syntax)) };
            if (finding.MissingCases.Count > 0)
            {
                evidence.Add($"Unhandled case types: {missing}");
            }

            if (finding.EmptySlots.Count > 0)
            {
                evidence.Add($"Empty union unmatched at: {string.Join(", ", finding.EmptySlots)}");
            }

            return new WeaknessCandidate
            {
                Id = string.Empty,
                Kind = finding.Kind,
                Cwe = finding.Cwe,
                Confidence = sourceCategories.Count > 0 ? "Medium" : "Low",
                Severity = TransparencyBuilder.SeverityForCategory(UnionSwitchAnalysis.Category),
                ConfidenceReasons = reasons,
                SourceCategory = sourceCategories.Count > 0 ? sourceCategories[0] : null,
                SourceLocation = location,
                SinkLocation = location,
                SinkCategory = UnionSwitchAnalysis.Category,
                Evidence = evidence,
                Summary = summary
            };
        }

        public void AddMethodEdge(string caller, string callee)
        {
            if (!_methodEdges.TryGetValue(caller, out var callees))
            {
                callees = [];
                _methodEdges[caller] = callees;
            }

            callees.Add(callee);
        }

        public void RecordMethodLocation(string? fileName, string? methodName, string methodId)
        {
            if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(methodName))
            {
                return;
            }

            _methodIdsByFileMethod.TryAdd($"{fileName}|{methodName}", methodId);
        }

        public void RecordSanitizedFlow(string kind, TaintTrace trace, List<DataFlowPattern> sanitizerPatterns, SyntaxNode syntax, string sourceFilePath)
        {
            var lineSpan = syntax.GetLocation().GetLineSpan();
            var sanitizer = sanitizerPatterns.First();
            var sourceIds = trace.NodeIds.Where(nodeId => _nodesById.TryGetValue(nodeId, out var node) && node.IsSource).Take(4).ToList();
            if (sourceIds.Count == 0)
            {
                sourceIds = trace.NodeIds.Take(2).ToList();
            }

            var key = $"{kind}\u001f{string.Join(',', sourceIds)}\u001f{sanitizer.Pattern}\u001f{Path.GetFileName(sourceFilePath)}\u001f{lineSpan.StartLinePosition.Line + 1}";
            if (!_sanitizedFlowKeys.Add(key))
            {
                return;
            }

            result.SanitizedFlows.Add(new SanitizedFlow
            {
                Id = $"sf{++_sanitizedFlowCounter}",
                Kind = kind,
                SourceIds = sourceIds,
                SourceCategory = sourceIds.Select(id => _nodesById.TryGetValue(id, out var node) ? node.Category : null).FirstOrDefault(category => category is not null),
                Expression = TrimCode(SafeSyntaxText.Text(syntax)),
                SanitizerSymbol = sanitizer.Pattern,
                SanitizerCategory = sanitizer.Category,
                RemovesTaintKinds = sanitizerPatterns.SelectMany(pattern => pattern.RemovesTaintKinds).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                FileName = Path.GetFileName(sourceFilePath),
                LineNumber = lineSpan.StartLinePosition.Line + 1,
                ColumnNumber = lineSpan.StartLinePosition.Character + 1
            });
        }

        public void RecordSanitizedGuard(TaintTrace trace, SyntaxNode guardSyntax, string sourceFilePath)
        {
            var lineSpan = guardSyntax.GetLocation().GetLineSpan();
            var sourceIds = trace.NodeIds.Where(nodeId => _nodesById.TryGetValue(nodeId, out var node) && node.IsSource).Take(4).ToList();
            if (sourceIds.Count == 0)
            {
                sourceIds = trace.NodeIds.Take(2).ToList();
            }

            var key = $"SanitizerGuard\u001f{string.Join(',', sourceIds)}\u001f{Path.GetFileName(sourceFilePath)}\u001f{lineSpan.StartLinePosition.Line + 1}";
            if (!_sanitizedFlowKeys.Add(key))
            {
                return;
            }

            result.SanitizedFlows.Add(new SanitizedFlow
            {
                Id = $"sf{++_sanitizedFlowCounter}",
                Kind = "SanitizerGuard",
                SourceIds = sourceIds,
                SourceCategory = sourceIds.Select(id => _nodesById.TryGetValue(id, out var node) ? node.Category : null).FirstOrDefault(category => category is not null),
                Expression = TrimCode(SafeSyntaxText.Text(guardSyntax)),
                SanitizerCategory = "validation-guard",
                FileName = Path.GetFileName(sourceFilePath),
                LineNumber = lineSpan.StartLinePosition.Line + 1,
                ColumnNumber = lineSpan.StartLinePosition.Character + 1
            });
        }

        // A node names a callee its syntax binds. When that callee comes from metadata whose
        // assembly the compilations did not keep from the tree's build or restore output, it
        // bound the framework's copy, and no package the tree merely names may be credited with
        // it (issue #148): the decision the methods command makes for its call records. The
        // node's own method is the enclosing one, so the callee is read from the syntax, and
        // only when it is the symbol the node names.
        private string? ResolvePurl(SyntaxNode syntax, SemanticModel model, IMethodSymbol? method, string? symbol, string? typeName, string sourceFilePath)
        {
            if (symbol is not null && FrameworkBoundCallee(syntax, model, symbol, sourceFilePath) is { } callee)
            {
                return purlResolver.Resolve(SourceAssemblyDisplays.AssemblyDisplay(callee.ContainingAssembly), SourceAssemblyDisplays.ModuleDisplay(callee.ContainingModule), symbol, callee.ContainingNamespace?.ToDisplayString(), typeName, sourceFilePath, boundToTreeAssembly: true);
            }

            return purlResolver.Resolve(SourceAssemblyDisplays.AssemblyDisplay(method?.ContainingAssembly), SourceAssemblyDisplays.ModuleDisplay(method?.ContainingModule), symbol, method?.ContainingNamespace?.ToDisplayString(), typeName, sourceFilePath);
        }

        private ISymbol? FrameworkBoundCallee(SyntaxNode syntax, SemanticModel model, string symbol, string sourceFilePath)
        {
            ISymbol? callee;
            try
            {
                callee = model.GetSymbolInfo(syntax).Symbol;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                return null;
            }

            if (callee is not { Kind: SymbolKind.Method or SymbolKind.Property or SymbolKind.Field or SymbolKind.Event, ContainingType: { } containingType }
                || !callee.Locations.Any(location => location.IsInMetadata)
                || !purlResolver.IsFrameworkBound(SourceAssemblyDisplays.AssemblyDisplay(callee.ContainingAssembly), SourceAssemblyDisplays.ModuleDisplay(callee.ContainingModule), sourceFilePath))
            {
                return null;
            }

            return symbol.StartsWith(containingType.ToDisplayString(), StringComparison.Ordinal) ? callee : null;
        }

        public DataFlowNode AddNode(string kind, string name, IOperation operation, SemanticModel model, string basePath, string sourceFilePath, IMethodSymbol? method, bool isSource, bool isSink, IReadOnlyCollection<DataFlowPattern> matchedPatterns, string? category, string? symbol = null, string? typeName = null, string? code = null)
            => AddNode(kind, name, operation.Syntax, model, basePath, sourceFilePath, method, isSource, isSink, matchedPatterns, category, symbol, typeName, code);

        public DataFlowNode AddNode(string kind, string name, SyntaxNode syntax, SemanticModel model, string basePath, string sourceFilePath, IMethodSymbol? method, bool isSource, bool isSink, IReadOnlyCollection<DataFlowPattern> matchedPatterns, string? category, string? symbol = null, string? typeName = null, string? code = null)
        {
            var lineSpan = syntax.GetLocation().GetLineSpan();
            var node = new DataFlowNode
            {
                Id = $"dfn{++_nodeCounter}",
                Kind = kind,
                Name = name,
                Symbol = symbol,
                Type = typeName,
                Purl = matchedPatterns.Select(pattern => pattern.Purl).FirstOrDefault(purl => !string.IsNullOrWhiteSpace(purl)) ??
                       ResolvePurl(syntax, model, method, symbol, typeName, sourceFilePath),
                Code = TrimCode(code ?? syntax.ToString()),
                Path = SourceDocumentPaths.RelativePath(basePath, sourceFilePath),
                FileName = Path.GetFileName(sourceFilePath),
                Namespace = method?.ContainingNamespace?.ToDisplayString() ?? string.Empty,
                ClassName = method?.ContainingType?.Name ?? string.Empty,
                MethodName = method?.Name ?? model.GetEnclosingSymbol(syntax.SpanStart)?.Name,
                LineNumber = lineSpan.StartLinePosition.Line + 1,
                ColumnNumber = lineSpan.StartLinePosition.Character + 1,
                IsSource = isSource,
                IsSink = isSink,
                MatchedPatterns = matchedPatterns.Select(p => p.Pattern).Distinct(StringComparer.Ordinal).ToList(),
                Category = category,
                MethodIdentity = method is null ? null : MethodIdentityFactory.FromParts(null, Normalize(method.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)), null, Normalize(method.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)), SourceAssemblyDisplays.AssemblyDisplay(method.ContainingAssembly), SourceAssemblyDisplays.ModuleDisplay(method.ContainingModule), method.ContainingNamespace?.ToDisplayString(), method.ContainingType?.Name, method.Name, 0, null, AnalysisEvidenceKind.SourceRoslynDirect),
                Evidence =
                [
                    new AnalysisEvidence
                    {
                        Kind = AnalysisEvidenceKind.SourceRoslynDirect,
                        Source = "roslyn-source",
                        Description = "Data-flow node discovered from Roslyn operation analysis.",
                        FileName = Path.GetFileName(sourceFilePath),
                        LineNumber = lineSpan.StartLinePosition.Line + 1,
                        ColumnNumber = lineSpan.StartLinePosition.Character + 1
                    }
                ]
            };
            if (method is not null)
            {
                node.Properties["method"] = Normalize(method.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
                // The GenerateMethodSignature-form id matches entry-point MethodIds so exploit
                // chains can link taint nodes to concrete graph paths.
                node.Properties["methodId"] = Dosai.FormatMethodSignature(method);
                // Inside an anonymous or local function the node keeps the enclosing method's
                // id and carries the functions around it beside it, innermost first, so a chain
                // can name the nearest one that is an entry point (issue #140): a route lambda
                // whose sink sits in a nested lambda or local function still belongs to its
                // route, and so does a route lambda registered inside a UseEndpoints callback.
                RecordEnclosingFunctions(node, method);
            }
            if (isSink)
            {
                _sinkStatementSpans[node.Id] = SinkStatementSpanFor(syntax);
                _sinkSites[node.Id] = syntax;
            }
            _sourceConfidence.Record(node, isSource, matchedPatterns);

            result.Nodes.Add(node);
            _nodesById[node.Id] = node;
            return node;
        }

        // The statement whose sequence point the assembly pass anchors the same call at: the
        // sink's enclosing statement, else its arrow clause or initializer, else the node's own
        // lines. A C# compound statement's span would also cover the statements embedded in it,
        // so a sink in a compound statement's header claims from the statement's first line through the header part's
        // last (an if/while condition, a for header part, a foreach/using/lock/switch
        // expression), and a do statement's condition claims from its `while` keyword's line
        // through the condition's last: the embedded statements stay outside, and the
        // keyword's line is inside, where the assembly pass anchors a header whose expression
        // starts below it. A whole-statement claim would swallow a different call site inside
        // an embedded statement when the source walk did not find its flow. A Visual Basic
        // compound statement needs no such narrowing: its header (an If, Using or For
        // statement) is a statement of its own above the block, so the ancestor walk already
        // claims the header line alone, and a call on a continuation line still claims the
        // whole statement that spans them both. Line directives map the PDB's lines away from
        // these physical ones, which the part's own mapped span reports.
        private static SinkStatementSpan SinkStatementSpanFor(SyntaxNode syntax)
        {
            // A sink in a switch label's guard claims the label alone: the whole switch is
            // the nearest statement, and claiming it would swallow the flows of the other
            // sections that only the assembly pass finds. The label's own lines are the
            // anchor both passes use for the guard's call.
            var label = (SyntaxNode?)syntax.AncestorsAndSelf().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.SwitchLabelSyntax>().FirstOrDefault()
                ?? syntax.AncestorsAndSelf().OfType<Microsoft.CodeAnalysis.VisualBasic.Syntax.CaseClauseSyntax>().FirstOrDefault();
            if (label is not null)
            {
                var labelLocation = label.GetLocation();
                var labelLines = labelLocation.GetLineSpan();
                return new SinkStatementSpan(labelLines.StartLinePosition.Line + 1, labelLines.EndLinePosition.Line + 1, labelLocation.GetMappedLineSpan().StartLinePosition.Line != labelLines.StartLinePosition.Line, LambdaExclusions(label, syntax));
            }

            var span = (SyntaxNode?)syntax.AncestorsAndSelf().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.StatementSyntax>().FirstOrDefault()
                ?? syntax.AncestorsAndSelf().OfType<Microsoft.CodeAnalysis.VisualBasic.Syntax.StatementSyntax>().FirstOrDefault()
                ?? syntax.AncestorsAndSelf().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ArrowExpressionClauseSyntax>().FirstOrDefault()
                ?? syntax.AncestorsAndSelf().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.EqualsValueClauseSyntax>().FirstOrDefault()
                ?? syntax.AncestorsAndSelf().OfType<Microsoft.CodeAnalysis.VisualBasic.Syntax.EqualsValueSyntax>().FirstOrDefault()
                ?? syntax;
            if (HeaderHoldingTheSink(span, syntax) is { } header)
            {
                // The assembly pass anchors the call at the statement's first sequence point,
                // which sits on the keyword's line when the header expression starts below it
                // (`if (`, `else if (`, `while (`, `lock (`, `switch (` and a line break), so
                // the claim runs from the statement's first line through the header part's
                // last, the embedded statements still outside it. A do statement's condition
                // follows its embedded statement, so its claim runs from the `while`
                // keyword's line through the condition's last, the span its sequence point
                // anchors at, and the body before it stays outside.
                var headerLocation = header.GetLocation();
                var headerLines = headerLocation.GetLineSpan();
                var anchorLine = span is Microsoft.CodeAnalysis.CSharp.Syntax.DoStatementSyntax doStatement
                    ? doStatement.WhileKeyword.GetLocation().GetLineSpan().StartLinePosition.Line
                    : span.GetLocation().GetLineSpan().StartLinePosition.Line;
                var startLine = Math.Min(anchorLine, headerLines.StartLinePosition.Line);
                var mappedHeader = headerLocation.GetMappedLineSpan();
                return new SinkStatementSpan(startLine + 1, headerLines.EndLinePosition.Line + 1, mappedHeader.StartLinePosition.Line != headerLines.StartLinePosition.Line, LambdaExclusions(span, syntax));
            }

            var location = span.GetLocation();
            var lineSpan = location.GetLineSpan();
            var mappedSpan = location.GetMappedLineSpan();
            return new SinkStatementSpan(lineSpan.StartLinePosition.Line + 1, lineSpan.EndLinePosition.Line + 1, mappedSpan.StartLinePosition.Line != lineSpan.StartLinePosition.Line, LambdaExclusions(span, syntax));
        }

        // The line ranges of the anonymous functions a claimed statement holds but the sink
        // is not inside: a block lambda passed to the claiming statement (`Use(Start(x),
        // () => { Start(x); })`) keeps its own flow when only the assembly pass finds it,
        // while the statement's claim covers the call the source pass already reported.
        private static (int StartLine, int StartColumn, int EndLine, int EndColumn)[]? LambdaExclusions(SyntaxNode span, SyntaxNode sink)
        {
            List<(int StartLine, int StartColumn, int EndLine, int EndColumn)>? exclusions = null;
            void AddLines(SyntaxNode node)
            {
                var lines = node.GetLocation().GetLineSpan();
                (exclusions ??= []).Add((lines.StartLinePosition.Line + 1, lines.StartLinePosition.Character + 1, lines.EndLinePosition.Line + 1, lines.EndLinePosition.Character + 1));
            }

            var isVisualBasic = span.SyntaxTree is Microsoft.CodeAnalysis.VisualBasic.VisualBasicSyntaxTree;
            foreach (var function in span.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.AnonymousFunctionExpressionSyntax>())
            {
                if (function.Span.Contains(sink.Span))
                {
                    continue;
                }

                // The body, not the whole lambda: a lambda passed to the claiming statement
                // starts on the statement's own line, and excluding its first line would
                // unclaim the statement's call beside it.
                AddLines(function.Body);
            }

            // Visual Basic lambdas (`MultiLineLambdaExpressionSyntax` and its single-line
            // form) spell the same exclusion through their body statements. Gated on the
            // tree's language: the walk enumerates every descendant, and a C# span holds
            // no Visual Basic lambda.
            foreach (var function in isVisualBasic
                         ? span.DescendantNodes().Where(node => node.GetType().Name.EndsWith("LambdaExpressionSyntax", StringComparison.Ordinal))
                         : [])
            {
                if (function.Span.Contains(sink.Span))
                {
                    continue;
                }

                foreach (var statement in function.DescendantNodes().OfType<Microsoft.CodeAnalysis.VisualBasic.Syntax.StatementSyntax>())
                {
                    AddLines(statement);
                }
            }

            return exclusions?.ToArray();
        }

        // The header part of the compound statement <paramref name="statement" /> that holds
        // the sink, or null when the statement is not one of the compound statements or the
        // sink sits outside its header: a sink inside an embedded statement claims that
        // statement, which the ancestor walk above already found, and a statement with no
        // header expression keeps the span of the whole statement it always had.
        private static SyntaxNode? HeaderHoldingTheSink(SyntaxNode statement, SyntaxNode sink) => statement switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.IfStatementSyntax part => PartHolding(part.Condition, sink),
            Microsoft.CodeAnalysis.CSharp.Syntax.WhileStatementSyntax part => PartHolding(part.Condition, sink),
            Microsoft.CodeAnalysis.CSharp.Syntax.DoStatementSyntax part => PartHolding(part.Condition, sink),
            Microsoft.CodeAnalysis.CSharp.Syntax.CommonForEachStatementSyntax part => PartHolding(part.Expression, sink),
            Microsoft.CodeAnalysis.CSharp.Syntax.UsingStatementSyntax part => PartHolding((SyntaxNode?)part.Declaration, sink) ?? PartHolding(part.Expression, sink),
            Microsoft.CodeAnalysis.CSharp.Syntax.FixedStatementSyntax part => PartHolding(part.Declaration, sink),
            Microsoft.CodeAnalysis.CSharp.Syntax.LockStatementSyntax part => PartHolding(part.Expression, sink),
            Microsoft.CodeAnalysis.CSharp.Syntax.SwitchStatementSyntax part => PartHolding(part.Expression, sink),
            Microsoft.CodeAnalysis.CSharp.Syntax.ForStatementSyntax part => PartHolding((SyntaxNode?)part.Declaration, sink)
                ?? (SyntaxNode?)part.Initializers.FirstOrDefault(initializer => initializer.Span.Contains(sink.Span))
                ?? PartHolding(part.Condition, sink)
                ?? part.Incrementors.FirstOrDefault(incrementor => incrementor.Span.Contains(sink.Span)),
            _ => null,
        };

        // <paramref name="part" /> when the sink the span is claimed for sits inside it, else null.
        private static SyntaxNode? PartHolding(SyntaxNode? part, SyntaxNode sink) =>
            part is not null && part.Span.Contains(sink.Span) ? part : null;

        public void AddEdges(IEnumerable<string> sourceIds, string targetId, string kind, SyntaxNode syntax, string sourceFilePath, string? label)
        {
            foreach (var sourceId in sourceIds.Distinct(StringComparer.Ordinal))
            {
                var key = $"{sourceId}\u001f{targetId}\u001f{kind}\u001f{label}";
                if (!_edgeKeys.Add(key))
                {
                    continue;
                }
                var lineSpan = syntax.GetLocation().GetLineSpan();
                var edge = new DataFlowEdge
                {
                    Id = $"dfe{++_edgeCounter}",
                    SourceId = sourceId,
                    TargetId = targetId,
                    Kind = kind,
                    Label = label,
                    SourcePurl = _nodesById.TryGetValue(sourceId, out var sourceNode) ? sourceNode.Purl : null,
                    TargetPurl = _nodesById.TryGetValue(targetId, out var targetNode) ? targetNode.Purl : null,
                    Path = SafeRelativeSourcePath(basePath, sourceFilePath),
                    FileName = Path.GetFileName(sourceFilePath),
                    LineNumber = lineSpan.StartLinePosition.Line + 1,
                    ColumnNumber = lineSpan.StartLinePosition.Character + 1
                };
                result.Edges.Add(edge);
                if (!_outgoingEdgesBySource.TryGetValue(edge.SourceId, out var outgoing))
                {
                    outgoing = [];
                    _outgoingEdgesBySource[edge.SourceId] = outgoing;
                }
                outgoing.Add(edge);
            }
        }

        public void AddSlice(TaintTrace trace, DataFlowNode sinkNode, DataFlowPattern? sinkPattern, string? sinkArgument, int sinkArgumentIndex)
        {
            var firstSource = trace.NodeIds.FirstOrDefault(id => _nodesById.TryGetValue(id, out var candidateSource) && candidateSource.IsSource) ?? trace.NodeIds.First();
            // Loops and guards evaluate a sink more than once, and each evaluation mints a fresh
            // node, so the key holds the sink's place in its file and not the node's id. The span
            // and not its start alone: the calls of a chain all start where the chain does.
            var site = _sinkSites.TryGetValue(sinkNode.Id, out var syntax) ? $"{syntax.SyntaxTree.FilePath}\u001f{syntax.Span}" : sinkNode.Id;
            var sliceKey = $"{firstSource}\u001f{site}\u001f{sinkPattern?.Category ?? sinkNode.Category}\u001f{sinkArgumentIndex}\u001f{sinkArgument}";
            if (!_sliceKeys.Add(sliceKey))
            {
                return;
            }

            var nodeIds = trace.NodeIds.Concat([sinkNode.Id]).Distinct(StringComparer.Ordinal).ToList();
            var nodeIdSet = nodeIds.ToHashSet(StringComparer.Ordinal);
            var edgeIds = nodeIds
                .Where(nodeId => _outgoingEdgesBySource.ContainsKey(nodeId))
                .SelectMany(nodeId => _outgoingEdgesBySource[nodeId])
                .Where(edge => nodeIdSet.Contains(edge.TargetId))
                .Select(edge => edge.Id)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            _nodesById.TryGetValue(firstSource, out var sourceNode);
            var sliceNodes = nodeIds.Select(nodeId => _nodesById.TryGetValue(nodeId, out var node) ? node : null).Where(node => node is not null).ToList();
            // The source pass claims its flows without consulting the set (its own _sliceKeys
            // guard intra-pass duplicates), so two same-line slices of this pass never merge;
            // the assembly pass then drops what the claims already hold (issue #131). Since
            // issue #162 a claim carries its sink's statement span, the header part alone when
            // the sink sits in a compound statement's header: the key holds no lines (the
            // passes anchor a node differently), and the span tells a claimed flow from another
            // call site of the same sink name that this walk did not find.
            var span = _sinkStatementSpans.TryGetValue(sinkNode.Id, out var recorded) ? recorded : new SinkStatementSpan(sinkNode.LineNumber, sinkNode.LineNumber, Mapped: true);
            Claim(result.SliceFingerprints, SliceFingerprint(sourceNode!, sinkNode, sinkPattern?.Category ?? sinkNode.Category, sinkArgumentIndex), span);
            Claim(result.SliceNameFingerprints, SliceFingerprint(sourceNode!, sinkNode, sinkPattern?.Category ?? sinkNode.Category, sinkArgumentIndex, byFileName: true), span);
            var patternPurls = new[] { sinkPattern?.Purl, sourceNode?.Purl, sinkNode.Purl }.Where(purl => !string.IsNullOrWhiteSpace(purl));
            // The slice's confidence is the lower of its endpoints' patterns and the severity
            // demotion applies once whichever endpoint matched the Low-confidence one (issue
            // #167): a source pattern with Confidence Low demotes the slice like a sink pattern
            // with Confidence Low already does.
            var effectiveConfidence = TransparencyBuilder.LowerConfidence(_sourceConfidence.Of(sourceNode), sinkPattern?.Confidence ?? "Medium");
            result.Slices.Add(new DataFlowSlice
            {
                Id = $"dfs{++_sliceCounter}",
                SourceId = firstSource,
                SinkId = sinkNode.Id,
                NodeIds = nodeIds,
                EdgeIds = edgeIds,
                SourceCategory = sourceNode?.Category,
                SinkCategory = sinkPattern?.Category ?? sinkNode.Category,
                SourcePurl = sourceNode?.Purl,
                SinkPurl = sinkNode.Purl,
                Purls = sliceNodes.Select(node => node!.Purl).Concat(patternPurls).Where(purl => !string.IsNullOrWhiteSpace(purl)).Distinct(StringComparer.Ordinal).ToList()!,
                SinkArgument = sinkArgument,
                SinkArgumentIndex = sinkArgumentIndex,
                TaintKinds = trace.TaintKinds.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                FieldPaths = trace.FieldPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                Confidence = effectiveConfidence,
                Severity = TransparencyBuilder.SeverityForPattern(sinkPattern?.Category ?? sinkNode.Category, sinkPattern?.Severity, effectiveConfidence),
                // Invariant culture: a negative argument index formats through the current
                // culture otherwise, and a Swedish locale rendered "-1" with U+2212 (issue #63).
                Summary = string.Create(CultureInfo.InvariantCulture, $"Data flows from {firstSource} to {sinkNode.Name} argument {sinkArgumentIndex}.")
            });
        }

        private static string TrimCode(string code)
        {
            code = code.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
            return code.Length <= 240 ? code : code[..240] + "…";
        }

        private static string SafeRelativeSourcePath(string inspectedPath, string sourcePath)
        {
            var root = Directory.Exists(inspectedPath) ? inspectedPath : Path.GetDirectoryName(inspectedPath);
            if (string.IsNullOrWhiteSpace(root)) return Path.GetFileName(sourcePath);
            try
            {
                var relative = SourceDocumentPaths.RelativePath(Path.GetFullPath(root), Path.GetFullPath(sourcePath));
                if (string.IsNullOrWhiteSpace(relative) || Path.IsPathFullyQualified(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal)) return Path.GetFileName(sourcePath);
                return relative;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return Path.GetFileName(sourcePath);
            }
        }
    }

    private static string Normalize(string symbolName) => symbolName
        .Replace("global::", string.Empty, StringComparison.Ordinal)
        .Replace("Global.", string.Empty, StringComparison.Ordinal);

    /// <summary>
    ///     Locals declared by a pattern, including the payload variables nested in
    ///     subpatterns and a designation naming the whole match (`case Success(var message)
    ///     ok:` declares both `message` and `ok`). Nested patterns are reached through
    ///     ChildOperations, which covers property subpatterns, `and`/`or` patterns, and
    ///     slice patterns without naming each operation kind. Discards declare nothing.
    /// </summary>
    private static IEnumerable<ILocalSymbol> PatternDeclaredSymbols(IOperation? pattern)
    {
        if (pattern is null)
        {
            yield break;
        }

        // The three pattern kinds that declare a symbol of their own; every other kind only
        // nests. DeclaredSymbol is typed as ISymbol and is null for discards.
        var declared = pattern switch
        {
            IDeclarationPatternOperation declaration => declaration.DeclaredSymbol,
            IRecursivePatternOperation recursive => recursive.DeclaredSymbol,
            IListPatternOperation list => list.DeclaredSymbol,
            _ => null
        };

        if (declared is ILocalSymbol local)
        {
            yield return local;
        }

        foreach (var nested in pattern.ChildOperations.SelectMany(PatternDeclaredSymbols))
        {
            yield return nested;
        }
    }

    private const string GlobalMemberPrefix = "global:";

    /// <summary>
    ///     The key of a receiver member a method reads or writes, as the walker's member taint
    ///     keys spell it once the call site's receiver is attached (<c>{member}@{receiver}</c>):
    ///     a field or non-indexer property of <c>this</c>, or a primary-constructor parameter a
    ///     member captured. A static needs no receiver and is keyed <c>global:{member}</c>.
    /// </summary>
    private static string? ReceiverMemberKey(IOperation operation, IMethodSymbol currentMethod)
    {
        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }

        return operation switch
        {
            IFieldReferenceOperation field => MemberKeyOn(field.Field, field.Instance),
            IPropertyReferenceOperation { Property.IsIndexer: false } property => MemberKeyOn(property.Property, property.Instance),
            IParameterReferenceOperation { Parameter.ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Constructor } constructor } parameter
                when !SymbolEqualityComparer.Default.Equals(constructor, currentMethod) => MemberName(parameter.Parameter),
            _ => null
        };

        static string? MemberKeyOn(ISymbol member, IOperation? instance) =>
            member.IsStatic ? GlobalMemberPrefix + MemberName(member)
            : IsOwnReceiver(instance) ? MemberName(member)
            : null;
    }

    /// <summary>A member's name in taint keys: the walker's <c>SymbolKey</c> for a non-method symbol.</summary>
    private static string MemberName(ISymbol member) => Normalize(member.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));

    /// <summary>True for <c>this</c>, explicit or implicit.</summary>
    private static bool IsOwnReceiver(IOperation? instance)
    {
        while (instance is IConversionOperation conversion)
        {
            instance = conversion.Operand;
        }

        return instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance };
    }

    /// <summary>
    ///     Cheap change signal for the summary fixpoint: the number of tracked cells of a
    ///     summary. Adding a sink/return/taint-kind entry grows the count; rewriting an identical
    ///     summary does not.
    /// </summary>
    private static int SummaryCellCount(DataFlowMethodSummary summary) =>
        2 + summary.ReturnParameterIndexes.Count + summary.SinkParameterIndexes.Count +
        summary.MemoryDestinationParameterIndexes.Count +
        summary.OutParameterIndexes.Count + summary.OutParameterInputs.Sum(entry => entry.Value.Count) +
        summary.OutSourceCategories.Sum(entry => 1 + entry.Value.Count) + summary.SinkCategories.Count +
        summary.TaintKinds.Count + summary.FieldPaths.Count +
        summary.ReturnSourceCategories.Count + summary.ReturnMembers.Count + summary.ReceiverSinkMembers.Count + summary.MemberWrites.Sum(entry => 1 + entry.Value.Count) + summary.MemberSources.Sum(entry => 1 + entry.Value.Count);

    /// <summary>
    ///     Static ReDoS detection: flags catastrophically-backtracking *literal* regex
    ///     patterns at their source locations, a quantified group whose body itself contains a
    ///     quantifier (<c>(a+)*</c>), or a quantified alternation with overlapping branches
    ///     (<c>(a|aa)*</c>). Covers <c>new Regex("literal")</c>, the static
    ///     <c>Regex.IsMatch/Match/Matches(subject, "literal")</c> forms, and
    ///     <c>[GeneratedRegex("literal")]</c>. Real mitigations are honored:
    ///     <c>RegexOptions.NonBacktracking</c> or a match-timeout argument suppress the finding,
    ///     and patterns too long to analyze statically are reported as skipped diagnostics instead
    ///     of being silently ignored. Results are CWE-1333 weakness candidates (severity medium,
    ///     confidence medium, static evidence without reachability), not taint slices.
    /// </summary>
    internal static partial class ReDoSAnalyzer
    {
        public const int MaxAnalyzedPatternLength = 200;

        /// <summary>Matches a group whose body contains an inner quantifier: e.g. (a+)*, ((a)*)+, (a{2,3})*.
        /// These two parse user-supplied pattern strings, so backtracking semantics must stay
        /// (RegexLinearTimeTests allowlists them); the input is bounded to MaxAnalyzedPatternLength.</summary>
        [GeneratedRegex(@"\([^()]*[+*{][^()]*\)[+*\{]")]
        private static partial Regex NestedQuantifierRegex();

        /// <summary>Matches a quantified alternation whose alternatives share a first character: (a|a), (ab|a).</summary>
        [GeneratedRegex(@"\(([^|()]*)\|([^|()]*)\)[+*\{]")]
        private static partial Regex OverlappingAlternationRegex();

        public static List<WeaknessCandidate> Detect(CSharpCompilation compilation, IReadOnlyDictionary<string, CSharpCompilation> homeByPath, List<string> diagnostics)
        {
            var candidates = new List<WeaknessCandidate>();
            foreach (var tree in compilation.SyntaxTrees.OfType<CSharpSyntaxTree>())
            {
                // A bridge tree (issue #146) compiles here for call binding but analyzes in its
                // home family; walking it in both would report its regexes twice.
                if (!homeByPath.TryGetValue(tree.FilePath, out var home) || !ReferenceEquals(home, compilation))
                {
                    continue;
                }

                var model = compilation.GetSemanticModel(tree);
                var root = tree.GetCompilationUnitRoot();
                var fileName = Path.GetFileName(tree.FilePath);

                foreach (var creation in root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ObjectCreationExpressionSyntax>())
                {
                    if (OperationDepthGuard.GetOperation(model, creation) is not IObjectCreationOperation operation ||
                        !IsRegexType(operation.Type))
                    {
                        continue;
                    }

                    // A timeout (TimeSpan) or NonBacktracking option bounds backtracking, honored.
                    if (HasBacktrackingMitigation(operation.Arguments))
                    {
                        continue;
                    }

                    TryAddCandidate(candidates, operation.Arguments.FirstOrDefault()?.Value, $"Regex constructor at {fileName}", SafeSyntaxText.Text(creation), fileName, creation.GetLocation(), diagnostics);
                }

                foreach (var invocation in root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>())
                {
                    // The syntax names the invoked method, so a call that is not IsMatch/Match/Matches
                    // cannot qualify; skipping it before GetOperation keeps a file without regex calls
                    // from being bound a third time (deep fluent chains bind superlinearly). A callee
                    // that is not a name (a call chain such as "()()()") is no regex call either.
                    if (InvokedMemberName(invocation) is not ("IsMatch" or "Match" or "Matches"))
                    {
                        continue;
                    }

                    if (OperationDepthGuard.GetOperation(model, invocation) is not IInvocationOperation { TargetMethod: { } targetMethod } invocationOperation ||
                        targetMethod.Name is not ("IsMatch" or "Match" or "Matches") ||
                        !IsRegexType(targetMethod.ContainingType))
                    {
                        continue;
                    }

                    // The pattern is the second argument of the static Regex.* methods.
                    var arguments = invocationOperation.Arguments.ToList();
                    if (arguments.Count < 2)
                    {
                        continue;
                    }

                    if (HasBacktrackingMitigation(arguments.Skip(2)))
                    {
                        continue;
                    }

                    TryAddCandidate(candidates, arguments[1].Value, $"Regex.{targetMethod.Name} call at {fileName}", SafeSyntaxText.Text(invocation), fileName, invocation.GetLocation(), diagnostics);
                }

                foreach (var attribute in root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.AttributeSyntax>())
                {
                    if (!string.Equals(attribute.Name.ToString(), "GeneratedRegex", StringComparison.Ordinal) &&
                        !attribute.Name.ToString().EndsWith(".GeneratedRegex", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (SafeSyntaxText.Text(attribute).Contains("NonBacktracking", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    // Attributes have no IOperation, so the pattern literal is read from the syntax.
                    if (attribute.ArgumentList?.Arguments.FirstOrDefault()?.Expression is not Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax { Token.Value: string pattern })
                    {
                        continue;
                    }

                    AddCandidate(candidates, pattern, $"[GeneratedRegex] at {fileName}", SafeSyntaxText.Text(attribute), fileName, attribute.GetLocation(), diagnostics);
                }
            }

            return candidates;
        }

        /// <summary>Name the invocation syntax gives the invoked member, or null when it names none directly (a delegate expression, say).</summary>
        private static string? InvokedMemberName(Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax invocation) => invocation.Expression switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            Microsoft.CodeAnalysis.CSharp.Syntax.MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
            Microsoft.CodeAnalysis.CSharp.Syntax.SimpleNameSyntax name => name.Identifier.ValueText,
            _ => null
        };

        private static bool IsRegexType(ITypeSymbol? type) =>
            Normalize(type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty) == "System.Text.RegularExpressions.Regex";

        /// <summary>TimeSpan arguments are match timeouts; RegexOptions.NonBacktracking disables backtracking.</summary>
        private static bool HasBacktrackingMitigation(IEnumerable<IArgumentOperation> arguments) => arguments.Any(argument =>
            (argument.Value.Type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty).Contains("TimeSpan", StringComparison.Ordinal) ||
            SafeSyntaxText.Text(argument.Value.Syntax).Contains("NonBacktracking", StringComparison.Ordinal));

        private static void TryAddCandidate(List<WeaknessCandidate> candidates, IOperation? patternOperation, string usage, string code, string fileName, Location location, List<string> diagnostics)
        {
            if (patternOperation is ILiteralOperation { ConstantValue: { HasValue: true, Value: string pattern } })
            {
                AddCandidate(candidates, pattern, usage, code, fileName, location, diagnostics);
            }
        }

        private static void AddCandidate(List<WeaknessCandidate> candidates, string pattern, string usage, string code, string fileName, Location location, List<string> diagnostics)
        {
            var lineSpan = location.GetLineSpan().StartLinePosition;
            var locationText = $"{fileName}:{lineSpan.Line + 1}:{lineSpan.Character + 1}";
            if (pattern.Length > MaxAnalyzedPatternLength)
            {
                // Not silent: a too-long pattern still gets an actionable note, just no verdict.
                diagnostics.Add($"ReDoS: pattern at {locationText} is {pattern.Length} characters, above the {MaxAnalyzedPatternLength}-character static analysis limit — review it manually for catastrophic backtracking.");
                return;
            }

            if (!IsCatastrophic(pattern))
            {
                return;
            }

            candidates.Add(new WeaknessCandidate
            {
                Id = $"wcr{candidates.Count + 1}",
                Kind = "ReDoSCandidate",
                Cwe = "CWE-1333",
                Confidence = "Medium",
                Severity = "medium",
                ConfidenceReasons = ["Static analysis of a literal pattern; no reachability or input analysis performed."],
                SourceLocation = locationText,
                SinkLocation = locationText,
                SinkCategory = "redos",
                Evidence = [code, $"Catastrophic-backtracking shape in \"{Trim(pattern)}\""],
                Summary = $"Catastrophic backtracking pattern \"{Trim(pattern)}\" in {usage}; consider a linear-time pattern, RegexOptions.NonBacktracking, or an explicit match timeout."
            });
        }

        internal static bool IsCatastrophic(string pattern)
        {
            if (pattern.Length > MaxAnalyzedPatternLength)
            {
                return false;
            }

            foreach (Match match in NestedQuantifierRegex().Matches(pattern))
            {
                // The matched text must be a real group (starts with '(') and the quantifier must sit
                // outside it: "(a+)*" yes, "(a)*(b)" no (regex already requires ) followed by quantifier).
                if (match.Value.StartsWith('('))
                {
                    return true;
                }
            }

            foreach (Match match in OverlappingAlternationRegex().Matches(pattern))
            {
                var left = match.Groups[1].Value;
                var right = match.Groups[2].Value;
                if (left.Length > 0 && right.Length > 0 && left[0] == right[0])
                {
                    return true;
                }
            }

            return false;
        }

        private static string Trim(string value) => value.Length <= 80 ? value : value[..80] + "…";
    }
}

/// <summary>
///     Symbol-anchored lookup for framework taint seeds: entry-point parameters bound to untrusted
///     input (http-route/http-body/rpc-message/queue-message/mcp-tool-arg). Keyed once, O(1) per
///     method so seeding never scans every seed per node.
/// </summary>
public sealed class FrameworkTaintSeedIndex
{
    /// <summary>Sentinel method name for inline lambda handler seeds; resolved by line anchor, not method name.</summary>
    public const string LambdaHandlerMethodName = "<lambda>";

    private readonly Dictionary<string, List<Frameworks.FrameworkTaintSeed>> _byMethod = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Frameworks.FrameworkTaintSeed> _lineAnchored = [];

    public FrameworkTaintSeedIndex(IEnumerable<Frameworks.FrameworkTaintSeed> seeds)
    {
        foreach (var seed in seeds)
        {
            if (seed.MethodName == LambdaHandlerMethodName)
            {
                _lineAnchored.Add(seed);
                continue;
            }

            var key = Key(seed.FileName, seed.MethodName);
            if (!_byMethod.TryGetValue(key, out var list))
            {
                _byMethod[key] = list = [];
            }

            list.Add(seed);
        }
    }

    /// <summary>
    ///     Resolves the seed for one parameter of one method.
    /// </summary>
    /// <remarks>
    ///     The method signature is the discriminator whenever the provider captured one. Matching on
    ///     name plus class alone made overloads indistinguishable, so a <c>[NonAction]</c> or private
    ///     <c>Get(string id, int page)</c> sitting beside a routed <c>Get(string id)</c> inherited the
    ///     routed method's seeds and became a phantom untrusted source that no route can reach. Where a
    ///     signature is unavailable, the previous name-and-class match is kept as a fallback rather
    ///     than dropping the seed.
    /// </remarks>
    public Frameworks.FrameworkTaintSeed? Find(string? fileName, Microsoft.CodeAnalysis.IMethodSymbol method, string parameterName)
    {
        if (fileName is null || !_byMethod.TryGetValue(Key(fileName, method.Name), out var seeds))
        {
            return null;
        }

        var className = method.ContainingType?.Name;
        var signature = Dosai.FormatMethodSignature(method);
        var candidates = seeds.Where(seed => seed.ParameterName.Equals(parameterName, StringComparison.Ordinal)).ToList();
        return candidates.FirstOrDefault(seed => seed.MethodSignature is not null && seed.MethodSignature == signature)
               ?? candidates.FirstOrDefault(seed => seed.MethodSignature is null && (seed.ClassName is null || seed.ClassName == className));
    }

    /// <summary>
    ///     Resolves a seed for a lambda handler parameter: file name, parameter name, and the
    ///     parameter's own line, exactly as the provider anchored them. Inline minimal-API handlers
    ///     have no method name to key on - their semantic symbol is compiler-synthesized - so the
    ///     line anchor is the discriminator. A same-line name collision (two handlers' parameters
    ///     on one line) is not a realistic shape.
    /// </summary>
    public Frameworks.FrameworkTaintSeed? FindAtLine(string? fileName, string parameterName, int lineNumber) =>
        fileName is null ? null : _lineAnchored.FirstOrDefault(seed =>
            string.Equals(seed.FileName, fileName, StringComparison.OrdinalIgnoreCase) &&
            seed.ParameterName.Equals(parameterName, StringComparison.Ordinal) &&
            seed.LineNumber == lineNumber);

    private static string Key(string? fileName, string methodName) => $"{fileName}|{methodName}";
}

/// <summary>Line scanners of the language frontends' fallback assignment and declaration
/// pass. Cached and NonBacktracking: the text is the scanned file itself, so a hostile file
/// must not buy quadratic matching.</summary>
internal static partial class DataFlowLineRegexes
{
    [GeneratedRegex(@"\bnameof\s*\([^()]*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    public static partial Regex NameOfExpression();

    [GeneratedRegex(@"^(?:namespace|module)\s+([\w\.]+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    internal static partial Regex FSharpModuleLineRegex();

    [GeneratedRegex(@"^type\s+(\w+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    internal static partial Regex FSharpTypeLineRegex();

    [GeneratedRegex(@"^(?:let|member)\s+(?:rec\s+)?(?:\w+\.)?(\w+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    internal static partial Regex FSharpFunctionLineRegex();

    [GeneratedRegex(@"^(\w+)\s*(?:<-|=)\s*function\s*\(", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    internal static partial Regex RFunctionLineRegex();

    [GeneratedRegex(@"(?:(\w+)::)?(\w+)\s*\([^;]*\)\s*(?:const\s*)?\{", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    internal static partial Regex CppFunctionLineRegex();

    [GeneratedRegex(@"\b([A-Za-z_][\w.]*)\s*(?:<-|=)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    internal static partial Regex RAssignmentLineRegex();

    [GeneratedRegex(@"\blet\s+(?:mutable\s+)?([A-Za-z_][\w']*)\s*=", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    internal static partial Regex FSharpAssignmentLineRegex();

    [GeneratedRegex(@"\b(?:auto|char\*|std::string|string|const\s+char\*)?\s*([A-Za-z_][\w]*)\s*=", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    internal static partial Regex CppAssignmentLineRegex();
}
