using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;
using CSharpSyntax = Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Globalization;
using VisualBasicSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax;
using CSharpSyntaxKind = Microsoft.CodeAnalysis.CSharp.SyntaxKind;
using VisualBasicSyntaxKind = Microsoft.CodeAnalysis.VisualBasic.SyntaxKind;

namespace Depscan;

public enum CryptoOutputFormat
{
    Dosai,
    CycloneDx
}

/// <summary>
///     How much of the crypto data-flow graph rides along in the dosai-format crypto JSON.
///     <see cref="Full" /> keeps the whole <see cref="DataFlowResult" /> (the default, so output
///     stays byte-identical); <see cref="Slices" /> keeps the slices and only the nodes and edges
///     they reference, so every <c>dosai:crypto:dataFlowSliceIds</c> reference still resolves;
///     <see cref="None" /> omits <c>CryptoDataFlows</c> while keeping the slice-id properties and
///     the statistics. Large consumers that only read Assets/Operations/Materials (cdxgen) should
///     pass <c>none</c>: the graph is the bulk of the output and passes their readable size.
/// </summary>
public enum CryptoDataFlowDetail
{
    Full,
    Slices,
    None
}

public sealed class CryptoAnalysisResult
{
    public AnalysisMetadata Metadata { get; set; } = new();
    public DataFlowResult? CryptoDataFlows { get; set; }
    public List<CryptoAsset> Assets { get; set; } = [];
    public List<CryptoOperation> Operations { get; set; } = [];
    public List<CryptoMaterial> Materials { get; set; } = [];
    public List<CryptoProtocol> Protocols { get; set; } = [];
    public List<CryptoFinding> Findings { get; set; } = [];
    public CryptoStatistics Statistics { get; set; } = new();
    public List<string> Diagnostics { get; set; } = [];

    /// <summary>
    ///     Algorithm tokens (file, line, upper-case name) the semantic walker already classified
    ///     from a <c>HashAlgorithmName</c> argument: the line fallback skips exactly those, so
    ///     one call gives one answer whatever the body shape. Not serialized.
    /// </summary>
    internal HashSet<(string File, int Line, string Name)> ArgumentClassifiedTokens { get; } = [];
}

public sealed class CryptoAsset
{
    public required string Id { get; set; }
    public required string AssetType { get; set; }
    public required string Name { get; set; }
    public string? Family { get; set; }
    public string? Strength { get; set; }
    public string? Standard { get; set; }
    public string? Purl { get; set; }
    public CodeLocation Location { get; set; } = new();
    public bool ReachableFromEntryPoint { get; set; }
    public List<string> EntryPointIds { get; set; } = [];
    public List<string> DataFlowSliceIds { get; set; } = [];
    public Dictionary<string, string> Properties { get; set; } = [];
}

public sealed class CryptoOperation
{
    public required string Id { get; set; }
    public required string OperationType { get; set; }
    public required string Algorithm { get; set; }
    public string? Symbol { get; set; }
    public string? MethodId { get; set; }
    public string? MethodName { get; set; }
    public string? ClassName { get; set; }
    public string? Namespace { get; set; }
    public string? Code { get; set; }
    public CodeLocation Location { get; set; } = new();
    public bool ReachableFromEntryPoint { get; set; }
    public List<string> EntryPointIds { get; set; } = [];
    public List<string> DataFlowSliceIds { get; set; } = [];
    public Dictionary<string, string> Properties { get; set; } = [];
}

public sealed class CryptoMaterial
{
    public required string Id { get; set; }
    public string? Name { get; set; }
    public required string MaterialType { get; set; }
    public string Storage { get; set; } = "unknown";
    public string? Algorithm { get; set; }
    public string? RedactedValue { get; set; }
    public string? Fingerprint { get; set; }
    public string Confidence { get; set; } = "Medium";
    public string? MethodId { get; set; }
    public CodeLocation Location { get; set; } = new();
    public bool ReachableFromEntryPoint { get; set; }
    public List<string> EntryPointIds { get; set; } = [];
    public List<string> DataFlowSliceIds { get; set; } = [];
    public Dictionary<string, string> Properties { get; set; } = [];
}

public sealed class CryptoProtocol
{
    public required string Id { get; set; }
    public required string Name { get; set; }
    public string? Version { get; set; }
    public string? Strength { get; set; }
    public string? Symbol { get; set; }
    public string? MethodId { get; set; }
    public CodeLocation Location { get; set; } = new();
    public bool ReachableFromEntryPoint { get; set; }
    public List<string> EntryPointIds { get; set; } = [];
    public Dictionary<string, string> Properties { get; set; } = [];
}

public sealed class CryptoFinding
{
    public required string Id { get; set; }
    public required string RuleId { get; set; }
    public required string Severity { get; set; }
    public required string Confidence { get; set; }
    public required string Summary { get; set; }
    public string? Recommendation { get; set; }
    public string? Cwe { get; set; }
    public string? MethodId { get; set; }
    public List<string> AssetIds { get; set; } = [];
    public List<string> OperationIds { get; set; } = [];
    public List<string> MaterialIds { get; set; } = [];
    public CodeLocation Location { get; set; } = new();
    public bool ReachableFromEntryPoint { get; set; }
    public List<string> EntryPointIds { get; set; } = [];
    public List<string> DataFlowSliceIds { get; set; } = [];
    public List<string> SourceMaterialIds { get; set; } = [];
    public List<string> SinkOperationIds { get; set; } = [];
    public Dictionary<string, string> Properties { get; set; } = [];
}

public sealed class CodeLocation
{
    public string? Path { get; set; }
    public string? FileName { get; set; }
    public int LineNumber { get; set; }
    public int ColumnNumber { get; set; }
}

public sealed class CryptoStatistics
{
    public int FilesAnalyzed { get; set; }
    public int AssetCount { get; set; }
    public int OperationCount { get; set; }
    public int MaterialCount { get; set; }
    public int ProtocolCount { get; set; }
    public int FindingCount { get; set; }
    public int ReachableFindingCount { get; set; }
    public int CryptoDataFlowSliceCount { get; set; }
    /// <summary>Crypto data-flow slices confined to dependency code (issue #78), included in <see cref="CryptoDataFlowSliceCount" />.</summary>
    public int CryptoDependencyDataFlowSliceCount { get; set; }
}

public static partial class CryptoAnalyzer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly Regex QuotedSecret = new("\"(?<value>(?:[A-Za-z0-9+/]{32,}={0,2}|[A-Fa-f0-9]{32,}|-----BEGIN [^-]+-----[\\s\\S]*?-----END [^-]+-----))\"", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex QuotedLiteral = new("\"(?<value>[^\"\\r\\n]{8,})\"", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Identifier = new("\\b[A-Za-z_][A-Za-z0-9_]*\\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex RFunctionCall = new(@"(?<name>[A-Za-z_][\w\.:]*)\s*\(", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex CppFunctionCall = new(@"(?<name>[A-Za-z_][\w:]*)(?:\s*<[^>]+>)?\s*\(", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string GetCryptoAnalysis(string path, string? format = null, string? cryptoDataFlows = null)
    {
        var result = Analyze(path, BuildPreparationMode.None, ParseDataFlowDetail(cryptoDataFlows));
        return Export(result, format);
    }

    /// <summary>
    ///     Parses a <c>--crypto-dataflows</c>-style value (full|slices|none, case-insensitive;
    ///     null/empty is <see cref="CryptoDataFlowDetail.Full" />). Shared by the CLI option and
    ///     the MCP tool so both reject unknown values the same way.
    /// </summary>
    public static CryptoDataFlowDetail ParseDataFlowDetail(string? value)
    {
        var normalized = (value ?? "full").Trim().ToLowerInvariant();
        return normalized switch
        {
            "" or "full" => CryptoDataFlowDetail.Full,
            "slices" => CryptoDataFlowDetail.Slices,
            "none" => CryptoDataFlowDetail.None,
            _ => throw new ArgumentException($"Unsupported crypto data-flow detail: {value}. Supported values: full, slices, none.")
        };
    }

    public static string Export(CryptoAnalysisResult result, string? format = null) => CryptoBomExporter.Export(result, ParseFormat(format));

    /// <summary>
    ///     Serialize the result straight to <paramref name="stream" /> without materialising the
    ///     JSON as one contiguous string: the serializer's buffer stayed alive for the whole
    ///     document and passed the .NET array limit on large trees, which crashed the crypto
    ///     command with an uncatchable-looking OutOfMemoryException (issue #75). The stream path
    ///     writes incrementally; the string overload above stays for callers that need the whole
    ///     document in memory (the MCP server, tests).
    /// </summary>
    public static void Export(Stream stream, CryptoAnalysisResult result, string? format = null) => CryptoBomExporter.Export(stream, result, ParseFormat(format));

    public static void Export(Stream stream, CryptoAnalysisResult result, CryptoOutputFormat format) => CryptoBomExporter.Export(stream, result, format);

    /// <summary>
    ///     Crypto misuse findings as WeaknessCandidate-shaped entries so dataflows and crypto
    ///     converge on one weakness list (agent-context and downstream consumers get a single
    ///     CWE-stamped queue). Ids are prefixed `wcc` to never collide with dataflow `wc` ids.
    /// </summary>
    public static List<WeaknessCandidate> BuildWeaknessCandidates(CryptoAnalysisResult result) => result.Findings
        .Select((finding, index) =>
        {
            var evidence = new List<string> { finding.Summary, $"Rule {finding.RuleId}" };
            if (finding.Recommendation is not null)
            {
                evidence.Add($"Recommendation: {finding.Recommendation}");
            }

            return new WeaknessCandidate
            {
                Id = $"wcc{index + 1}",
                Kind = "InsecureCryptoUsageCandidate",
                Cwe = finding.Cwe ?? CweForRule(finding.RuleId),
                Confidence = finding.ReachableFromEntryPoint ? "High" : finding.Confidence,
                Severity = finding.Severity.ToLowerInvariant(),
                ConfidenceReasons = finding.ReachableFromEntryPoint
                    ? [$"Crypto misuse is reachable from entry point(s) {string.Join(", ", finding.EntryPointIds.Take(3))}."]
                    : ["Crypto misuse detected statically; no entry-point reachability established."],
                SourceLocation = $"{finding.Location.FileName}:{finding.Location.LineNumber}:{finding.Location.ColumnNumber}",
                SinkLocation = $"{finding.Location.FileName}:{finding.Location.LineNumber}:{finding.Location.ColumnNumber}",
                SinkCategory = "crypto",
                Route = finding.RuleId,
                Purls = [],
                Evidence = evidence,
                Summary = finding.Summary
            };
        })
        .ToList();

    /// <summary>The most specific CWE for each crypto rule; anything unmapped is a broken or risky algorithm (CWE-327).</summary>
    private static string CweForRule(string? ruleId) => ruleId switch
    {
        "DOSAI-CRYPTO-HARDCODED-MATERIAL" => "CWE-321",
        "DOSAI-CRYPTO-STATIC-IV" => "CWE-1204",
        "DOSAI-CRYPTO-LOW-PBKDF2-ITERATIONS" or "DOSAI-CRYPTO-WEAK-KDF" or "DOSAI-CRYPTO-WEAK-KDF-PRF" => "CWE-916",
        "DOSAI-CRYPTO-WEAK-HASH-MD5" or "DOSAI-CRYPTO-WEAK-HASH-SHA1" => "CWE-328",
        "DOSAI-CRYPTO-INSECURE-RNG" => "CWE-338",
        "DOSAI-CRYPTO-TLS-CERT-VALIDATION-DISABLED" or "DOSAI-CRYPTO-TLS-CERT-VALIDATION-CUSTOM" => "CWE-295",
        "DOSAI-CRYPTO-JWT-NONE" or "DOSAI-CRYPTO-JWT-VALIDATION-DISABLED" => "CWE-347",
        "DOSAI-CRYPTO-WEAK-KEY-SIZE" => "CWE-326",
        "DOSAI-CRYPTO-RSA-PKCS1-ENCRYPTION" => "CWE-780",
        "DOSAI-CRYPTO-NON-CONSTANT-TIME-COMPARE" => "CWE-208",
        "DOSAI-CRYPTO-OBSOLETE-API" => "CWE-477",
        "DOSAI-CRYPTO-EXPERIMENTAL-TLS-API" or "DOSAI-CRYPTO-EXPERIMENTAL-HPKE" or "DOSAI-CRYPTO-EXPERIMENTAL-PQC-API" => "CWE-1357",
        _ => "CWE-327"
    };

    public static CryptoAnalysisResult Analyze(string path, BuildPreparationMode buildPreparation = BuildPreparationMode.None)
        => Analyze(path, methodsSlice: null, buildPreparation);

    /// <summary>
    ///     Callers that already hold a <see cref="MethodsSlice"/> (or its reachability index)
    ///     pass it here instead of forcing a second full methods-pipeline run and a JSON round trip.
    ///     Runs on a dedicated thread with <see cref="DedicatedStack.AnalysisStackSize" /> of stack:
    ///     the C#/VB operation walk asks Roslyn for <c>IOperation</c> trees, and the operation
    ///     factory recurses roughly one frame set per call in a chain, so a long fluent chain
    ///     overflows the default main-thread stack and terminates the process - an uncatchable
    ///     failure that writes no output (owasp-dep-scan/dosai#60).
    /// </summary>
    public static CryptoAnalysisResult Analyze(string path, MethodsSlice? methodsSlice, BuildPreparationMode buildPreparation = BuildPreparationMode.None)
        => Analyze(path, methodsSlice, buildPreparation, CryptoDataFlowDetail.Full);

    public static CryptoAnalysisResult Analyze(string path, BuildPreparationMode buildPreparation, CryptoDataFlowDetail dataFlowDetail)
        => Analyze(path, methodsSlice: null, buildPreparation, dataFlowDetail);

    /// <param name="dataFlowDetail">
    ///     Trims <see cref="CryptoAnalysisResult.CryptoDataFlows" /> after the slice-id correlation
    ///     has run, so a detail below <see cref="CryptoDataFlowDetail.Full" /> drops the graph the
    ///     output does not need instead of pinning it through serialization.
    /// </param>
    public static CryptoAnalysisResult Analyze(string path, MethodsSlice? methodsSlice, BuildPreparationMode buildPreparation, CryptoDataFlowDetail dataFlowDetail)
        => Analyze(path, methodsSlice, buildPreparation, dataFlowDetail, methodsReportPath: null, dataFlowsReportPath: null);

    /// <param name="methodsReportPath">
    ///     A <c>methods</c> report already written for <paramref name="path" /> (issue #106): used
    ///     instead of building the methods slice when it is for this path, of a compatible schema
    ///     version and complete; otherwise the slice is built and <c>Diagnostics</c> says why.
    ///     Ignored when <paramref name="methodsSlice" /> is given.
    /// </param>
    /// <param name="dataFlowsReportPath">
    ///     A <c>dataflows</c> report already written for <paramref name="path" /> whose pattern packs
    ///     include <c>crypto</c>: its crypto-pack slices stand in for the second data-flow walk
    ///     (see <see cref="ReportReuse.CryptoView" />); otherwise the walk runs and <c>Diagnostics</c> says why.
    /// </param>
    public static CryptoAnalysisResult Analyze(string path, MethodsSlice? methodsSlice, BuildPreparationMode buildPreparation, CryptoDataFlowDetail dataFlowDetail, string? methodsReportPath, string? dataFlowsReportPath)
        => DedicatedStack.Run("Dosai crypto analysis", () => AnalyzeCore(path, methodsSlice, buildPreparation, dataFlowDetail, methodsReportPath, dataFlowsReportPath));

    private static CryptoAnalysisResult AnalyzeCore(string path, MethodsSlice? methodsSlice, BuildPreparationMode buildPreparation, CryptoDataFlowDetail dataFlowDetail, string? methodsReportPath, string? dataFlowsReportPath)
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

        DebugLog.Measure("crypto.build-preparation", () => BuildPreparation.Prepare(path, buildPreparation));
        var files = GetSourceFiles(path);
        var result = new CryptoAnalysisResult { Metadata = TransparencyBuilder.CreateMetadata(path) };
        DebugLog.Count("source files discovered", files.Count);
        CryptoReachability reachability;
        using (DebugLog.Phase("crypto.reachability"))
        {
            if (methodsSlice is null && !string.IsNullOrWhiteSpace(methodsReportPath))
            {
                methodsSlice = ReportReuse.LoadMethods(methodsReportPath, path, result.Diagnostics);
            }

            reachability = methodsSlice is null
                ? BuildReachability(path, result.Diagnostics)
                : CryptoReachability.From(methodsSlice, result.Diagnostics);
        }
        result.Statistics.FilesAnalyzed = files.Count;

        using (DebugLog.Phase("crypto.dotnet-sources"))
        {
            AnalyzeDotNetSources(path, files, reachability, result);
        }
        using (DebugLog.Phase("crypto.text-sources"))
        {
            AnalyzeTextSources(path, files, reachability, result);
        }
        var cryptoDataFlowSliceCount = 0;
        using (DebugLog.Phase("crypto.dataflow-correlation"))
        {
            cryptoDataFlowSliceCount = AttachCryptoDataFlows(path, result, dataFlowsReportPath);
        }
        var cryptoDependencyDataFlowSliceCount = result.CryptoDataFlows?.Statistics.DependencySliceCount ?? 0;

        result.Assets = result.Assets.OrderBy(a => a.Location.FileName, StringComparer.Ordinal).ThenBy(a => a.Location.LineNumber).ThenBy(a => a.Id, StringComparer.Ordinal).ToList();
        result.Operations = result.Operations.OrderBy(o => o.Location.FileName, StringComparer.Ordinal).ThenBy(o => o.Location.LineNumber).ThenBy(o => o.Id, StringComparer.Ordinal).ToList();
        result.Materials = result.Materials.OrderBy(m => m.Location.FileName, StringComparer.Ordinal).ThenBy(m => m.Location.LineNumber).ThenBy(m => m.Id, StringComparer.Ordinal).ToList();
        result.Protocols = result.Protocols.OrderBy(p => p.Location.FileName, StringComparer.Ordinal).ThenBy(p => p.Location.LineNumber).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
        result.Findings = result.Findings.OrderBy(f => f.Location.FileName, StringComparer.Ordinal).ThenBy(f => f.Location.LineNumber).ThenBy(f => f.Id, StringComparer.Ordinal).ToList();
        result.Statistics.AssetCount = result.Assets.Count;
        result.Statistics.OperationCount = result.Operations.Count;
        result.Statistics.MaterialCount = result.Materials.Count;
        result.Statistics.ProtocolCount = result.Protocols.Count;
        result.Statistics.FindingCount = result.Findings.Count;
        result.Statistics.ReachableFindingCount = result.Findings.Count(f => f.ReachableFromEntryPoint);
        // Captured while the data flows were still attached: `none` detail drops them from the
        // result, but the slice count is a fact of the analysis and stays in the statistics.
        result.Statistics.CryptoDataFlowSliceCount = cryptoDataFlowSliceCount;
        result.Statistics.CryptoDependencyDataFlowSliceCount = cryptoDependencyDataFlowSliceCount;
        if (DebugLog.Enabled)
        {
            DebugLog.Count("crypto assets", result.Statistics.AssetCount);
            DebugLog.Count("crypto operations", result.Statistics.OperationCount);
            DebugLog.Count("crypto materials", result.Statistics.MaterialCount);
            DebugLog.Count("crypto protocols", result.Statistics.ProtocolCount);
            DebugLog.Count("crypto findings", result.Statistics.FindingCount);
            DebugLog.Count("crypto findings reachable from an entry point", result.Statistics.ReachableFindingCount);
            DebugLog.Count("crypto data-flow slices", result.Statistics.CryptoDataFlowSliceCount);
            DebugLog.Count("crypto data-flow slices inside dependency code", result.Statistics.CryptoDependencyDataFlowSliceCount);
        }

        // Trimming runs last, after the statistics and debug counts were taken from the full
        // graph: the detail level bounds the serialized output, not the analysis facts.
        ApplyDataFlowDetail(result, dataFlowDetail);
        // A read failure truncates what the report covers; the count says so to a caller
        // reading the exit code and the report.
        var unreadableFiles = readFailures.Count;
        if (unreadableFiles > 0)
        {
            result.Diagnostics.Add(string.Create(CultureInfo.InvariantCulture, $"{unreadableFiles} tree file read(s) failed (open or read); the report covers the readable remainder."));
        }
        return result;
    }

    /// <summary>
    ///     Runs the crypto-pattern data-flow analysis, correlates its slices onto the crypto
    ///     evidence, and returns the slice count. The full graph stays on the result: correlation
    ///     always runs (the slice-id properties survive every detail mode), and trimming is a
    ///     separate, explicit step (<see cref="ApplyDataFlowDetail" />) so callers that also want
    ///     graph sidecars can write them from the full graph first.
    /// </summary>
    private static int AttachCryptoDataFlows(string path, CryptoAnalysisResult result, string? dataFlowsReportPath)
    {
        try
        {
            var dataFlows = (string.IsNullOrWhiteSpace(dataFlowsReportPath) ? null : ReportReuse.LoadDataFlows(dataFlowsReportPath, path, result.Diagnostics))
                ?? DataFlowAnalyzer.Analyze(path, patternPacks: "crypto");
            result.CryptoDataFlows = dataFlows;
            CryptoDataFlowCorrelator.Attach(result, dataFlows);
            return dataFlows.Slices.Count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            result.Diagnostics.Add($"Crypto data-flow fallback: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    ///     Applies <see cref="CryptoDataFlowDetail" /> to an analyzed result: <see cref="CryptoDataFlowDetail.Slices" />
    ///     keeps the slices and only the nodes and edges they reference, <see cref="CryptoDataFlowDetail.None" />
    ///     drops <see cref="CryptoAnalysisResult.CryptoDataFlows" /> entirely (the slice-id
    ///     properties on the crypto evidence are already stamped and stay). Split from
    ///     <see cref="Analyze(string, MethodsSlice, BuildPreparationMode, CryptoDataFlowDetail)" />
    ///     so the CLI can write graph sidecars from the full graph before trimming; the trimmed
    ///     graph also stops pinning the full data-flow result through serialization.
    /// </summary>
    public static void ApplyDataFlowDetail(CryptoAnalysisResult result, CryptoDataFlowDetail dataFlowDetail)
    {
        switch (dataFlowDetail, result.CryptoDataFlows)
        {
            case (CryptoDataFlowDetail.None, _):
                result.CryptoDataFlows = null;
                break;
            case (CryptoDataFlowDetail.Slices, { } dataFlows):
                TrimToReferencedBySlices(dataFlows);
                break;
        }
    }

    /// <summary>
    ///     <see cref="CryptoDataFlowDetail.Slices" />: keeps the slices and only the nodes and
    ///     edges they reference (in the result's own order), so every slice and every
    ///     <c>dosai:crypto:dataFlowSliceIds</c> reference still resolves while the unreferenced
    ///     bulk of the graph becomes collectable. The statistics are recomputed over the retained
    ///     collections so the trimmed JSON stays self-consistent.
    ///     <para>
    ///         Referential integrity holds for every id-carrying collection, not just the slices:
    ///         <see cref="PackageReachability.NodeIds" />/<c>EdgeIds</c> and
    ///         <see cref="DangerousApiReachability.NodeIds" /> are pruned to the retained ids
    ///         (entries left with no id evidence of any kind are dropped), weakness candidates and
    ///         exploit chains lose trimmed node refs (<c>SourceId</c>/<c>SinkId</c>,
    ///         <c>SourceNodeId</c>/<c>SinkNodeId</c> become null - the finding itself stays), and
    ///         <see cref="SanitizedFlow.SourceIds" /> keeps only retained nodes. Slice ids are
    ///         never pruned (all slices are kept) and entry-point, weakness and method ids belong
    ///         to collections trimming does not touch.
    ///     </para>
    /// </summary>
    private static void TrimToReferencedBySlices(DataFlowResult dataFlows)
    {
        var referencedNodeIds = new HashSet<string>(StringComparer.Ordinal);
        var referencedEdgeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slice in dataFlows.Slices)
        {
            foreach (var nodeId in slice.NodeIds)
            {
                referencedNodeIds.Add(nodeId);
            }

            foreach (var edgeId in slice.EdgeIds)
            {
                referencedEdgeIds.Add(edgeId);
            }
        }

        dataFlows.Nodes = dataFlows.Nodes.Where(node => referencedNodeIds.Contains(node.Id)).ToList();
        dataFlows.Edges = dataFlows.Edges.Where(edge => referencedEdgeIds.Contains(edge.Id)).ToList();
        dataFlows.Statistics.NodeCount = dataFlows.Nodes.Count;
        dataFlows.Statistics.EdgeCount = dataFlows.Edges.Count;
        dataFlows.Statistics.SourceCount = dataFlows.Nodes.Count(node => node.IsSource);
        dataFlows.Statistics.SinkCount = dataFlows.Nodes.Count(node => node.IsSink);
        foreach (var package in dataFlows.PackageReachability)
        {
            package.NodeIds.RemoveAll(id => !referencedNodeIds.Contains(id));
            package.EdgeIds.RemoveAll(id => !referencedEdgeIds.Contains(id));
        }

        dataFlows.PackageReachability.RemoveAll(package => package.NodeIds.Count == 0 && package.EdgeIds.Count == 0 && package.SliceIds.Count == 0 && package.EntryPointIds.Count == 0);
        foreach (var api in dataFlows.DangerousApiReachability)
        {
            api.NodeIds.RemoveAll(id => !referencedNodeIds.Contains(id));
        }

        dataFlows.DangerousApiReachability.RemoveAll(api => api.NodeIds.Count == 0 && api.SliceIds.Count == 0 && api.EntryPointIds.Count == 0);
        foreach (var weakness in dataFlows.WeaknessCandidates)
        {
            if (weakness.SourceId is not null && !referencedNodeIds.Contains(weakness.SourceId)) weakness.SourceId = null;
            if (weakness.SinkId is not null && !referencedNodeIds.Contains(weakness.SinkId)) weakness.SinkId = null;
        }

        foreach (var chain in dataFlows.ExploitChains)
        {
            if (chain.SourceNodeId is not null && !referencedNodeIds.Contains(chain.SourceNodeId)) chain.SourceNodeId = null;
            if (chain.SinkNodeId is not null && !referencedNodeIds.Contains(chain.SinkNodeId)) chain.SinkNodeId = null;
        }

        foreach (var sanitized in dataFlows.SanitizedFlows)
        {
            sanitized.SourceIds.RemoveAll(id => !referencedNodeIds.Contains(id));
        }
    }

    /// <summary>A tree's text split the way <see cref="File.ReadAllLines(string)" /> splits the file it was parsed from.</summary>
    private static string[] CompiledLines(SyntaxTree tree)
    {
        var lines = new List<string>();
        using var reader = new StringReader(tree.GetText().ToString());
        while (reader.ReadLine() is { } line)
        {
            lines.Add(line);
        }

        return [.. lines];
    }

    private static CryptoOutputFormat ParseFormat(string? format)
    {
        var normalized = (format ?? "dosai").Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        return normalized switch
        {
            "" or "dosai" => CryptoOutputFormat.Dosai,
            "cyclonedx" or "cdx" => CryptoOutputFormat.CycloneDx,
            _ => throw new ArgumentException($"Unsupported crypto output format: {format}. Supported formats: dosai, cyclonedx.")
        };
    }

    private static void AnalyzeDotNetSources(string basePath, List<string> files, CryptoReachability reachability, CryptoAnalysisResult result)
    {
        // The per-family partition (issue #146): a mixed tree compiles one compilation per
        // reference-pack family; a single-family tree builds the one compilation it always did.
        var familyPartition = SourceFamilies.PartitionSources(basePath, files
            .Where(file => Path.GetExtension(file).Equals(Constants.CSharpSourceExtension, StringComparison.OrdinalIgnoreCase)
                || Path.GetExtension(file).Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase))
            .ToArray());
        foreach (var familyDiagnostic in familyPartition.Diagnostics.Where(familyDiagnostic => !result.Diagnostics.Contains(familyDiagnostic, StringComparer.Ordinal)))
        {
            result.Diagnostics.Add(familyDiagnostic);
        }

        var familyReferences = GetFamilyMetadataReferences(basePath, result.Diagnostics, familyPartition, out var aliasReferences);
        var csharpTrees = files.Where(file => Path.GetExtension(file).Equals(Constants.CSharpSourceExtension, StringComparison.OrdinalIgnoreCase))
            .Select(file => SafeFileRead.TryReadAllText(file, out var content)
                ? CSharpSourceParser.Parse(content, file, basePath, familyPartition.ParseVersion(file))
                : null)
            .OfType<CSharpSyntaxTree>().ToList();
        // Same rule as the methods pipeline: API-surface stubs beside their implementation stay
        // out of the compilation (issue #69).
        var partition = ReferenceSources.Partition(csharpTrees);
        csharpTrees = partition.Kept;
        result.Diagnostics.AddRange(ReferenceSources.Diagnostics(partition, TargetFrameworkDetection.ProjectContextRoot(Path.GetFullPath(basePath))));
        var globalUsings = GlobalUsings.Resolve(basePath);
        result.Diagnostics.AddRange(globalUsings.Diagnostics.Where(diagnostic => !result.Diagnostics.Contains(diagnostic, StringComparer.Ordinal)));
        var implicitUsingsTree = globalUsings.Tree;
        var vbTrees = files.Where(file => Path.GetExtension(file).Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase))
            .Select(file => SafeFileRead.TryReadAllText(file, out var content)
                ? (VisualBasicSyntaxTree)VisualBasicSyntaxTree.ParseText(content, path: file)
                : null)
            .OfType<VisualBasicSyntaxTree>().ToList();

        List<CSharpCompilation> csharpCompilations;
        Dictionary<string, CSharpCompilation> csharpHomeByPath;
        if (familyPartition.IsSingleFamily)
        {
            if (implicitUsingsTree is not null)
            {
                csharpTrees.Insert(0, familyPartition.SingleVersion is { } singleVersion ? CSharpSourceParser.AtLanguageVersion(implicitUsingsTree, singleVersion.Version) : implicitUsingsTree);
            }

            var csharpCompilation = CSharpCompilation.Create("Dosai.Crypto.CSharp", csharpTrees, familyReferences[0].References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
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

                var compilation = CSharpCompilation.Create("Dosai.Crypto.CSharp", trees, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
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
        AliasCompilations.Add(familyPartition, basePath, csharpCompilations, csharpHomeByPath, implicitUsingsTree?.FilePath, aliasReferences, diagnostic =>
        {
            if (!result.Diagnostics.Contains(diagnostic, StringComparer.Ordinal))
            {
                result.Diagnostics.Add(diagnostic);
            }
        });
        if (ExternAliases.UnappliedDiagnostic(basePath, csharpTrees.Where(tree => csharpHomeByPath.ContainsKey(tree.FilePath)).Select(tree => ((SyntaxTree)tree, (Compilation)csharpHomeByPath[tree.FilePath]))) is { } unappliedAliases)
        {
            result.Diagnostics.Add(unappliedAliases);
        }

        var vbCompilations = new List<VisualBasicCompilation>();
        var vbHomeByPath = new Dictionary<string, VisualBasicCompilation>(StringComparer.Ordinal);
        if (familyPartition.IsSingleFamily)
        {
            if (vbTrees.Count > 0)
            {
                var vbCompilation = VisualBasicCompilation.Create("Dosai.Crypto.VisualBasic", vbTrees, familyReferences[0].References, new VisualBasicCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
                vbCompilations.Add(vbCompilation);
                foreach (var tree in vbTrees)
                {
                    vbHomeByPath[tree.FilePath] = vbCompilation;
                }
            }
        }
        else
        {
            var vbByPath = new Dictionary<string, VisualBasicSyntaxTree>(StringComparer.Ordinal);
            foreach (var tree in vbTrees)
            {
                vbByPath.TryAdd(tree.FilePath, tree);
            }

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

                var compilation = VisualBasicCompilation.Create("Dosai.Crypto.VisualBasic", trees, references, new VisualBasicCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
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

        foreach (var tree in csharpTrees)
        {
            if (!csharpHomeByPath.TryGetValue(tree.FilePath, out var home))
            {
                continue;
            }

            if (OperationDepthGuard.Describe(tree) is { } csharpDepthDiagnostic) result.Diagnostics.Add(csharpDepthDiagnostic);
            var model = home.GetSemanticModel(tree);
            foreach (var operation in GetCSharpOperationRoots(tree.GetRoot()).Select(node => OperationDepthGuard.GetOperation(model, node)).Where(operation => operation is not null))
            {
                new CryptoOperationWalker(model, basePath, tree.FilePath, reachability, result).Visit(operation);
            }
            // The synthetic implicit-usings tree has no file behind it. The lines are the
            // compiled text rather than the file's: a trimmed reference source must not report
            // the declarations its compilation left out.
            if (!ReferenceEquals(tree, implicitUsingsTree))
            {
                AnalyzeLineFallback(basePath, tree.FilePath, CompiledLines(tree), reachability, result, language: "csharp", model, tree);
            }
        }

        foreach (var tree in vbTrees)
        {
            if (!vbHomeByPath.TryGetValue(tree.FilePath, out var home))
            {
                continue;
            }

            if (OperationDepthGuard.Describe(tree) is { } vbDepthDiagnostic) result.Diagnostics.Add(vbDepthDiagnostic);
            var model = home.GetSemanticModel(tree);
            foreach (var operation in GetVisualBasicOperationRoots(tree.GetRoot()).Select(node => OperationDepthGuard.GetOperation(model, node)).Where(operation => operation is not null))
            {
                new CryptoOperationWalker(model, basePath, tree.FilePath, reachability, result).Visit(operation);
            }
            if (SafeFileRead.TryReadAllLines(tree.FilePath) is { } vbLines)
            {
                AnalyzeLineFallback(basePath, tree.FilePath, vbLines, reachability, result, language: "vb", model, tree);
            }
        }
    }

    private static IEnumerable<SyntaxNode> GetCSharpOperationRoots(SyntaxNode root)
    {
        foreach (var method in root.DescendantNodes().OfType<CSharpSyntax.BaseMethodDeclarationSyntax>())
        {
            if (method.Body is not null) yield return method.Body;
            if (method.ExpressionBody is not null) yield return method.ExpressionBody;
            if (method is CSharpSyntax.ConstructorDeclarationSyntax { Initializer: not null } constructor) yield return constructor.Initializer;
        }

        foreach (var accessor in root.DescendantNodes().OfType<CSharpSyntax.AccessorDeclarationSyntax>())
        {
            if (accessor.Body is not null) yield return accessor.Body;
            if (accessor.ExpressionBody is not null) yield return accessor.ExpressionBody;
        }

        foreach (var localFunction in root.DescendantNodes().OfType<CSharpSyntax.LocalFunctionStatementSyntax>())
        {
            if (localFunction.Body is not null) yield return localFunction.Body;
            if (localFunction.ExpressionBody is not null) yield return localFunction.ExpressionBody;
        }

        foreach (var field in root.DescendantNodes().OfType<CSharpSyntax.BaseFieldDeclarationSyntax>())
        {
            foreach (var variable in field.Declaration.Variables)
            {
                if (variable.Initializer is not null) yield return variable.Initializer;
            }
        }

        foreach (var property in root.DescendantNodes().OfType<CSharpSyntax.PropertyDeclarationSyntax>())
        {
            if (property.Initializer is not null) yield return property.Initializer;
            if (property.ExpressionBody is not null) yield return property.ExpressionBody;
        }

        foreach (var indexer in root.DescendantNodes().OfType<CSharpSyntax.IndexerDeclarationSyntax>())
        {
            if (indexer.ExpressionBody is not null) yield return indexer.ExpressionBody;
        }

        foreach (var baseType in root.DescendantNodes().OfType<CSharpSyntax.PrimaryConstructorBaseTypeSyntax>())
        {
            yield return baseType;
        }

        foreach (var global in root.DescendantNodes().OfType<CSharpSyntax.GlobalStatementSyntax>())
        {
            yield return global.Statement;
        }
    }

    private static IEnumerable<SyntaxNode> GetVisualBasicOperationRoots(SyntaxNode root)
    {
        foreach (var methodBlock in root.DescendantNodes().OfType<VisualBasicSyntax.MethodBlockSyntax>())
        {
            foreach (var statement in methodBlock.Statements)
            {
                yield return statement;
            }
        }

        foreach (var accessorBlock in root.DescendantNodes().OfType<VisualBasicSyntax.AccessorBlockSyntax>())
        {
            foreach (var statement in accessorBlock.Statements)
            {
                yield return statement;
            }
        }

        foreach (var block in root.DescendantNodes().OfType<VisualBasicSyntax.MethodBlockBaseSyntax>().Where(block => block is VisualBasicSyntax.ConstructorBlockSyntax or VisualBasicSyntax.OperatorBlockSyntax))
        {
            foreach (var statement in block.Statements)
            {
                yield return statement;
            }
        }

        foreach (var field in root.DescendantNodes().OfType<VisualBasicSyntax.FieldDeclarationSyntax>())
        {
            foreach (var declarator in field.Declarators)
            {
                if (declarator.Initializer is not null) yield return declarator.Initializer;
                if (declarator.AsClause is VisualBasicSyntax.AsNewClauseSyntax asNew) yield return asNew;
            }
        }

        foreach (var property in root.DescendantNodes().OfType<VisualBasicSyntax.PropertyStatementSyntax>())
        {
            if (property.Initializer is not null) yield return property.Initializer;
            if (property.AsClause is VisualBasicSyntax.AsNewClauseSyntax asNew) yield return asNew;
        }
    }

    private static void AnalyzeTextSources(string basePath, List<string> files, CryptoReachability reachability, CryptoAnalysisResult result)
    {
        foreach (var file in files.Where(file => !Path.GetExtension(file).Equals(Constants.CSharpSourceExtension, StringComparison.OrdinalIgnoreCase) && !Path.GetExtension(file).Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase)))
        {
            if (SafeFileRead.TryReadAllLines(file) is { } lines)
            {
                AnalyzeLineFallback(basePath, file, lines, reachability, result, DetectLanguage(file));
            }
        }
    }

    private static void AnalyzeLineFallback(string basePath, string file, string[] lines, CryptoReachability reachability, CryptoAnalysisResult result, string language, SemanticModel? model = null, SyntaxTree? tree = null)
    {
        // Commented-out code is not a use: `// var md5 = MD5.Create();` must not report MD5.
        if (language is "csharp" or "vb")
        {
            lines = BlankComments(lines, language);
        }

        var binding = model is not null && tree is not null ? new FallbackBinding(model, tree) : null;
        var currentMethod = string.Empty;
        var currentClass = string.Empty;
        var currentNamespace = string.Empty;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (string.IsNullOrWhiteSpace(line))
            {
                // None of the per-line checks can match a blank line, and a hostile file of
                // blank lines must not pay the per-line regex budget.
                continue;
            }
            UpdateTextContext(line, language, ref currentNamespace, ref currentClass, ref currentMethod);
            if (!IsLikelyDeclarationLine(line, language))
            {
                foreach (var (symbol, column) in SymbolUses(line, language, index, binding, file, result))
                {
                    RecordCryptoUse(symbol, line, basePath, file, index + 1, column, currentNamespace, currentClass, currentMethod, reachability, result, source: language);
                }
            }

            DetectLiteralMaterial(line, basePath, file, index + 1, currentNamespace, currentClass, currentMethod, reachability, result);
            DetectLineMisuse(line, basePath, file, index + 1, currentNamespace, currentClass, currentMethod, reachability, result, semantic: language is "csharp" or "vb");
        }
    }

    /// <summary>
    ///     The crypto words of one line with their columns, one per name. With a syntax tree
    ///     each match is judged where it stands, and a name is taken at its first match that
    ///     counts; without one, a name is taken where its text first occurs.
    /// </summary>
    private static IEnumerable<(string Symbol, int Column)> SymbolUses(string line, string language, int lineIndex, FallbackBinding? binding, string file, CryptoAnalysisResult result)
    {
        if (binding is null)
        {
            foreach (var symbol in ExtractSymbolCandidates(line, language))
            {
                if (!result.ArgumentClassifiedTokens.Contains((file, lineIndex + 1, symbol.ToUpperInvariant())))
                {
                    yield return (symbol, Math.Max(1, line.IndexOf(symbol, StringComparison.Ordinal) + 1));
                }
            }

            yield break;
        }

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var judged = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in ManagedApiRegex().Matches(line))
        {
            var symbol = match.Value;
            if (taken.Contains(symbol) || result.ArgumentClassifiedTokens.Contains((file, lineIndex + 1, symbol.ToUpperInvariant())))
            {
                continue;
            }

            var count = judged.GetValueOrDefault(symbol);
            judged[symbol] = count + 1;
            if (count < MaxJudgedMatches && binding.IsNotAUse(lineIndex, match))
            {
                continue;
            }

            taken.Add(symbol);
            yield return (symbol, match.Index + 1);
        }
    }

    /// <summary>
    ///     The most matches of one name on one line that are looked up in the syntax tree; a
    ///     match past them keeps the text judgement, so a hostile line costs a bound.
    /// </summary>
    private const int MaxJudgedMatches = 256;

    /// <summary>The longest string literal that is read as an algorithm name.</summary>
    private const int MaxAlgorithmNameLength = 128;

    /// <summary>The words <see cref="ManagedApiRegex" /> matches that name an algorithm: a string literal that names one is a use.</summary>
    private static readonly HashSet<string> AlgorithmNames = new(StringComparer.Ordinal)
    {
        "AesGcm", "AesCcm", "Aes", "DES", "TripleDES", "RC2", "MD5", "SHA1", "SHA256", "SHA384", "SHA512", "RSA", "DSA",
        "ECDsa", "ECDiffieHellman", "X25519DiffieHellman", "X25519", "HMACMD5", "HMACSHA1", "HMACSHA256", "HMACSHA384",
        "HMACSHA512", "HMACSHA3_256", "HMACSHA3_384", "HMACSHA3_512", "Kmac128", "Kmac256", "KmacXof128", "KmacXof256",
        "HKDF", "SHA3_256", "SHA3_384", "SHA3_512", "Shake128", "Shake256", "Rijndael", "ChaCha20Poly1305",
        "CompositeMLKem", "CompositeMLDsa", "MLDsa", "MLKem", "SlhDsa", "Hpke"
    };

    /// <summary>
    ///     What the syntax tree of one file says about the words the line fallback matched
    ///     (issue #182). Positions are found by the line breaks the fallback's lines were split
    ///     on (CR and LF), which are fewer than the compiler's own.
    /// </summary>
    private sealed class FallbackBinding(SemanticModel model, SyntaxTree tree)
    {
        private readonly SourceText _text = tree.GetText();
        private List<int>? _lineStarts;
        private List<TextSpan>? _nameOfOperands;

        /// <summary>
        ///     Whether a match is known not to be a use of a crypto API: a name bound outside
        ///     the crypto framework, a word of a string that is more than an algorithm name, a
        ///     <c>nameof</c> operand, or directive text. A name that binds to nothing and text
        ///     in an inactive block are not known.
        /// </summary>
        public bool IsNotAUse(int lineIndex, Match match)
        {
            // The last identifier of the match is the one it names: ECB in CipherMode.ECB.
            _lineStarts ??= LineStarts(_text);
            if (lineIndex >= _lineStarts.Count || _lineStarts[lineIndex] + match.Index + match.Length > _text.Length)
            {
                return false;
            }

            var position = _lineStarts[lineIndex] + match.Index + match.Length - 1;
            var root = tree.GetRoot();
            var token = root.FindToken(position);
            if (!token.Span.Contains(position))
            {
                return root.FindTrivia(position).IsDirective;
            }

            if (InNameOf(position))
            {
                return true;
            }

            if (IsStringText(token))
            {
                return !IsAlgorithmName(token, match.Value);
            }

            // A member too deep to bind keeps the text judgement, as its operations are skipped.
            return token.Parent is { } node && OperationDepthGuard.IsSafe(node) && IsBoundToNonCrypto(node);
        }

        private static List<int> LineStarts(SourceText text)
        {
            var starts = new List<int> { 0 };
            for (var index = 0; index < text.Length; index++)
            {
                if (text[index] == '\n' || text[index] == '\r' && (index + 1 >= text.Length || text[index + 1] != '\n'))
                {
                    starts.Add(index + 1);
                }
            }

            return starts;
        }

        private bool InNameOf(int position)
        {
            _nameOfOperands ??= NameOfOperands();
            var low = 0;
            var high = _nameOfOperands.Count - 1;
            while (low <= high)
            {
                var middle = low + (high - low) / 2;
                if (position < _nameOfOperands[middle].Start)
                {
                    high = middle - 1;
                }
                else if (position >= _nameOfOperands[middle].End)
                {
                    low = middle + 1;
                }
                else
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>The operand spans of the file's <c>nameof</c> expressions, outermost only, in document order.</summary>
        private List<TextSpan> NameOfOperands()
        {
            var spans = new List<TextSpan>();
            foreach (var node in tree.GetRoot().DescendantNodes(node => !IsNameOf(node)).Where(IsNameOf))
            {
                spans.Add(node is VisualBasicSyntax.NameOfExpressionSyntax visualBasic
                    ? visualBasic.Argument.Span
                    : ((CSharpSyntax.InvocationExpressionSyntax)node).ArgumentList.Span);
            }

            return spans;
        }

        private bool IsNameOf(SyntaxNode node) => node is VisualBasicSyntax.NameOfExpressionSyntax
            // C# has no node for it: a method called nameof binds, the operator does not.
            || node is CSharpSyntax.InvocationExpressionSyntax { Expression: CSharpSyntax.IdentifierNameSyntax { Identifier.Text: "nameof" }, ArgumentList.Arguments.Count: 1 } invocation
            && (!OperationDepthGuard.IsSafe(invocation) || model.GetSymbolInfo(invocation).Symbol is null);

        private static bool IsStringText(SyntaxToken token) => token.RawKind is
            (int)CSharpSyntaxKind.StringLiteralToken or (int)CSharpSyntaxKind.Utf8StringLiteralToken
            or (int)CSharpSyntaxKind.SingleLineRawStringLiteralToken or (int)CSharpSyntaxKind.MultiLineRawStringLiteralToken
            or (int)CSharpSyntaxKind.Utf8SingleLineRawStringLiteralToken or (int)CSharpSyntaxKind.Utf8MultiLineRawStringLiteralToken
            or (int)CSharpSyntaxKind.InterpolatedStringTextToken
            or (int)VisualBasicSyntaxKind.StringLiteralToken or (int)VisualBasicSyntaxKind.InterpolatedStringTextToken;

        /// <summary>
        ///     Whether the whole value of the literal is an algorithm name that holds the matched
        ///     one: the name itself, the full name <c>CryptoConfig</c> takes, or algorithm names
        ///     joined by hyphens, as in <c>HMAC-SHA1</c>. An interpolated string has a value only
        ///     when its one part is text.
        /// </summary>
        private static bool IsAlgorithmName(SyntaxToken token, string name)
        {
            if (token.Parent is CSharpSyntax.InterpolatedStringTextSyntax text
                    && !(text.Parent is CSharpSyntax.InterpolatedStringExpressionSyntax { Contents.Count: 1 })
                || token.Parent is VisualBasicSyntax.InterpolatedStringTextSyntax basicText
                    && !(basicText.Parent is VisualBasicSyntax.InterpolatedStringExpressionSyntax { Contents.Count: 1 })
                // The format of an interpolation, {value:DES}, is not a string of its own.
                || token.Parent is CSharpSyntax.InterpolationFormatClauseSyntax
                    or VisualBasicSyntax.InterpolationFormatClauseSyntax)
            {
                return false;
            }

            var value = token.ValueText;
            if (!AlgorithmNames.Contains(name) || value.Length > MaxAlgorithmNameLength)
            {
                return false;
            }

            if (value == "System.Security.Cryptography." + name)
            {
                return true;
            }

            var parts = value.Split('-');
            return parts.Contains(name, StringComparer.Ordinal)
                && parts.All(part => part == "HMAC" || AlgorithmNames.Contains(part));
        }

        /// <summary>
        ///     Whether the name at <paramref name="node" /> binds to a symbol that is not a
        ///     crypto framework surface: a namespace outside it, or a type, or a member of a
        ///     type, that is not one of <see cref="IsCryptoFrameworkType" />.
        /// </summary>
        private bool IsBoundToNonCrypto(SyntaxNode node)
        {
            // A tuple element's name in a tuple literal is a label of the tuple, not a use.
            if (node.Parent is CSharpSyntax.NameColonSyntax { Parent: CSharpSyntax.ArgumentSyntax { Parent: CSharpSyntax.TupleExpressionSyntax } })
            {
                return true;
            }

            var symbol = SymbolAt(node);
            if (symbol is IAliasSymbol alias)
            {
                symbol = alias.Target;
            }

            switch (symbol)
            {
                case null or ITypeSymbol { TypeKind: TypeKind.Error }:
                    return false;
                case INamespaceSymbol space:
                    return !IsCryptoFrameworkNamespace(space);
                default:
                    var containing = symbol as INamedTypeSymbol ?? symbol.ContainingType;
                    return containing is not null && containing.TypeKind != TypeKind.Error && !IsCryptoFrameworkType(containing);
            }
        }

        private ISymbol? SymbolAt(SyntaxNode node) => node switch
        {
            // The name an alias or an anonymous type member declares.
            CSharpSyntax.IdentifierNameSyntax { Parent: CSharpSyntax.NameEqualsSyntax { Parent: CSharpSyntax.UsingDirectiveSyntax directive } } => model.GetDeclaredSymbol(directive)?.Target,
            CSharpSyntax.IdentifierNameSyntax { Parent: CSharpSyntax.NameEqualsSyntax { Parent: CSharpSyntax.AnonymousObjectMemberDeclaratorSyntax member } } => model.GetDeclaredSymbol(member),
            VisualBasicSyntax.ImportAliasClauseSyntax { Parent: VisualBasicSyntax.SimpleImportsClauseSyntax clause } => model.GetSymbolInfo(clause.Name).Symbol,
            CSharpSyntax.SimpleNameSyntax or VisualBasicSyntax.SimpleNameSyntax => model.GetSymbolInfo(node).Symbol,
            _ => model.GetDeclaredSymbol(node)
        };
    }

    /// <summary>
    ///     The lines with C# (`//`, `/* */`) or VB (`'`, `REM`) comment text replaced by spaces,
    ///     so columns stay put. String literals are kept: hardcoded material lives in them. C#
    ///     regular, verbatim and raw (`"""`) strings and character literals are skipped as units;
    ///     a block comment, verbatim or raw string may span lines.
    /// </summary>
    internal static string[] BlankComments(string[] lines, string language)
    {
        var output = new string[lines.Length];
        var inBlockComment = false;
        string? openString = null; // the terminator of a string spanning lines: """ (verbatim) or """"" (raw)
        for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            var chars = lines[lineIndex].ToCharArray();
            var index = 0;
            while (index < chars.Length)
            {
                if (inBlockComment)
                {
                    if (chars[index] == '*' && index + 1 < chars.Length && chars[index + 1] == '/')
                    {
                        chars[index] = chars[index + 1] = ' ';
                        index += 2;
                        inBlockComment = false;
                        continue;
                    }

                    chars[index++] = ' ';
                    continue;
                }

                if (openString is not null)
                {
                    if (openString == "\"\"\"" ? StartsWith(chars, index, "\"\"\"") : chars[index] == '"' && !(index + 1 < chars.Length && chars[index + 1] == '"'))
                    {
                        index += openString.Length;
                        openString = null;
                    }
                    else
                    {
                        index += chars[index] == '"' ? 2 : 1;
                    }

                    continue;
                }

                var c = chars[index];
                if (language == "vb")
                {
                    if (c == '"')
                    {
                        index++;
                        while (index < chars.Length && !(chars[index] == '"' && !(index + 1 < chars.Length && chars[index + 1] == '"')))
                        {
                            index += chars[index] == '"' ? 2 : 1;
                        }

                        index++;
                        continue;
                    }

                    if (c is '\'' or '\u2018' or '\u2019' || (StartsWith(chars, index, "REM", ignoreCase: true) && (index == 0 || char.IsWhiteSpace(chars[index - 1])) && (index + 3 == chars.Length || char.IsWhiteSpace(chars[index + 3]))))
                    {
                        Array.Fill(chars, ' ', index, chars.Length - index);
                        break;
                    }

                    index++;
                    continue;
                }

                if (c == '/' && index + 1 < chars.Length && chars[index + 1] == '/')
                {
                    Array.Fill(chars, ' ', index, chars.Length - index);
                    break;
                }

                if (c == '/' && index + 1 < chars.Length && chars[index + 1] == '*')
                {
                    chars[index] = chars[index + 1] = ' ';
                    index += 2;
                    inBlockComment = true;
                    continue;
                }

                if (StartsWith(chars, index, "\"\"\""))
                {
                    var close = new string(chars).IndexOf("\"\"\"", index + 3, StringComparison.Ordinal);
                    if (close < 0)
                    {
                        openString = "\"\"\"";
                        break;
                    }

                    index = close + 3;
                    continue;
                }

                if (c == '@' && index + 1 < chars.Length && chars[index + 1] == '"' || c == '$' && StartsWith(chars, index + 1, "@\"") || c == '@' && StartsWith(chars, index + 1, "$\""))
                {
                    index += c == '@' && chars[index + 1] == '"' ? 2 : 3;
                    while (index < chars.Length && !(chars[index] == '"' && !(index + 1 < chars.Length && chars[index + 1] == '"')))
                    {
                        index += chars[index] == '"' ? 2 : 1;
                    }

                    if (index >= chars.Length)
                    {
                        openString = "\"";
                        break;
                    }

                    index++;
                    continue;
                }

                if (c is '"' or '\'')
                {
                    index++;
                    while (index < chars.Length && chars[index] != c)
                    {
                        index += chars[index] == '\\' ? 2 : 1;
                    }

                    index++;
                    continue;
                }

                index++;
            }

            output[lineIndex] = new string(chars);
        }

        return output;

        static bool StartsWith(char[] chars, int index, string value, bool ignoreCase = false) =>
            index >= 0 && index + value.Length <= chars.Length &&
            string.Compare(new string(chars, index, value.Length), value, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) == 0;
    }

    private static void UpdateTextContext(string line, string language, ref string currentNamespace, ref string currentClass, ref string currentMethod)
    {
        var trimmed = line.Trim();
        if (language == "fsharp")
        {
            var moduleMatch = FSharpModuleRegex().Match(trimmed);
            if (moduleMatch.Success) currentNamespace = moduleMatch.Groups[1].Value;
            var typeMatch = FSharpTypeRegex().Match(trimmed);
            if (typeMatch.Success) currentClass = typeMatch.Groups[1].Value;
            var fnMatch = FSharpFunctionRegex().Match(trimmed);
            if (fnMatch.Success) currentMethod = fnMatch.Groups[1].Value;
        }
        else if (language == "r")
        {
            var fnMatch = RFunctionRegex().Match(trimmed);
            if (fnMatch.Success) currentMethod = fnMatch.Groups[1].Value;
        }
        else if (language == "cpp")
        {
            var fnMatch = CppFunctionRegex().Match(trimmed);
            if (fnMatch.Success)
            {
                currentClass = fnMatch.Groups["class"].Value.Length > 0 ? fnMatch.Groups["class"].Value : currentClass;
                currentMethod = fnMatch.Groups["name"].Value;
            }
        }
    }

    private static IEnumerable<string> ExtractSymbolCandidates(string line, string language)
    {
        var names = new List<string>();
        if (language == "r")
        {
            names.AddRange(RFunctionCall.Matches(line).Select(match => match.Groups["name"].Value));
        }
        else if (language == "cpp")
        {
            names.AddRange(CppFunctionCall.Matches(line).Select(match => match.Groups["name"].Value));
            names.AddRange(CApiRegex().Matches(line).Select(match => match.Value));
        }
        else
        {
            names.AddRange(ManagedApiRegex().Matches(line).Select(match => match.Value));
        }

        return names.Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsLikelyDeclarationLine(string line, string language)
    {
        var trimmed = line.Trim();
        if (language is "csharp" or "vb" or "text")
        {
            return DeclLineRegex().IsMatch(trimmed);
        }

        if (language == "fsharp")
        {
            return FSharpDeclRegex().IsMatch(trimmed) && !trimmed.Contains('=');
        }

        if (language == "cpp")
        {
            return CppDeclLineRegex().IsMatch(trimmed) && !trimmed.Contains('=');
        }

        return false;
    }

    private static void RecordCryptoUse(string symbol, string code, string basePath, string file, int line, int column, string? namespaceName, string? className, string? methodName, CryptoReachability reachability, CryptoAnalysisResult result, string source, CryptoClassification? classification = null, ISymbol? boundSymbol = null)
    {
        // A caller that classified from an argument (the one-shot hash APIs' HashAlgorithmName)
        // passes its classification in and still names the API called as the symbol evidence.
        classification ??= ClassifyCryptoSymbol(boundSymbol, symbol, code, source);
        if (classification is null)
        {
            return;
        }

        var location = CreateLocation(basePath, file, line, column);
        var methodId = ResolveMethodId(reachability, file, namespaceName, className, methodName);
        var entryPointIds = reachability.EntryPointsFor(methodId, file, methodName);
        var reachable = entryPointIds.Count > 0;
        var assetId = AddAsset(result, classification.Algorithm, classification.Family, classification.Strength, classification.Standard, location, reachable, entryPointIds, source);
        AddProtocolIfApplicable(result, classification, symbol, code, location, methodId, reachable, entryPointIds, source);
        var operationId = AddOperation(result, classification, symbol, code, location, methodId, methodName, className, namespaceName, reachable, entryPointIds, source);

        if (classification.FindingRule is not null)
        {
            AddFinding(result, classification.FindingRule, classification.Severity ?? "Medium", classification.Confidence ?? "High", classification.Summary ?? $"{classification.Algorithm} cryptographic usage requires review.", classification.Recommendation, location, methodId, reachable, entryPointIds, [assetId], [operationId], []);
        }
    }

    /// <summary>
    ///     Crypto APIs the .NET 11 reference pack marks <c>[Experimental]</c>, one rule per
    ///     diagnostic: the caller-driven TLS session types (System.Net.Security, SYSLIB5007),
    ///     HPKE (SYSLIB5009), and the post-quantum surface still under SYSLIB5006 - composite
    ///     ML-KEM and ML-DSA, SLH-DSA, and ML-DSA's mu and pre-hash members. Matched with word
    ///     boundaries and reported once per line and rule: the names share prefixes and
    ///     suffixes, so a substring check would report the same usage several times.
    /// </summary>
    private static readonly (Regex Pattern, string Rule, string Summary)[] ExperimentalCryptoApis =
    [
        (new Regex(@"\b(TlsContext|TlsSession|TlsBufferSession|TlsSocketSession|TlsOperationStatus)\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-EXPERIMENTAL-TLS-API", "Experimental caller-driven TLS session API is used (diagnostic SYSLIB5007)."),
        (new Regex(@"\b(Hpke|HpkeSender|HpkeRecipient|HpkeSuite|HpkeKem|HpkeKdf|HpkeAead)\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-EXPERIMENTAL-HPKE", "Experimental Hybrid Public Key Encryption (HPKE) API is used (diagnostic SYSLIB5009)."),
        (new Regex(@"\b(CompositeMLKem|CompositeMLKemAlgorithm|CompositeMLKemCng|CompositeMLDsa|CompositeMLDsaAlgorithm|CompositeMLDsaCng|SlhDsa|SlhDsaAlgorithm|SlhDsaCng|SlhDsaOpenSsl|SignMu|VerifyMu|SignPreHash|VerifyPreHash)\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-EXPERIMENTAL-PQC-API", "Experimental post-quantum cryptography API is used (diagnostic SYSLIB5006).")
    ];

    /// <summary>
    ///     Misuse visible in one line of any language. A check with a protocol version also
    ///     records the protocol it names. The certificate-callback checks tell an always-true
    ///     callback (validation disabled) from one with logic of its own (custom validation).
    /// </summary>
    private static readonly (Regex Pattern, string Rule, string Severity, string Summary, string Recommendation, string? Protocol)[] LineMisuseChecks =
    [
        (new Regex(@"\b\w*(?:CertificateCustomValidationCallback|CertificateValidationCallback|RemoteCertificateValidationCallback)\s*(?:\+?=)\s*(?:(?:\([^()]*\)|\w+)\s*=>\s*(?:true\b|\{\s*return\s+true\s*;\s*\})|delegate\s*(?:\([^()]*\))?\s*\{\s*return\s+true\s*;\s*\})", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-TLS-CERT-VALIDATION-DISABLED", "High", "TLS certificate validation callback accepts every certificate.", "Remove the callback, or validate the chain and pin explicitly.", null),
        (new Regex(@"\b\w*(?:CertificateCustomValidationCallback|CertificateValidationCallback)\s*(?:\+?=)(?:[^=]|$)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-TLS-CERT-VALIDATION-CUSTOM", "Medium", "A custom TLS certificate validation callback replaces platform validation.", "Keep platform validation (check sslPolicyErrors == None) and add pinning on top of it.", null),
        (new Regex(@"DangerousAcceptAnyServerCertificateValidator", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-TLS-CERT-VALIDATION-DISABLED", "High", "TLS certificate validation is explicitly disabled.", "Remove dangerous validation bypasses.", null),
        (new Regex(@"CipherMode\.ECB\b|\b(?:Try)?(?:En|De)cryptEcb\s*\(", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-ECB-MODE", "High", "ECB cipher mode is used.", "Use an authenticated mode such as AES-GCM, or CBC with random IV and authentication.", null),
        (new Regex(@"SecurityAlgorithms\.None\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-JWT-NONE", "High", "JWT 'none' signing algorithm is referenced.", "Require a strong signing algorithm and validate tokens.", null),
        (new Regex(@"\b(?:RequireSignedTokens|ValidateIssuerSigningKey)\s*=\s*false\b|\bSignatureValidator\s*=(?:[^=]|$)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-JWT-VALIDATION-DISABLED", "High", "JWT signature validation is disabled or replaced.", "Keep RequireSignedTokens and signing-key validation on, and do not override SignatureValidator.", null),
        (new Regex(@"\b(?:ValidateLifetime|RequireExpirationTime|ValidateAudience|ValidateIssuer)\s*=\s*false\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-JWT-VALIDATION-DISABLED", "Medium", "JWT claim validation (lifetime, audience or issuer) is disabled.", "Validate token lifetime, audience and issuer.", null),
        (new Regex(@"\b(?:SslProtocols|SecurityProtocolType)\.Ssl[23]\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-LEGACY-TLS", "High", "Legacy SSL protocol is referenced.", "Require TLS 1.2 or newer.", "SSL 3.0"),
        (new Regex(@"\b(?:SslProtocols|SecurityProtocolType)\.Tls\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-LEGACY-TLS", "High", "Legacy TLS 1.0 protocol is referenced.", "Require TLS 1.2 or newer.", "TLS 1.0"),
        (new Regex(@"\b(?:SslProtocols|SecurityProtocolType)\.Tls11\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-LEGACY-TLS", "Medium", "Legacy TLS 1.1 protocol is referenced.", "Require TLS 1.2 or newer.", "TLS 1.1"),
        (new Regex(@"RSAEncryptionPadding\.Pkcs1\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-RSA-PKCS1-ENCRYPTION", "Medium", "RSA encryption uses PKCS#1 v1.5 padding, which is open to padding-oracle attacks.", "Use RSAEncryptionPadding.OaepSHA256 or stronger.", null),
        (new Regex(@"ECCurve\.NamedCurves\.brainpoolP(?:160|192)[rt]1\b|\b(?:secp|prime|sect)(?:112|128|131|160|163|192)[rk]\d\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-WEAK-KEY-SIZE", "High", "An elliptic curve below 224 bits is used.", "Use NIST P-256 or stronger, or X25519/Ed25519.", null),
        (new Regex(@"\b\w*(?i:hash|hmac|mac|signature|digest|tag)\w*\s*\.\s*SequenceEqual\s*\(|\.SequenceEqual\s*\(\s*\w*(?i:hash|hmac|mac|signature|digest|tag)\w*\s*[,)]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-NON-CONSTANT-TIME-COMPARE", "Medium", "A MAC, hash or signature is compared with an early-exit comparison, which leaks timing.", "Compare with CryptographicOperations.FixedTimeEquals.", null),
        (new Regex(@"SSL_VERIFY_NONE", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking),
            "DOSAI-CRYPTO-TLS-CERT-VALIDATION-DISABLED", "High", "OpenSSL peer verification is disabled.", "Use SSL_VERIFY_PEER and verify hostnames.", null)
    ];

    private static void DetectLineMisuse(string line, string basePath, string file, int lineNumber, string? namespaceName, string? className, string? methodName, CryptoReachability reachability, CryptoAnalysisResult result, bool semantic = false)
    {
        foreach (var experimental in ExperimentalCryptoApis)
        {
            if (experimental.Pattern.Match(line) is not { Success: true } match)
            {
                continue;
            }

            var location = CreateLocation(basePath, file, lineNumber, match.Index + 1);
            var methodId = ResolveMethodId(reachability, file, namespaceName, className, methodName);
            var entryPointIds = reachability.EntryPointsFor(methodId, file, methodName);
            AddFinding(result, experimental.Rule, "Low", "High", experimental.Summary, "Pin the runtime version and review usages before relying on this API in production; the surface may still change.", location, methodId, entryPointIds.Count > 0, entryPointIds, [], [], []);
        }

        var disabledCallback = false;
        foreach (var check in LineMisuseChecks)
        {
            if (check.Pattern.Match(line) is not { Success: true } match)
            {
                continue;
            }

            // An always-true callback is the disabled case; the custom-callback check would
            // otherwise report the same assignment again.
            if (check.Rule == "DOSAI-CRYPTO-TLS-CERT-VALIDATION-CUSTOM" && disabledCallback)
            {
                continue;
            }

            disabledCallback |= check.Rule == "DOSAI-CRYPTO-TLS-CERT-VALIDATION-DISABLED";
            var location = CreateLocation(basePath, file, lineNumber, match.Index + 1);
            var methodId = ResolveMethodId(reachability, file, namespaceName, className, methodName);
            var entryPointIds = reachability.EntryPointsFor(methodId, file, methodName);
            if (check.Protocol is { } version)
            {
                AddProtocol(result, "TLS", version, check.Severity == "High" ? "weak" : "legacy", match.Value, location, methodId, entryPointIds.Count > 0, entryPointIds, "line-fallback");
            }

            AddFinding(result, check.Rule, check.Severity, "High", check.Summary, check.Recommendation, location, methodId, entryPointIds.Count > 0, entryPointIds, [], [], []);
        }

        // C# and VB read iteration counts from the bound call (constants folded, the
        // constructors' default included); a regex over the line took the first number in the
        // argument list, a salt size as often as the iteration count.
        var pbkdf2 = semantic ? Match.Empty : Rfc2898Regex().Match(line);
        if (pbkdf2.Success && int.TryParse(pbkdf2.Groups["iterations"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var iterations) && iterations < 100_000)
        {
            var location = CreateLocation(basePath, file, lineNumber, Math.Max(1, pbkdf2.Index + 1));
            var methodId = ResolveMethodId(reachability, file, namespaceName, className, methodName);
            var entryPointIds = reachability.EntryPointsFor(methodId, file, methodName);
            AddFinding(result, "DOSAI-CRYPTO-LOW-PBKDF2-ITERATIONS", "Medium", "Medium", $"PBKDF2 iteration count {iterations} is below the recommended baseline.", "Use at least 100,000 iterations, and prefer current platform guidance.", location, methodId, entryPointIds.Count > 0, entryPointIds, [], [], []);
        }
    }

    private static void DetectLiteralMaterial(string line, string basePath, string file, int lineNumber, string? namespaceName, string? className, string? methodName, CryptoReachability reachability, CryptoAnalysisResult result)
    {
        var materialNameKind = ClassifySensitiveMaterialName(line);
        var hasPem = line.Contains("-----BEGIN", StringComparison.OrdinalIgnoreCase);
        if (materialNameKind is null && !hasPem)
        {
            return;
        }

        var literalMatches = materialNameKind == "iv-or-nonce"
            ? QuotedLiteral.Matches(line).Cast<Match>()
            : QuotedSecret.Matches(line).Cast<Match>();
        foreach (var match in literalMatches)
        {
            var value = match.Groups["value"].Value;
            if (materialNameKind == "iv-or-nonce" && (value.Length < 8 || value.Any(char.IsWhiteSpace) || !AssignsToIvBefore(line, match.Index)))
            {
                // A log message or exception text that mentions an IV is prose, not an IV.
                continue;
            }
            if (materialNameKind != "iv-or-nonce" && value.Length < 32 && !value.Contains("BEGIN", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var materialType = value.Contains("BEGIN", StringComparison.OrdinalIgnoreCase) ? "private-key-or-certificate" : materialNameKind ?? "key-or-secret";
            var materialName = FindSensitiveMaterialIdentifier(line, materialType);
            var location = CreateLocation(basePath, file, lineNumber, Math.Max(1, match.Index + 1));
            var methodId = ResolveMethodId(reachability, file, namespaceName, className, methodName);
            var entryPointIds = reachability.EntryPointsFor(methodId, file, methodName);
            var materialId = $"cma{result.Materials.Count + 1}";
            result.Materials.Add(new CryptoMaterial
            {
                Id = materialId,
                Name = materialName,
                MaterialType = materialType,
                Storage = "hardcoded",
                RedactedValue = Redact(value),
                Fingerprint = Fingerprint(value),
                Confidence = value.Contains("BEGIN", StringComparison.OrdinalIgnoreCase) ? "High" : "Medium",
                MethodId = methodId,
                Location = location,
                ReachableFromEntryPoint = entryPointIds.Count > 0,
                EntryPointIds = entryPointIds,
                Properties = { ["identifier"] = materialName ?? string.Empty }
            });

            var rule = materialType == "iv-or-nonce" ? "DOSAI-CRYPTO-STATIC-IV" : "DOSAI-CRYPTO-HARDCODED-MATERIAL";
            var severity = "High";
            var summary = materialType == "iv-or-nonce" ? "Hardcoded IV/nonce material was detected." : "Hardcoded cryptographic key, token, or certificate-like material was detected.";
            AddFinding(result, rule, severity, "Medium", summary, "Load cryptographic material from a managed secret store or KMS and generate IVs/nonces per operation where required.", location, methodId, entryPointIds.Count > 0, entryPointIds, [], [], [materialId]);
        }
    }

    private static string AddAsset(CryptoAnalysisResult result, string algorithm, string family, string strength, string? standard, CodeLocation location, bool reachable, List<string> entryPointIds, string source)
    {
        var key = $"{algorithm}\u001f{family}\u001f{location.Path}\u001f{location.LineNumber}";
        var existing = result.Assets.FirstOrDefault(asset => asset.Properties.TryGetValue("dedupeKey", out var value) && value == key);
        if (existing is not null)
        {
            return existing.Id;
        }

        var id = $"cas{result.Assets.Count + 1}";
        result.Assets.Add(new CryptoAsset
        {
            Id = id,
            AssetType = "algorithm",
            Name = algorithm,
            Family = family,
            Strength = strength,
            Standard = standard,
            Location = location,
            ReachableFromEntryPoint = reachable,
            EntryPointIds = entryPointIds,
            Properties = { ["source"] = source, ["dedupeKey"] = key }
        });
        return id;
    }

    private static string AddOperation(CryptoAnalysisResult result, CryptoClassification classification, string symbol, string code, CodeLocation location, string? methodId, string? methodName, string? className, string? namespaceName, bool reachable, List<string> entryPointIds, string source)
    {
        var dedupeKey = $"{classification.Algorithm}\u001f{classification.OperationType}\u001f{location.Path}\u001f{location.LineNumber}";
        var existing = result.Operations.FirstOrDefault(operation => operation.Properties.TryGetValue("dedupeKey", out var value) && value == dedupeKey);
        if (existing is not null)
        {
            MergeUnique(existing.EntryPointIds, entryPointIds);
            existing.ReachableFromEntryPoint = existing.ReachableFromEntryPoint || reachable;
            existing.MethodId ??= methodId;
            existing.MethodName ??= methodName;
            existing.ClassName ??= className;
            existing.Namespace ??= namespaceName;
            if (source == "roslyn" && existing.Properties.TryGetValue("source", out var existingSource) && existingSource != "roslyn")
            {
                existing.Symbol = symbol;
                existing.Code = TrimCode(code);
                existing.Properties["source"] = source;
            }
            return existing.Id;
        }

        var operationId = $"cop{result.Operations.Count + 1}";
        result.Operations.Add(new CryptoOperation
        {
            Id = operationId,
            OperationType = classification.OperationType,
            Algorithm = classification.Algorithm,
            Symbol = symbol,
            MethodId = methodId,
            MethodName = methodName,
            ClassName = className,
            Namespace = namespaceName,
            Code = TrimCode(code),
            Location = location,
            ReachableFromEntryPoint = reachable,
            EntryPointIds = entryPointIds,
            Properties = { ["source"] = source, ["dedupeKey"] = dedupeKey }
        });
        return operationId;
    }

    private static void AddFinding(CryptoAnalysisResult result, string ruleId, string severity, string confidence, string summary, string? recommendation, CodeLocation location, string? methodId, bool reachable, List<string> entryPointIds, List<string> assetIds, List<string> operationIds, List<string> materialIds)
    {
        var dedupeKey = $"{ruleId}\u001f{location.Path}\u001f{location.LineNumber}";
        var existing = result.Findings.FirstOrDefault(finding => finding.Properties.TryGetValue("dedupeKey", out var existingKey) && existingKey == dedupeKey);
        if (existing is not null)
        {
            MergeUnique(existing.AssetIds, assetIds);
            MergeUnique(existing.OperationIds, operationIds);
            MergeUnique(existing.MaterialIds, materialIds);
            MergeUnique(existing.EntryPointIds, entryPointIds);
            existing.ReachableFromEntryPoint = existing.ReachableFromEntryPoint || reachable;
            existing.MethodId ??= methodId;
            return;
        }

        result.Findings.Add(new CryptoFinding
        {
            Id = $"cf{result.Findings.Count + 1}",
            RuleId = ruleId,
            Severity = severity,
            Confidence = confidence,
            Summary = summary,
            Recommendation = recommendation,
            Cwe = CweForRule(ruleId),
            MethodId = methodId,
            AssetIds = assetIds,
            OperationIds = operationIds,
            MaterialIds = materialIds,
            Location = location,
            ReachableFromEntryPoint = reachable,
            EntryPointIds = entryPointIds,
            Properties = { ["dedupeKey"] = dedupeKey }
        });
    }

    private static void AddProtocolIfApplicable(CryptoAnalysisResult result, CryptoClassification classification, string symbol, string code, CodeLocation location, string? methodId, bool reachable, List<string> entryPointIds, string source)
    {
        if (!classification.Family.Equals("protocol", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        AddProtocol(result, classification.Algorithm, InferProtocolVersion($"{symbol} {code}"), classification.Strength, symbol, location, methodId, reachable, entryPointIds, source);
    }

    private static void AddProtocol(CryptoAnalysisResult result, string name, string? version, string? strength, string symbol, CodeLocation location, string? methodId, bool reachable, List<string> entryPointIds, string source)
    {
        var dedupeKey = $"{name}\u001f{version}\u001f{location.Path}\u001f{location.LineNumber}";
        var existing = result.Protocols.FirstOrDefault(protocol => protocol.Properties.TryGetValue("dedupeKey", out var value) && value == dedupeKey);
        // The same line seen by the classifier (no version, generic strength) and by a version
        // check (`SslProtocols.Tls11`, legacy) is one protocol observation: the versioned,
        // weaker reading wins.
        existing ??= result.Protocols.FirstOrDefault(protocol =>
            protocol.Name == name && protocol.Location.Path == location.Path && protocol.Location.LineNumber == location.LineNumber &&
            (protocol.Version is null || version is null));
        if (existing is not null)
        {
            MergeUnique(existing.EntryPointIds, entryPointIds);
            existing.ReachableFromEntryPoint = existing.ReachableFromEntryPoint || reachable;
            if (existing.Version is null && version is not null)
            {
                existing.Version = version;
                existing.Symbol = symbol;
                existing.Properties["dedupeKey"] = dedupeKey;
            }

            if (StrengthRank(strength) < StrengthRank(existing.Strength))
            {
                existing.Strength = strength;
            }

            return;
        }

        result.Protocols.Add(new CryptoProtocol
        {
            Id = $"cpr{result.Protocols.Count + 1}",
            Name = name,
            Version = version,
            Strength = strength,
            Symbol = symbol,
            MethodId = methodId,
            Location = location,
            ReachableFromEntryPoint = reachable,
            EntryPointIds = entryPointIds,
            Properties = { ["source"] = source, ["dedupeKey"] = dedupeKey }
        });
    }

    private static int StrengthRank(string? strength) => strength?.ToLowerInvariant() switch
    {
        "weak" => 0,
        "legacy" => 1,
        "acceptable" => 2,
        "strong" => 3,
        _ => 4
    };

    private static string? InferProtocolVersion(string text)
    {
        if (text.Contains("Ssl2", StringComparison.OrdinalIgnoreCase) || text.Contains("SSLv2", StringComparison.OrdinalIgnoreCase)) return "SSL 2.0";
        if (text.Contains("Ssl3", StringComparison.OrdinalIgnoreCase) || text.Contains("SSLv3", StringComparison.OrdinalIgnoreCase)) return "SSL 3.0";
        if (text.Contains("Tls11", StringComparison.OrdinalIgnoreCase) || text.Contains("TLSv1_1", StringComparison.OrdinalIgnoreCase) || text.Contains("TLS1_1", StringComparison.OrdinalIgnoreCase)) return "TLS 1.1";
        if (text.Contains("Tls12", StringComparison.OrdinalIgnoreCase) || text.Contains("TLSv1_2", StringComparison.OrdinalIgnoreCase) || text.Contains("TLS1_2", StringComparison.OrdinalIgnoreCase)) return "TLS 1.2";
        if (text.Contains("Tls13", StringComparison.OrdinalIgnoreCase) || text.Contains("TLSv1_3", StringComparison.OrdinalIgnoreCase) || text.Contains("TLS1_3", StringComparison.OrdinalIgnoreCase)) return "TLS 1.3";
        if (Tls10Regex().IsMatch(text)) return "TLS 1.0";
        return null;
    }

    /// <summary>Whether an IV- or nonce-named target is assigned (`=`, `:`, a named argument) before <paramref name="literalIndex"/>.</summary>
    private static bool AssignsToIvBefore(string line, int literalIndex)
    {
        foreach (Match assignment in IvAssignment.Matches(line))
        {
            // The operator must not start "==", "=>" or "::"; the pattern stops at the operator
            // and this check reads the character after it, which a lookahead did before.
            var next = assignment.Index + assignment.Length;
            var follower = next < line.Length ? line[next] : '\0';
            var isAssignment = line[next - 1] == '='
                ? follower is not ('=' or '>')
                : follower != ':';
            if (isAssignment && assignment.Index < literalIndex && IsIvOrNonceName(assignment.Groups["name"].Value))
            {
                return true;
            }
        }

        return false;
    }

    // Lookaheads have no NonBacktracking form, so the pattern ends at the operator and
    // AssignsToIvBefore checks the character after it.
    private static readonly Regex IvAssignment = new(@"(?<name>[A-Za-z_]\w*)\s*[=:]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    [GeneratedRegex(@"^(?:namespace|module)\s+([\w\.]+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex FSharpModuleRegex();

    [GeneratedRegex(@"^type\s+(\w+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex FSharpTypeRegex();

    [GeneratedRegex(@"^(?:let|member)\s+(?:rec\s+)?(?:\w+\.)?(\w+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex FSharpFunctionRegex();

    [GeneratedRegex(@"^(\w+)\s*(?:<-|=)\s*function\s*\(", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex RFunctionRegex();

    [GeneratedRegex(@"(?:(?<class>\w+)::)?(?<name>\w+)\s*\([^;]*\)\s*(?:const\s*)?\{", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CppFunctionRegex();

    [GeneratedRegex(@"^(?:public|private|protected|internal|static|sealed|virtual|override|async|partial|extern|friend|shared|overrides|overridable|notinheritable|mustoverride|withevents|dim|sub|function)\b.*\([^;=]*\)\s*(?:=>|\{|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex DeclLineRegex();

    [GeneratedRegex(@"^(?:let|member)\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex FSharpDeclRegex();

    [GeneratedRegex(@"^[\w:<>\*&\s]+\s+\w+\s*\([^;]*\)\s*(?:const\s*)?\{?$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CppDeclLineRegex();

    [GeneratedRegex(@"Rfc2898DeriveBytes\s*\([^\n;]*(?<iterations>\b\d{1,6}\b)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Rfc2898Regex();

    [GeneratedRegex(@"\b(?:SslProtocols|SecurityProtocolType)\.Tls\b|\bTLSv1(?:_0)?\b|\bTLS1_0\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Tls10Regex();

    [GeneratedRegex(@"\b(EVP_[A-Za-z0-9_]+|AES_[A-Za-z0-9_]+|RSA_[A-Za-z0-9_]+|SSL_[A-Za-z0-9_]+|BCrypt[A-Za-z0-9_]+|NCrypt[A-Za-z0-9_]+|Crypt[A-Za-z0-9_]+)\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CApiRegex();

    [GeneratedRegex(@"\b(AesGcm|AesCcm|Aes|DES|TripleDES|RC2|MD5|SHA1|SHA256|SHA384|SHA512|RSA|DSA|ECDsa|ECDiffieHellman|X25519DiffieHellman|X25519|HMACMD5|HMACSHA1|HMACSHA256|HMACSHA384|HMACSHA512|HMACSHA3_256|HMACSHA3_384|HMACSHA3_512|Kmac128|Kmac256|KmacXof128|KmacXof256|HKDF|SP800108HmacCounterKdf|PasswordDeriveBytes|SHA3_256|SHA3_384|SHA3_512|Shake128|Shake256|Rijndael|RijndaelManaged|DSACryptoServiceProvider|X509CertificateLoader|SecurityProtocolType|Rfc2898DeriveBytes|RandomNumberGenerator|RNGCryptoServiceProvider|X509Certificate2|SslStream|SslProtocols|EncryptKeyWrap|EncryptKeyWrapPadded|DecryptKeyWrap|DecryptKeyWrapPadded|TryDecryptKeyWrap|TryDecryptKeyWrapPadded|GetKeyWrapLength|GetKeyWrapPaddedLength|TlsContext|TlsSession|TlsBufferSession|TlsSocketSession|TlsOperationStatus|CompositeMLKem|CompositeMLDsa|MLDsa|MLKem|SlhDsa|Hpke|HpkeSender|HpkeRecipient|HpkeSuite|ChaCha20Poly1305|CreateForKeyEncapsulation|System\.Random|Random|CipherMode\.ECB|SecurityAlgorithms\.None)\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ManagedApiRegex();

    private static string? ClassifySensitiveMaterialName(string line)
    {
        // Identifier keeps its backtracking engine on purpose: it splits one identifier into
        // CamelCase words, so the input is the length of a name, never the length of a file,
        // and its (?!...) lookahead has no NonBacktracking form.
        var identifiers = Identifier.Matches(line)
            .Select(match => match.Value)
            .Where(identifier => !IsLanguageKeyword(identifier))
            .ToList();
        if (identifiers.Any(IsIvOrNonceName)) return "iv-or-nonce";
        if (identifiers.Any(IsKeyOrSecretName)) return "key-or-secret";
        return null;
    }

    private static string? FindSensitiveMaterialIdentifier(string line, string materialType)
    {
        var identifiers = Identifier.Matches(line)
            .Select(match => match.Value)
            .Where(identifier => !IsLanguageKeyword(identifier))
            .ToList();
        Func<string, bool> predicate = materialType == "iv-or-nonce" ? IsIvOrNonceName : IsKeyOrSecretName;
        return identifiers.FirstOrDefault(predicate);
    }

    private static bool IsLanguageKeyword(string identifier) => identifier is "private" or "public" or "protected" or "internal" or "static" or "readonly" or "const" or "string" or "byte" or "var" or "new" or "return";

    private static bool IsIvOrNonceName(string identifier)
    {
        var tokens = SplitIdentifier(identifier).ToList();
        return tokens.Contains("iv", StringComparer.OrdinalIgnoreCase) || tokens.Contains("nonce", StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsKeyOrSecretName(string identifier)
    {
        var tokens = SplitIdentifier(identifier).ToList();
        return tokens.Contains("key", StringComparer.OrdinalIgnoreCase) ||
               tokens.Contains("secret", StringComparer.OrdinalIgnoreCase) ||
               tokens.Contains("token", StringComparer.OrdinalIgnoreCase) ||
               tokens.Contains("password", StringComparer.OrdinalIgnoreCase) ||
               identifier.Contains("privatekey", StringComparison.OrdinalIgnoreCase) ||
               identifier.Contains("clientsecret", StringComparison.OrdinalIgnoreCase) ||
               identifier.Contains("jwtsecret", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> SplitIdentifier(string identifier)
    {
        // Backtracking stays for this splitter on purpose: it runs on a single identifier (the
        // input is the length of a name, never a file) and its (?!...) lookahead has no
        // NonBacktracking form (RegexLinearTimeTests allowlists it).
        foreach (Match match in Regex.Matches(identifier, @"[A-Z]?[a-z]+|[A-Z]+(?![a-z])|\d+"))
        {
            yield return match.Value.ToLowerInvariant();
        }
    }

    private static void MergeUnique(List<string> target, IEnumerable<string> values)
    {
        foreach (var value in values.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            if (!target.Contains(value, StringComparer.Ordinal))
            {
                target.Add(value);
            }
        }
    }

    private static CryptoClassification? ClassifyCryptoSymbol(string symbol, string code, string source) =>
        ClassifyCryptoSymbol(null, symbol, code, source);

    /// <summary>Whether <paramref name="type" /> is one of the framework crypto surfaces the text classifier was written for, <c>System.Random</c> included: the types whose members a bound walk may classify by their text. Judged on the namespace chain's names, without rendering the type.</summary>
    private static bool IsCryptoFrameworkType(ITypeSymbol type)
    {
        if (type.Name == "Random" && type.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true })
        {
            return true;
        }

        // The TLS protocol configuration surface: classifying a SecurityProtocolType
        // assignment reads the version from the code, and the setter that carries it is
        // ServicePointManager's, outside the Security namespaces the prefixes name.
        if (type.Name is "ServicePointManager" or "SecurityProtocolType" &&
            type.ContainingNamespace is { Name: "Net", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })
        {
            return true;
        }

        return IsCryptoFrameworkNamespace(type.ContainingNamespace);
    }

    private static bool IsCryptoFrameworkNamespace(INamespaceSymbol? space)
    {
        var segments = new List<string>();
        for (var ns = space; ns is not null && !ns.IsGlobalNamespace; ns = ns.ContainingNamespace)
        {
            segments.Add(ns.Name);
        }

        segments.Reverse();
        var nsName = string.Join('.', segments);
        return IsNamespaceOrInside(nsName, "System.Security.Cryptography") ||
               IsNamespaceOrInside(nsName, "System.Security.Authentication") ||
               IsNamespaceOrInside(nsName, "System.Net.Security") ||
               IsNamespaceOrInside(nsName, "Microsoft.IdentityModel") ||
               IsNamespaceOrInside(nsName, "System.IdentityModel");
    }

    /// <summary>Whether a symbol is a native import: a <c>[DllImport]</c> extern method or a <c>[LibraryImport]</c> partial method. Its name is the native function's (<c>EVP_md5</c>), so the text classifier judges it as it always has.</summary>
    private static bool IsNativeImport(ISymbol symbol) =>
        symbol is IMethodSymbol method &&
        (method.GetDllImportData() is not null ||
         method.GetAttributes().Any(attribute => attribute.AttributeClass is { Name: "LibraryImportAttribute", ContainingNamespace: { Name: "InteropServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } }));

    /// <summary>Whether a symbol is a member declared outside the analyzed tree (metadata) whose declared signature names a crypto framework type, such as <c>X509Certificate2</c>: it is a use of that type however the member is named. A plain outside member whose name alone carries a crypto word does not qualify (issue #182).</summary>
    private static bool IsOutsideMemberWithCryptoSignature(ISymbol symbol)
    {
        if (symbol is not IMethodSymbol method || method.Locations.Any(location => location.IsInSource))
        {
            return false;
        }

        var declared = method.OriginalDefinition;
        return IsCryptoSignatureType(declared.ReturnType) ||
               declared.Parameters.Any(parameter => IsCryptoSignatureType(parameter.Type)) ||
               (declared.ContainingType is { IsExtension: true, ExtensionParameter: { } receiver } && IsCryptoSignatureType(receiver.Type));
    }

    private static bool IsCryptoSignatureType(ITypeSymbol type) => CryptoTypesIn(type).Any();

    private const int MaxTypePartDepth = 64;

    private static IEnumerable<ITypeSymbol> CryptoTypesIn(ITypeSymbol type)
    {
        var pending = new Stack<(ITypeSymbol Part, int Depth)>();
        var visited = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        pending.Push((type, 0));
        while (pending.TryPop(out var entry))
        {
            var (part, depth) = entry;
            if (!visited.Add(part) || part.TypeKind == TypeKind.Error)
            {
                continue;
            }

            if (IsCryptoFrameworkType(part))
            {
                yield return part;
                continue;
            }

            if (depth == MaxTypePartDepth)
            {
                continue;
            }

            foreach (var inner in PartsOf(part))
            {
                pending.Push((inner, depth + 1));
            }
        }
    }

    private static IEnumerable<ITypeSymbol> PartsOf(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => [array.ElementType],
        ITypeParameterSymbol parameter => parameter.ConstraintTypes,
        IFunctionPointerTypeSymbol pointer =>
        [
            pointer.Signature.ReturnType,
            .. pointer.Signature.Parameters.Select(parameter => parameter.Type),
        ],
        INamedTypeSymbol named => [.. named.TypeArguments, .. ContainingTypeOf(named)],
        _ => [],
    };

    private static IEnumerable<ITypeSymbol> ContainingTypeOf(INamedTypeSymbol type) =>
        type.ContainingType is { } containing ? [containing] : [];

    private static readonly SymbolDisplayFormat DeclaredSignatureFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.ExpandValueTuple);

    /// <summary>The text a call to a member from outside the tree is classified by: the member's declared text with tuple element names left out, so that neither the caller's type arguments nor a tuple's element names add a crypto word. A member that takes or returns a crypto framework type and whose own text names a crypto namespace keeps that text, so a crypto type argument of its containing type still labels it.</summary>
    private static string CryptoClassificationText(string symbol, IMethodSymbol method)
    {
        var isClassifiedByItsOwnText = TakesOrReturnsCryptoFrameworkType(method) && IsFrameworkQualified(symbol);
        var text = isClassifiedByItsOwnText ? symbol : DeclaredText(method.OriginalDefinition);
        IEnumerable<ITypeSymbol> searched = isClassifiedByItsOwnText
            ? [method.ReturnType]
            : [method.ReturnType, .. method.Parameters.Select(parameter => parameter.Type), .. ExtensionReceiverTypes(method)];
        var cryptoTypes = searched
            .SelectMany(CryptoTypesIn)
            .Select(type => Normalize(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return cryptoTypes.Count == 0 ? text : text + ":" + string.Join(",", cryptoTypes);
    }

    private static bool TakesOrReturnsCryptoFrameworkType(IMethodSymbol method) =>
        method.Parameters.Select(parameter => parameter.Type).Append(method.ReturnType).Any(type =>
        {
            while (type is IArrayTypeSymbol array)
            {
                type = array.ElementType;
            }

            return type.TypeKind != TypeKind.Error && IsCryptoFrameworkType(type);
        });

    private static bool IsFrameworkQualified(string symbol) =>
        symbol.Contains("System.Security.Cryptography", StringComparison.OrdinalIgnoreCase) ||
        symbol.Contains("System.Security.Authentication", StringComparison.OrdinalIgnoreCase) ||
        symbol.Contains("System.Net.Security", StringComparison.OrdinalIgnoreCase) ||
        symbol.Contains("Microsoft.IdentityModel", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<ITypeSymbol> ExtensionReceiverTypes(IMethodSymbol method) =>
        method.ContainingType is { IsExtension: true, ExtensionParameter: { } receiver } ? [receiver.Type] : [];

    private static string DeclaredText(IMethodSymbol declared)
    {
        var containingType = Normalize(declared.ContainingType?.ToDisplayString(DeclaredSignatureFormat) ?? string.Empty);
        var name = declared.MethodKind == MethodKind.Constructor ? ".ctor" : declared.Name;
        var parameters = string.Join(",", declared.Parameters.Select(parameter => Normalize(parameter.Type.ToDisplayString(DeclaredSignatureFormat))));
        return $"{containingType}.{name}({parameters})";
    }

    /// <summary>Whether a namespace name is <paramref name="ns" /> or inside it, on a segment boundary.</summary>
    private static bool IsNamespaceOrInside(string nsName, string ns) =>
        nsName.Equals(ns, StringComparison.Ordinal) || nsName.StartsWith(ns + ".", StringComparison.Ordinal);

    /// <summary>Whether a rendered symbol text opens on a crypto framework surface: the containing type prefixes <see cref="IsCryptoFrameworkType" /> already rendered into the text, checked without rendering again.</summary>
    private static bool HasCryptoFrameworkPrefix(string symbolText) =>
        HasTypePrefix(symbolText, "System.Security.Cryptography") ||
        HasTypePrefix(symbolText, "System.Security.Authentication") ||
        HasTypePrefix(symbolText, "System.Net.Security") ||
        HasTypePrefix(symbolText, "Microsoft.IdentityModel") ||
        HasTypePrefix(symbolText, "System.IdentityModel") ||
        HasTypePrefix(symbolText, "System.Net.ServicePointManager") ||
        HasTypePrefix(symbolText, "System.Random");

    /// <summary>Whether a rendered symbol opens on the type/namespace <paramref name="prefix" />, on a segment boundary.</summary>
    private static bool HasTypePrefix(string symbolText, string prefix) =>
        symbolText.Equals(prefix, StringComparison.Ordinal) ||
        symbolText.StartsWith(prefix + ".", StringComparison.Ordinal) ||
        symbolText.StartsWith(prefix + "(", StringComparison.Ordinal);

    /// <summary>
    ///     Classifies a symbol the walk bound. A bound symbol is judged by what it is, not by
    ///     its text: an enum member named <c>Random</c>, a source class named <c>Random</c>,
    ///     a call into a namespace <c>Rand.Core</c> and a method whose parameter type merely
    ///     mentions <c>System.Security.Cryptography</c> carry crypto words in their rendered
    ///     text, and none of them is a crypto API (issue #182). A native import, and a member
    ///     from outside the tree whose declared signature names a crypto type, are judged by
    ///     their text, such a member by the text <see cref="CryptoClassificationText" />
    ///     gives it. A symbol that binds to nothing (an error type) keeps the text
    ///     classification the line fallback relies on.
    /// </summary>
    private static CryptoClassification? ClassifyCryptoSymbol(ISymbol? boundSymbol, string symbol, string code, string source)
    {
        var symbolText = symbol;
        if (boundSymbol?.ContainingType is { } containingType &&
            containingType.TypeKind != TypeKind.Error &&
            !HasCryptoFrameworkPrefix(symbol) &&
            !IsCryptoFrameworkType(containingType) &&
            !IsNativeImport(boundSymbol))
        {
            if (boundSymbol is not IMethodSymbol method || !IsOutsideMemberWithCryptoSignature(method))
            {
                return null;
            }

            symbolText = CryptoClassificationText(symbol, method);
        }

        var codeText = code;

        // MACs and KDFs name the hash they are built on (HMACSHA256, HMACMD5, SP800108HmacCounterKdf),
        // so they are classified before the bare hashes their names contain.
        if (HasCryptoToken(symbolText, "SP800108HmacCounterKdf")) return Classify("KBKDF", "kdf", "strong", "key-derivation", "NIST SP 800-108");
        if (HasCryptoToken(symbolText, "HMACMD5")) return Classify("HMAC-MD5", "mac", "weak", "mac", "RFC 2104");
        if (HasCryptoToken(symbolText, "HMACSHA1")) return Classify("HMAC-SHA1", "mac", "acceptable", "mac", "RFC 2104");
        if (HasCryptoToken(symbolText, "HMACSHA3_256", "HMACSHA3_384", "HMACSHA3_512")) return Classify("HMAC-SHA3", "mac", "strong", "mac", "FIPS 202");
        if (HasCryptoToken(symbolText, "HMACSHA256", "HMACSHA384", "HMACSHA512", "HMAC(", "HMAC")) return Classify("HMAC", "mac", "strong", "mac", "RFC 2104");
        if (HasCryptoToken(symbolText, "Kmac128", "Kmac256", "KmacXof128", "KmacXof256")) return Classify("KMAC", "mac", "strong", "mac", "NIST SP 800-185");
        if (HasCryptoToken(symbolText, "HKDF")) return Classify("HKDF", "kdf", "strong", "key-derivation", "RFC 5869");
        if (HasCryptoToken(symbolText, "PasswordDeriveBytes"))
            return Classify("PBKDF1", "kdf", "weak", "key-derivation", "PKCS#5", rule: "DOSAI-CRYPTO-WEAK-KDF", severity: "Medium", summary: "PasswordDeriveBytes (PBKDF1) key derivation was detected.", recommendation: "Use Rfc2898DeriveBytes.Pbkdf2 with SHA-256 or stronger and a high iteration count.");
        if (HasCryptoToken(symbolText, "Rfc2898DeriveBytes", "PKCS5_PBKDF2_HMAC")) return Classify("PBKDF2", "kdf", "acceptable", "key-derivation", "PKCS#5");
        if (HasCryptoToken(symbolText, "Shake128", "Shake256")) return Classify("SHAKE", "xof", "strong", "hash", "FIPS 202");
        if (HasCryptoToken(symbolText, "SHA3_256", "SHA3_384", "SHA3_512")) return Classify("SHA-3", "hash", "strong", "hash", "FIPS 202");
        if (HasCryptoToken(symbolText, "MD5", "EVP_md5", "digest::digest") || codeText.Contains("algo = \"md5\"", StringComparison.OrdinalIgnoreCase))
            return Classify("MD5", "hash", "weak", rule: "DOSAI-CRYPTO-WEAK-HASH-MD5", severity: "High", summary: "MD5 hashing was detected.", recommendation: "Use SHA-256 or stronger for integrity, and password-specific hashing for passwords.");
        if (HasCryptoToken(symbolText, "SHA1", "SHA1CryptoServiceProvider", "EVP_sha1") || codeText.Contains("algo = \"sha1\"", StringComparison.OrdinalIgnoreCase))
            return Classify("SHA-1", "hash", "weak", rule: "DOSAI-CRYPTO-WEAK-HASH-SHA1", severity: "Medium", summary: "SHA-1 hashing was detected.", recommendation: "Use SHA-256 or stronger, unless required only for legacy non-security identifiers.");
        if (HasCryptoToken(symbolText, "Rijndael", "RijndaelManaged")) return Classify("AES", "symmetric", "acceptable", "encrypt/decrypt", "NIST");
        if (HasCryptoToken(symbolText, "DES", "TripleDES", "RC2", "EVP_des", "EVP_rc4"))
            return Classify(symbolText.Contains("Triple", StringComparison.OrdinalIgnoreCase) ? "3DES" : "DES/RC2/RC4", "symmetric", "weak", rule: "DOSAI-CRYPTO-WEAK-CIPHER", severity: "High", summary: "Weak or legacy symmetric cipher was detected.", recommendation: "Use AES-GCM or another approved authenticated encryption mode.");
        if (HasCryptoToken(symbolText, "AesGcm", "AES_gcm", "EVP_aes_256_gcm")) return Classify("AES-GCM", "symmetric", "strong", "encrypt/decrypt", "NIST");
        if (HasCryptoToken(symbolText, "AesCcm", "AES_ccm")) return Classify("AES-CCM", "symmetric", "strong", "encrypt/decrypt", "NIST");
        if (HasCryptoToken(symbolText, "ChaCha20Poly1305", "EVP_chacha20_poly1305")) return Classify("ChaCha20-Poly1305", "symmetric", "strong", "encrypt/decrypt", "RFC 8439");
        // Composite ML-KEM and ML-DSA pair the post-quantum algorithm with a classical one
        // (CompositeMLKemAlgorithm.MLKem768WithX25519, CompositeMLDsaAlgorithm.MLDsa65WithECDsaP256),
        // experimental under SYSLIB5006. They come before the pure algorithms, whose names they
        // contain: a framework-qualified symbol matches by substring.
        if (HasCryptoToken(symbolText, "CompositeMLKem")) return Classify("Composite ML-KEM", "key-agreement", "strong", "key-agreement/encapsulate", "draft-ietf-lamps-pq-composite-kem");
        if (HasCryptoToken(symbolText, "CompositeMLDsa")) return Classify("Composite ML-DSA", "signature", "strong", "sign", "draft-ietf-lamps-pq-composite-sigs");
        // HPKE (.NET 11 RC2, SYSLIB5009): a KEM, a KDF and an AEAD combined into public-key
        // encryption. Its suites name AES-GCM and X25519, so it comes before those branches.
        if (HasCryptoToken(symbolText, "Hpke", "HpkeSender", "HpkeRecipient", "HpkeSuite")) return Classify("HPKE", "pke", "strong", "encrypt/decrypt", "RFC 9180");
        // CMS KEMRecipientInfo (RFC 9629): EnvelopedCms encrypts to an ML-KEM certificate through
        // CmsRecipient.CreateForKeyEncapsulation, pure ML-KEM only in .NET 11 RC2. The decrypt
        // overloads take the MLKem or CompositeMLKem key and classify by its type.
        if (HasCryptoToken(symbolText, "CreateForKeyEncapsulation")) return Classify("ML-KEM", "key-agreement", "strong", "key-agreement/encapsulate", "RFC 9629");
        if (HasCryptoToken(symbolText, "MLKem")) return Classify("ML-KEM", "key-agreement", "strong", "key-agreement/encapsulate", "FIPS 203");
        if (HasCryptoToken(symbolText, "MLDsa")) return Classify("ML-DSA", "signature", "strong", "sign", "FIPS 204");
        if (HasCryptoToken(symbolText, "SlhDsa")) return Classify("SLH-DSA", "signature", "strong", "sign", "FIPS 205");
        // AES Key Wrap (RFC 3394) and its padded form (RFC 5649), introduced by the Aes key-wrap
        // methods in .NET 11; must be classified before the generic Aes branch so the key-wrap
        // purpose is preserved. The padded variants are matched first because the unpadded tokens
        // are strict prefixes that the word-boundary token match would otherwise stop short of.
        if (HasCryptoToken(symbolText, "EncryptKeyWrapPadded", "DecryptKeyWrapPadded", "TryDecryptKeyWrapPadded", "GetKeyWrapPaddedLength")) return Classify("AES Key Wrap", "key-wrap", "strong", "key-wrap/unwrap", "RFC 5649");
        if (HasCryptoToken(symbolText, "EncryptKeyWrap", "DecryptKeyWrap", "TryDecryptKeyWrap", "GetKeyWrapLength", "AES_wrap_key")) return Classify("AES Key Wrap", "key-wrap", "strong", "key-wrap/unwrap", "RFC 3394");
        if (HasCryptoToken(symbolText, "Aes", "AES_", "EVP_aes")) return Classify("AES", "symmetric", "acceptable", "encrypt/decrypt", "NIST");
        if (HasCryptoToken(symbolText, "RSA", "RSA_")) return Classify("RSA", "asymmetric", "acceptable", "sign/encrypt", "PKCS#1");
        if (HasCryptoToken(symbolText, "ECDsa", "ECDSA")) return Classify("ECDSA", "asymmetric", "strong", "sign", "FIPS 186");
        if (HasCryptoToken(symbolText, "DSA", "DSACryptoServiceProvider")) return Classify("DSA", "asymmetric", "weak", "sign", "FIPS 186", rule: "DOSAI-CRYPTO-WEAK-SIGNATURE", severity: "Medium", summary: "DSA signing was detected; FIPS 186-5 no longer approves DSA for signature generation.", recommendation: "Use ECDSA, Ed25519 or ML-DSA.");
        if (HasCryptoToken(symbolText, "ECDiffieHellman", "ECDH")) return Classify("ECDH", "key-agreement", "strong", "key-agreement");
        if (HasCryptoToken(symbolText, "X25519DiffieHellman", "X25519")) return Classify("X25519", "key-agreement", "strong", "key-agreement", "RFC 7748");
        if (HasCryptoToken(symbolText, "SHA256", "SHA384", "SHA512", "EVP_sha256", "EVP_sha512")) return Classify(symbolText.Contains("512", StringComparison.Ordinal) ? "SHA-512" : "SHA-2", "hash", "strong");
        if (HasCryptoToken(symbolText, "RandomNumberGenerator", "RNGCryptoServiceProvider", "RAND_bytes")) return Classify("CSPRNG", "random", "strong", "random");
        if (HasCryptoToken(symbolText, "System.Random", "Random", "rand", "srand")) return Classify("Non-cryptographic RNG", "random", "weak", "random", rule: "DOSAI-CRYPTO-INSECURE-RNG", severity: "Medium", summary: "Non-cryptographic random number generator was detected.", recommendation: "Use RandomNumberGenerator for security-sensitive randomness.");
        if (HasCryptoToken(symbolText, "X509Certificate2", "X509CertificateLoader", "X509_STORE", "CertificateRequest")) return Classify("X.509", "certificate", "unknown", "certificate");
        if (HasCryptoToken(symbolText, "SslStream", "SSL_CTX", "SslProtocols", "SecurityProtocolType", "TlsContext", "TlsSession", "TlsBufferSession", "TlsSocketSession", "TlsOperationStatus", "TLS")) return Classify("TLS", "protocol", "acceptable", "transport-security", "TLS");
        if (HasCryptoToken(symbolText, "SecurityAlgorithms.None")) return Classify("JWT none", "signature", "weak", "sign", rule: "DOSAI-CRYPTO-JWT-NONE", severity: "High", summary: "JWT 'none' algorithm was detected.", recommendation: "Require strong token signing and validation.");
        if (HasCryptoToken(symbolText, "openssl::", "sodium::", "digest::")) return Classify(symbol, "library", "unknown", "library");
        return null;

        CryptoClassification Classify(string algorithm, string family, string strength, string operationType = "use", string? standard = null, string? rule = null, string? severity = null, string? summary = null, string? recommendation = null) =>
            new(algorithm, family, strength, operationType, standard, rule, severity, "High", summary, recommendation);
    }

    private static bool ContainsAny(string value, params string[] candidates) => candidates.Any(candidate => value.Contains(candidate, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    ///     The algorithm a <c>HashAlgorithmName</c> value names, when it is a compile-time
    ///     constant: a static property (<c>HashAlgorithmName.MD5</c>, also through
    ///     <c>using static</c>) or a <c>new HashAlgorithmName("MD5")</c> with a constant string.
    ///     Null when the value is computed at run time (a local, <c>Parse</c>, a parameter).
    ///     Read by the PBKDF2 PRF check and by the one-shot hash APIs' argument rule (issue
    ///     #134).
    /// </summary>
    internal static string? HashAlgorithmNameOf(IOperation value, SemanticModel? model = null) => HashAlgorithmNameOf(value, model, 0);

    private static string? HashAlgorithmNameOf(IOperation value, SemanticModel? model, int depth)
    {
        while (value is IConversionOperation conversion)
        {
            value = conversion.Operand;
        }

        switch (value)
        {
            case IPropertyReferenceOperation { Property.ContainingType.Name: "HashAlgorithmName" } property:
                return property.Property.Name;
            case IObjectCreationOperation { Arguments: [{ Value.ConstantValue: { HasValue: true, Value: string name } }] }:
                return name;
            case IFieldReferenceOperation { Field: { IsReadOnly: true, IsStatic: true } field } when model is not null && depth < 4 && !AssignedInStaticConstructor(field):
                // A static readonly field is as constant as its initializer: `static readonly
                // HashAlgorithmName Weak = HashAlgorithmName.MD5`. An instance field is left
                // alone (a constructor may store another value), and so is a static one a
                // static constructor assigns.
                foreach (var reference in field.DeclaringSyntaxReferences)
                {
                    if (reference.GetSyntax() is CSharpSyntax.VariableDeclaratorSyntax { Initializer: { } initializer }
                        && OperationDepthGuard.GetOperation(ReferenceEquals(reference.SyntaxTree, model.SyntaxTree) ? model : model.Compilation.GetSemanticModel(reference.SyntaxTree), initializer.Value) is { } initial)
                    {
                        return HashAlgorithmNameOf(initial, model, depth + 1);
                    }
                }

                return null;
            default:
                return null;
        }
    }

    private static bool AssignedInStaticConstructor(IFieldSymbol field)
    {
        foreach (var constructor in field.ContainingType.StaticConstructors)
        {
            foreach (var reference in constructor.DeclaringSyntaxReferences)
            {
                foreach (var assignment in reference.GetSyntax().DescendantNodes().OfType<CSharpSyntax.AssignmentExpressionSyntax>())
                {
                    var target = assignment.Left switch
                    {
                        CSharpSyntax.IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                        CSharpSyntax.MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
                        _ => null
                    };
                    if (string.Equals(target, field.Name, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool HasCryptoToken(string symbol, params string[] candidates)
    {
        var frameworkQualified = IsFrameworkQualified(symbol);
        foreach (var candidate in candidates)
        {
            // `rand`/`srand` are C free functions: they match as the called name itself, never
            // as a namespace segment (`Rand.Core.Loaded.Roll()` is not the C library's rand,
            // however its first segment reads).
            if (candidate is "rand" or "srand")
            {
                var parenIndex = symbol.IndexOf('(');
                var namePart = parenIndex < 0 ? symbol : symbol[..parenIndex];
                var segmentStart = Math.Max(namePart.LastIndexOf('.'), namePart.LastIndexOf("::", StringComparison.Ordinal)) + 1;
                if (string.Equals(namePart[segmentStart..], candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                continue;
            }

            if (HasCryptoTokenPrefix(symbol, candidate) || HasCryptoTokenPrefix(symbol, $"System.{candidate}"))
            {
                return true;
            }

            if ((candidate.Contains('_', StringComparison.Ordinal) || candidate.Contains("::", StringComparison.Ordinal)) && symbol.Contains(candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (frameworkQualified && ContainsIdentifierToken(symbol, candidate))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Whether <paramref name="candidate"/> occurs in <paramref name="symbol"/> as an identifier
    ///     word: at the start of a segment or a camel-case hump (`GetRSAPublicKey`, `TripleDES`),
    ///     and not running on into a lowercase continuation. A plain substring test classified
    ///     `Describe` as DES and `UniversalTagNumber` as RSA.
    /// </summary>
    private static bool ContainsIdentifierToken(string symbol, string candidate)
    {
        for (var index = symbol.IndexOf(candidate, StringComparison.OrdinalIgnoreCase); index >= 0; index = symbol.IndexOf(candidate, index + 1, StringComparison.OrdinalIgnoreCase))
        {
            var startsWord = index == 0 ||
                             !char.IsLetterOrDigit(symbol[index - 1]) ||
                             (char.IsUpper(symbol[index]) && (char.IsLower(symbol[index - 1]) || char.IsDigit(symbol[index - 1])));
            var end = index + candidate.Length;
            var endsWord = end >= symbol.Length || !char.IsLetter(candidate[^1]) || !char.IsLower(symbol[end]);
            if (startsWord && endsWord)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasCryptoTokenPrefix(string symbol, string candidate)
    {
        if (symbol.Equals(candidate, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!symbol.StartsWith(candidate, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var suffix = symbol[candidate.Length..];
        if (suffix.Length == 0)
        {
            return true;
        }

        if (suffix[0] is '.' or '_' || suffix.StartsWith("::", StringComparison.Ordinal))
        {
            return true;
        }

        if (candidate.Length <= 3 && char.IsDigit(suffix[0]))
        {
            return true;
        }

        return candidate.Equals("TLS", StringComparison.OrdinalIgnoreCase) &&
               suffix[0] is 'v' or 'V' &&
               (suffix.Length == 1 || char.IsDigit(suffix[1]) || suffix[1] is '_' or '.' or ':');
    }

    private static string? ResolveMethodId(CryptoReachability reachability, string file, string? namespaceName, string? className, string? methodName)
    {
        return reachability.ResolveMethodId(file, namespaceName, className, methodName);
    }

    private static CodeLocation CreateLocation(string basePath, string file, int line, int column) => new()
    {
        Path = SafeRelativePath(basePath, file),
        FileName = Path.GetFileName(file),
        LineNumber = line,
        ColumnNumber = column
    };

    private static string SafeRelativePath(string basePath, string file) => Directory.Exists(basePath) ? SourceDocumentPaths.RelativePath(basePath, file) : Path.GetFileName(file);

    private static string TrimCode(string code)
    {
        code = code.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        return code.Length <= 240 ? code : code[..240] + "…";
    }

    private static string Redact(string value) => value.Length <= 8 ? "***" : $"{value[..Math.Min(4, value.Length)]}***{value[^Math.Min(4, value.Length)..]}";

    private static string Fingerprint(string value)
    {
        var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value));
        return "sha256:" + Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string DetectLanguage(string file)
    {
        var extension = Path.GetExtension(file).ToLowerInvariant();
        if (extension is ".fs" or ".fsi" or ".fsx") return "fsharp";
        if (extension is ".r" or ".rmd" or ".qmd") return "r";
        if (extension is ".cpp" or ".cc" or ".cxx" or ".c" or ".h" or ".hpp" or ".hh") return "cpp";
        return "text";
    }

    private static List<string> GetSourceFiles(string path)
    {
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Constants.CSharpSourceExtension, Constants.VBSourceExtension, Constants.FSharpSourceExtension, ".fsi", ".fsx", ".r", ".rmd", ".qmd", ".cpp", ".cc", ".cxx", ".c", ".h", ".hpp", ".hh"
        };
        if (File.Exists(path))
        {
            return extensions.Contains(Path.GetExtension(path)) ? [path] : [];
        }

        return SafeFileRead.EnumerateTreeFiles(path)
            .Where(file => extensions.Contains(Path.GetExtension(file)))
            // The source-file rule methods and dataflows apply, so the three commands analyze
            // the same files (committed `*.g.cs` generator output included).
            .Where(file => !PathSegments.IsBuildOutputOrGeneratedSource(path, file))
            .ToList();
    }

    /// <summary>
    ///     One reference list per family of the tree's <see cref="SourceFamilies" /> partition
    ///     (issue #146), each with the tree's build-output and restore-cache offers replayed into
    ///     it (one reference per assembly name, highest version first, issue #81). A
    ///     single-family tree keeps exactly the set and diagnostics order the previous
    ///     single-set builder produced.
    /// </summary>
    private static List<(SourceFamilies.FamilyPlan Plan, List<PortableExecutableReference> References)> GetFamilyMetadataReferences(string path, List<string> diagnostics, SourceFamilies.PartitionPlan partition, out Func<SourceFamilies.AliasPlan, IReadOnlyList<MetadataReference>> aliasReferences)
    {
        PortableExecutableReference? CreateReference(string referencePath)
        {
            if (!File.Exists(referencePath)) return null;
            try { return CompilationReferenceSet.CreateFromTreeFile(referencePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException) { diagnostics.Add($"Could not add metadata reference {referencePath}: {ex.Message}"); return null; }
        }

        void AddDiagnostic(string? diagnostic)
        {
            if (diagnostic is not null && !diagnostics.Contains(diagnostic, StringComparer.Ordinal))
            {
                diagnostics.Add(diagnostic);
            }
        }

        List<string> CollectBuildOutputs()
        {
            var buildOutputs = new List<string>();
            var root = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                return buildOutputs;
            }

            // Never beside the source they were built from (see Dosai.GetSourceMethods), and
            // never one reached through a link out of the scan root: the source pass refuses
            // such an assembly, so the compilation must not take it from here either. The
            // refusal names the tree's own path once per distinct file.
            var reportedOutside = new HashSet<string>(SafeFileRead.PathComparer);
            var outsideRoot = SafeFileRead.OutsideRootMemoFor(root);
            foreach (var assembly in SafeFileRead.EnumerateTreeFiles(root, "*.dll")
                         .Where(assembly => !PathSegments.IsUnderNodeModules(root, assembly))
                         .Where(assembly => !TreeFrameworks.IsBuiltFromSource(path, assembly)))
            {
                if (outsideRoot.IsOutside(assembly))
                {
                    if (reportedOutside.Add(assembly))
                    {
                        diagnostics.Add($"Skipping {assembly}: the assembly resolves outside the scan root through a link, so it is neither inspected nor referenced.");
                    }
                    continue;
                }
                buildOutputs.Add(assembly);
            }

            return buildOutputs;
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
                set.AddBuildOutput(offer, CreateReference);
            }

            var restoreOffers = family is null
                ? NuGetRestoreCache.GetReferencePaths(path)
                : partition.RestoreOffersFor(family, path, set);
            foreach (var offer in restoreOffers.Where(cacheAssembly => !TreeFrameworks.IsBuiltFromSource(path, cacheAssembly)))
            {
                set.AddRestoreCache(offer, NuGetRestoreCache.TryCreateUnpinnedReference);
            }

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
                references.AddBuildOutput(offer, CreateReference);
            }

            // Restored-but-unbuilt trees: resolve the same package assemblies the compiler would
            // reference from the NuGet cache, unpinned from bytes (shared folder, never locked).
            foreach (var offer in NuGetRestoreCache.GetReferencePaths(path).Where(cacheAssembly => !TreeFrameworks.IsBuiltFromSource(path, cacheAssembly)))
            {
                references.AddRestoreCache(offer, NuGetRestoreCache.TryCreateUnpinnedReference);
            }
            foreach (var diagnostic in NuGetRestoreCache.GetDiagnostics(path).Concat(references.Diagnostics()))
            {
                AddDiagnostic(diagnostic);
            }
            return [(new SourceFamilies.FamilyPlan(SourceFamilies.FamilyKind.None, null, [], [], [], []), references.References())];
        }

        var buildOutputsOnce = CollectBuildOutputs();
        foreach (var diagnostic in NuGetRestoreCache.GetDiagnostics(path))
        {
            AddDiagnostic(diagnostic);
        }

        var familySets = new List<(SourceFamilies.FamilyPlan Plan, List<PortableExecutableReference> References)>();
        foreach (var plan in partition.Families)
        {
            var familyBase = FrameworkReferences.ForFamily(path, plan.Moniker);
            DebugLog.Count($"framework metadata references ({familyBase.Source}, family {plan.Moniker})", familyBase.References.Count);
            AddDiagnostic(familyBase.Diagnostic);
            var references = new CompilationReferenceSet(familyBase.References, path) { RestoreOffers = NuGetRestoreCache.GetReferencePaths(path) };
            // A family compiles against the output of its own projects only.
            foreach (var offer in buildOutputsOnce.Where(offer => partition.Offers(plan, offer) && partition.OffersShared(offer)))
            {
                references.AddBuildOutput(offer, CreateReference);
            }

            foreach (var offer in partition.RestoreOffersFor(plan, path, references).Where(cacheAssembly => !TreeFrameworks.IsBuiltFromSource(path, cacheAssembly)))
            {
                references.AddRestoreCache(offer, NuGetRestoreCache.TryCreateUnpinnedReference);
            }

            foreach (var diagnostic in references.Diagnostics())
            {
                AddDiagnostic(diagnostic);
            }

            familySets.Add((plan, references.References()));
        }

        return familySets;
    }

    private static CryptoReachability BuildReachability(string path, List<string> diagnostics)
    {
        try
        {
            // Reuse the slice object directly, the previous GetMethods() + serialize +
            // deserialize round trip doubled the whole methods pipeline for every crypto scan.
            return CryptoReachability.From(Dosai.GetMethodsSlice(path), diagnostics);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or JsonException or InvalidOperationException)
        {
            diagnostics.Add($"Crypto reachability fallback: {ex.Message}");
            return CryptoReachability.Empty;
        }
    }

    private sealed class CryptoOperationWalker(SemanticModel model, string basePath, string sourceFilePath, CryptoReachability reachability, CryptoAnalysisResult result) : DataFlowAnalyzer.DepthBoundedOperationWalker
    {
        public override void VisitInvocation(IInvocationOperation operation)
        {
            // The argument is read before the symbol: a decoded one-shot hash or MAC call
            // records its algorithm asset in place of the record the method name would give
            // (a generic strong HMAC beside a weak HMAC-MD5 would disagree about strength).
            if (!RecordHashAlgorithmArgument(operation))
            {
                Record(operation, operation.TargetMethod, SafeSyntaxText.Text(operation.Syntax));
            }

            DetectSemanticMisuse(operation, operation.TargetMethod, CallArgument.From(operation.Arguments));
            base.VisitInvocation(operation);
        }

        public override void VisitInvalid(IInvalidOperation operation)
        {
            RecordCandidateCall(operation, lateBound: false);
            base.VisitInvalid(operation);
        }

        public override void VisitDynamicInvocation(IDynamicInvocationOperation operation)
        {
            RecordCandidateCall(operation, lateBound: true);
            base.VisitDynamicInvocation(operation);
        }

        public override void VisitDynamicObjectCreation(IDynamicObjectCreationOperation operation)
        {
            RecordCandidateCall(operation, lateBound: true);
            base.VisitDynamicObjectCreation(operation);
        }

        private readonly UnboundCallMemo unboundCallMemo = new();
        private Func<IMethodSymbol, bool>? inCallerProject;

        /// <summary>
        ///     A call that did not bind cleanly but whose candidates Roslyn named (issue #144): an
        ///     argument the compilation cannot type (<c>Pbkdf2(AppJson.Default..., salt, 1000,
        ///     HashAlgorithmName.SHA1, 32)</c>) or a late-bound <c>dynamic</c> argument. When every
        ///     admitted candidate is the same API and each argument passes to a parameter of the
        ///     same name in all of them, the call is recorded and its argument checks run as for
        ///     the bound call: they read parameters by name, which the overloads share.
        /// </summary>
        private void RecordCandidateCall(IOperation operation, bool lateBound)
        {
            if (!UnboundCalls.IsCallShape(operation.Syntax))
            {
                return;
            }

            inCallerProject ??= UnboundCalls.CallerProjectFilter(basePath, sourceFilePath);
            var call = UnboundCalls.Classify(model, operation.Syntax, Dosai.FormatMethodSignature, lateBound, unboundCallMemo, inCallerProject);
            if (call.Kind != UnboundCallKind.Candidates || !call.IsOneApi)
            {
                return;
            }

            var representative = call.Narrowed[0];
            var parameters = UnboundCalls.ParametersFor(representative, call.Arguments);
            for (var index = 0; index < call.Arguments.Count; index++)
            {
                var name = parameters[index]?.Name;
                if (call.Narrowed.Any(candidate => UnboundCalls.ParametersFor(candidate, call.Arguments)[index]?.Name != name))
                {
                    return;
                }
            }

            var arguments = new List<CallArgument>(call.Arguments.Count);
            for (var index = 0; index < call.Arguments.Count; index++)
            {
                var expression = call.Arguments[index].Expression;
                if (operation.ChildOperations.FirstOrDefault(child => child.Syntax == expression) is { } value)
                {
                    arguments.Add(new CallArgument(parameters[index], value, value, IsDefault: false));
                }
            }

            Record(operation, representative, SafeSyntaxText.Text(operation.Syntax));
            DetectSemanticMisuse(operation, representative, arguments);
        }

        /// <summary>One argument of a call as the semantic checks read it: the parameter it passes to, its value, and the operation a finding about it is anchored at.</summary>
        private sealed record CallArgument(IParameterSymbol? Parameter, IOperation Value, IOperation Anchor, bool IsDefault)
        {
            public static List<CallArgument> From(IEnumerable<IArgumentOperation> arguments) =>
                arguments.Select(argument => new CallArgument(argument.Parameter, argument.Value, argument, argument.ArgumentKind == ArgumentKind.DefaultValue)).ToList();
        }

        /// <summary>
        ///     Records the one-shot hash APIs' algorithm from their <c>HashAlgorithmName</c>
        ///     argument (issue #134). The walker reaches every body shape (expression bodies,
        ///     field-initializer lambdas, VB statements), where the line fallback is silent, and
        ///     the decoded argument classifies through the same rules as the named algorithm
        ///     types: MD5 keeps its weak-hash finding, and a MAC argument names the MAC
        ///     (<c>HmacData(HashAlgorithmName.MD5, ...)</c> records HMAC-MD5). The record is
        ///     anchored at the argument, the evidence being the algorithm choice. Returns
        ///     whether it recorded; a decode that failed (a runtime-chosen algorithm) or spelled
        ///     a candidate the classifier never defined leaves the caller on today's symbol
        ///     record, which never silences a call.
        /// </summary>
        private bool RecordHashAlgorithmArgument(IInvocationOperation operation)
        {
            var type = operation.TargetMethod.ContainingType;
            if (type is null || !(type.ContainingNamespace?.ToDisplayString() ?? string.Empty).StartsWith(CryptographyNamespace, StringComparison.Ordinal))
            {
                return false;
            }

            // Which APIs take a HashAlgorithmName that decides the algorithm, and whether the
            // call is a MAC. The one-shot and incremental APIs replace the symbol record (the
            // algorithm is what they are about); a signature call keeps its RSA/ECDsa record
            // and adds the digest it signs with.
            var name = operation.TargetMethod.Name;
            bool isMac;
            bool replacesSymbolRecord;
            switch (type.Name)
            {
                case "CryptographicOperations" when name is "HmacData" or "HmacDataAsync" or "TryHmacData":
                    (isMac, replacesSymbolRecord) = (true, true);
                    break;
                case "CryptographicOperations" when name is "HashData" or "HashDataAsync" or "TryHashData":
                    (isMac, replacesSymbolRecord) = (false, true);
                    break;
                case "IncrementalHash" when name == "CreateHMAC":
                    (isMac, replacesSymbolRecord) = (true, true);
                    break;
                case "IncrementalHash" when name == "CreateHash":
                    (isMac, replacesSymbolRecord) = (false, true);
                    break;
                case "RSA" or "ECDsa" or "DSA" when name is "SignData" or "VerifyData" or "TrySignData" or "SignDataAsync" or "VerifyDataAsync" or "SignHash" or "VerifyHash" or "TrySignHash":
                    (isMac, replacesSymbolRecord) = (false, false);
                    break;
                default:
                    return false;
            }

            foreach (var argument in operation.Arguments)
            {
                if (argument.Parameter?.Type.Name != "HashAlgorithmName")
                {
                    continue;
                }

                var algorithm = HashAlgorithmNameOf(argument.Value, model);
                CryptoClassification? classification;
                if (algorithm is not null)
                {
                    // No hyphen or underscore normalization: the weak rules' targets decode in
                    // every form because their canonical strings equal their token spellings,
                    // and inventing spellings the classifier never defined is how token rules
                    // drift.
                    classification = ClassifyCryptoSymbol(isMac ? "HMAC" + algorithm : algorithm, SafeSyntaxText.Text(operation.Syntax), "roslyn");
                }
                else if (isMac && replacesSymbolRecord)
                {
                    // A MAC whose algorithm is not a constant is neither strong nor weak as
                    // far as Dosai can tell: it must not claim the strength of the generic HMAC.
                    classification = ClassifyCryptoSymbol(operation.TargetMethod, DescribeSymbol(operation.TargetMethod), SafeSyntaxText.Text(operation.Syntax), "roslyn") is { } generic
                        ? generic with { Strength = "unknown" }
                        : null;
                }
                else
                {
                    return false;
                }

                if (classification is null)
                {
                    return false;
                }

                var method = model.GetEnclosingSymbol(operation.Syntax.SpanStart) as IMethodSymbol;
                var span = argument.Syntax.GetLocation().GetLineSpan();
                var position = span.StartLinePosition;
                RecordCryptoUse(
                    DescribeSymbol(operation.TargetMethod),
                    SafeSyntaxText.Text(operation.Syntax),
                    basePath,
                    sourceFilePath,
                    position.Line + 1,
                    position.Character + 1,
                    method?.ContainingNamespace?.ToDisplayString(),
                    method?.ContainingType?.Name,
                    method?.Name,
                    reachability,
                    result,
                    "roslyn",
                    classification);
                if (algorithm is not null)
                {
                    // The line fallback must not read the same token again as a plain hash.
                    var token = algorithm.ToUpperInvariant();
                    for (var line = position.Line + 1; line <= span.EndLinePosition.Line + 1; line++)
                    {
                        result.ArgumentClassifiedTokens.Add((sourceFilePath, line, token));
                    }
                }

                return replacesSymbolRecord;
            }

            return false;
        }

        public override void VisitObjectCreation(IObjectCreationOperation operation)
        {
            Record(operation, operation.Constructor, SafeSyntaxText.Text(operation.Syntax));
            if (operation.Constructor is not null)
            {
                DetectSemanticMisuse(operation, operation.Constructor, CallArgument.From(operation.Arguments));
            }

            base.VisitObjectCreation(operation);
        }

        private const string CryptographyNamespace = "System.Security.Cryptography";
        private const int MinimumPbkdf2Iterations = 100_000;
        private const int MinimumAsymmetricKeyBits = 2048;

        private static readonly HashSet<string> Syslib0021Types = new(StringComparer.Ordinal)
        {
            "AesCryptoServiceProvider", "AesManaged", "DESCryptoServiceProvider", "MD5CryptoServiceProvider", "RC2CryptoServiceProvider",
            "SHA1CryptoServiceProvider", "SHA1Managed", "SHA256CryptoServiceProvider", "SHA256Managed", "SHA384CryptoServiceProvider",
            "SHA384Managed", "SHA512CryptoServiceProvider", "SHA512Managed", "TripleDESCryptoServiceProvider"
        };

        /// <summary>
        ///     Misuse only the bound call shows: constant arguments folded by the compiler
        ///     (`const int Iterations = 1000`), defaults of omitted parameters (the PBKDF2
        ///     constructors default to 1,000 iterations of SHA-1), parameter roles (the IV of
        ///     `CreateEncryptor`, the padding of `RSA.Encrypt`) and the APIs .NET marks obsolete.
        /// </summary>
        private void DetectSemanticMisuse(IOperation operation, IMethodSymbol method, List<CallArgument> arguments)
        {
            var type = method.ContainingType;
            if (type is null || !(type.ContainingNamespace?.ToDisplayString() ?? string.Empty).StartsWith(CryptographyNamespace, StringComparison.Ordinal))
            {
                return;
            }

            var isConstructor = method.MethodKind == MethodKind.Constructor;
            CallArgument? Argument(string name) => arguments.FirstOrDefault(argument => argument.Parameter?.Name == name && !argument.IsDefault);

            if (type.Name == "Rfc2898DeriveBytes" && (isConstructor || method.Name == "Pbkdf2"))
            {
                var iterations = Argument("iterations") is { } iterationArgument
                    ? iterationArgument.Value.ConstantValue is { HasValue: true, Value: int value } ? value : (int?)null
                    : 1000;
                if (iterations is < MinimumPbkdf2Iterations)
                {
                    var origin = Argument("iterations") is null ? " (the constructor's default)" : string.Empty;
                    Report(operation, "DOSAI-CRYPTO-LOW-PBKDF2-ITERATIONS", "Medium", "High", $"PBKDF2 iteration count {iterations.Value.ToString(CultureInfo.InvariantCulture)}{origin} is below the recommended baseline.", "Use at least 100,000 iterations, and prefer current platform guidance.");
                }

                var prf = Argument("hashAlgorithm") is { } prfArgument ? HashAlgorithmNameOf(prfArgument.Value, model) : "SHA1";
                if (prf is "SHA1" or "MD5")
                {
                    var origin = Argument("hashAlgorithm") is null ? " (the constructor's default)" : string.Empty;
                    Report(operation, "DOSAI-CRYPTO-WEAK-KDF-PRF", "Medium", "High", $"PBKDF2 uses HMAC-{prf}{origin} as its pseudorandom function.", "Pass HashAlgorithmName.SHA256 or stronger to Rfc2898DeriveBytes.Pbkdf2.");
                }

                if (isConstructor)
                {
                    Obsolete(operation, "SYSLIB0060", "The Rfc2898DeriveBytes constructors are obsolete.", "Use the static Rfc2898DeriveBytes.Pbkdf2 method.");
                }
            }

            foreach (var argument in arguments.Where(argument => argument.Parameter?.Name is "iv" or "rgbIV" or "nonce" && !argument.IsDefault))
            {
                if (StaticBytesKind(argument.Value) is { } staticKind)
                {
                    Report(argument.Anchor, "DOSAI-CRYPTO-STATIC-IV", "High", "High", $"A {staticKind} IV/nonce is passed to {type.Name}.{(isConstructor ? type.Name : method.Name)}.", "Generate a fresh random IV (or a unique nonce) for every encryption.");
                }
            }

            if (method.Name is "EncryptEcb" or "DecryptEcb" or "TryEncryptEcb" or "TryDecryptEcb")
            {
                Report(operation, "DOSAI-CRYPTO-ECB-MODE", "High", "High", $"ECB mode is used through {type.Name}.{method.Name}.", "Use an authenticated mode such as AES-GCM, or CBC with a random IV and authentication.");
            }

            if (method.Name is "Encrypt" or "Decrypt" or "TryEncrypt" or "TryDecrypt" && IsRsa(type) &&
                (Argument("padding") is { } padding && Strip(padding.Value) is IPropertyReferenceOperation { Property.Name: "Pkcs1", Property.ContainingType.Name: "RSAEncryptionPadding" } ||
                 Argument("fOAEP") is { Value.ConstantValue: { HasValue: true, Value: false } }))
            {
                Report(operation, "DOSAI-CRYPTO-RSA-PKCS1-ENCRYPTION", "Medium", "High", "RSA encryption uses PKCS#1 v1.5 padding, which is open to padding-oracle attacks.", "Use RSAEncryptionPadding.OaepSHA256 or stronger.");
            }

            if ((type.Name is "RSA" or "DSA" && method.Name == "Create" || isConstructor && type.Name is "RSACryptoServiceProvider" or "DSACryptoServiceProvider" or "RSACng" or "DSACng" or "RSAOpenSsl" or "DSAOpenSsl") &&
                arguments.FirstOrDefault(argument => argument.Parameter?.Name is "keySizeInBits" or "dwKeySize" or "keySize") is { Value.ConstantValue: { HasValue: true, Value: int bits } } && bits < MinimumAsymmetricKeyBits)
            {
                Report(operation, "DOSAI-CRYPTO-WEAK-KEY-SIZE", "High", "High", $"{type.Name} key size {bits.ToString(CultureInfo.InvariantCulture)} bits is below {MinimumAsymmetricKeyBits.ToString(CultureInfo.InvariantCulture)}.", "Use RSA keys of at least 2048 bits (3072 for use beyond 2030), or ECDSA P-256 or stronger.");
            }

            if (isConstructor && Syslib0021Types.Contains(type.Name))
            {
                Obsolete(operation, "SYSLIB0021", $"{type.Name} is obsolete.", $"Use the algorithm's static Create method (for example {type.Name.Replace("CryptoServiceProvider", string.Empty, StringComparison.Ordinal).Replace("Managed", string.Empty, StringComparison.Ordinal)}.Create()).");
            }

            if (type.Name is "Rijndael" or "RijndaelManaged" && (isConstructor || method.Name == "Create"))
            {
                Obsolete(operation, "SYSLIB0022", $"{type.Name} is obsolete.", "Use Aes.Create().");
            }

            if (isConstructor && type.Name == "RNGCryptoServiceProvider")
            {
                Obsolete(operation, "SYSLIB0023", "RNGCryptoServiceProvider is obsolete.", "Use RandomNumberGenerator.Create() or the static RandomNumberGenerator methods.");
            }

            if (!isConstructor && method.IsStatic && method.Name == "Create" && method.Parameters is [{ Type.SpecialType: SpecialType.System_String }])
            {
                Obsolete(operation, "SYSLIB0045", $"{type.Name}.Create(string) is obsolete.", "Call the specific algorithm's Create() method.");
            }

            if (isConstructor && type.Name == "AesGcm" && method.Parameters.Length == 1)
            {
                Obsolete(operation, "SYSLIB0053", "The AesGcm constructor without a tag size is obsolete.", "Pass the tag size: new AesGcm(key, AesGcm.TagByteSizes.MaxSize).");
            }

            if ((isConstructor && type.Name is "X509Certificate2" or "X509Certificate" && method.Parameters is [{ Type: var first }, ..] &&
                 (first.SpecialType == SpecialType.System_String || first is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte } || first.Name == "ReadOnlySpan")) ||
                (type.Name == "X509Certificate2Collection" && method.Name == "Import"))
            {
                Obsolete(operation, "SYSLIB0057", $"Loading certificates through {type.Name}{(isConstructor ? " constructors" : "." + method.Name)} is obsolete.", "Use X509CertificateLoader.");
            }
        }

        private static bool InheritsFrom(INamedTypeSymbol type, string name)
        {
            for (var current = type; current is not null; current = current.BaseType)
            {
                if (current.Name == name)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsRsa(INamedTypeSymbol type)
        {
            for (var current = type; current is not null; current = current.BaseType)
            {
                if (current.Name == "RSA" && current.ContainingNamespace?.ToDisplayString() == CryptographyNamespace)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        ///     "zero" for a freshly allocated array (`new byte[16]`), "constant" for one built only
        ///     from constants (`new byte[] { 1, 2, … }`, `Encoding.UTF8.GetBytes("literal")`,
        ///     `Convert.FromBase64String("…")`); null for anything computed.
        /// </summary>
        internal static string? StaticBytesKind(IOperation value)
        {
            value = Strip(value);
            if (value is IArrayCreationOperation array)
            {
                if (array.Initializer is null)
                {
                    return array.DimensionSizes.All(size => size.ConstantValue.HasValue) ? "zero" : null;
                }

                if (array.Initializer.ElementValues.All(element => element.ConstantValue.HasValue))
                {
                    return array.Initializer.ElementValues.All(element => element.ConstantValue.Value is 0 or (byte)0) ? "zero" : "constant";
                }

                return null;
            }

            // Text decoded from a literal; RandomNumberGenerator.GetBytes(16) is the opposite.
            if (value is IInvocationOperation { TargetMethod: { Name: "GetBytes" or "FromBase64String" or "FromHexString", ContainingType: { } decoder } } invocation &&
                (decoder.Name == "Convert" || InheritsFrom(decoder, "Encoding")) &&
                invocation.Arguments.Length > 0 && invocation.Arguments.All(argument => argument.Value.ConstantValue.HasValue))
            {
                return "constant";
            }

            if (value is IInvocationOperation { TargetMethod.Name: "ToArray" or "AsSpan" } conversion && conversion.Instance is { } instance)
            {
                return StaticBytesKind(instance);
            }

            return null;
        }

        private static IOperation Strip(IOperation operation)
        {
            while (operation is IConversionOperation conversion)
            {
                operation = conversion.Operand;
            }

            return operation;
        }

        private void Obsolete(IOperation operation, string diagnostic, string summary, string recommendation) =>
            Report(operation, "DOSAI-CRYPTO-OBSOLETE-API", "Low", "High", $"{summary} (diagnostic {diagnostic})", recommendation, ("diagnostic", diagnostic));

        private void Report(IOperation operation, string rule, string severity, string confidence, string summary, string recommendation, (string Key, string Value)? property = null)
        {
            var method = model.GetEnclosingSymbol(operation.Syntax.SpanStart) as IMethodSymbol;
            var position = operation.Syntax.GetLocation().GetLineSpan().StartLinePosition;
            var location = CreateLocation(basePath, sourceFilePath, position.Line + 1, position.Character + 1);
            var methodId = ResolveMethodId(reachability, sourceFilePath, method?.ContainingNamespace?.ToDisplayString(), method?.ContainingType?.Name, method?.Name);
            var entryPointIds = reachability.EntryPointsFor(methodId, sourceFilePath, method?.Name);
            AddFinding(result, rule, severity, confidence, summary, recommendation, location, methodId, entryPointIds.Count > 0, entryPointIds, [], [], []);
            if (property is { } extra && result.Findings.LastOrDefault(finding => finding.RuleId == rule && finding.Location.LineNumber == location.LineNumber) is { } finding)
            {
                finding.Properties[extra.Key] = extra.Value;
            }
        }

        public override void VisitSimpleAssignment(ISimpleAssignmentOperation operation)
        {
            if (Strip(operation.Target) is IPropertyReferenceOperation { Property.ContainingType: { } owner } property &&
                (owner.ContainingNamespace?.ToDisplayString() ?? string.Empty).StartsWith(CryptographyNamespace, StringComparison.Ordinal))
            {
                if (property.Property.Name == "IV" && StaticBytesKind(operation.Value) is { } staticKind)
                {
                    Report(operation, "DOSAI-CRYPTO-STATIC-IV", "High", "High", $"A {staticKind} IV is assigned to {owner.Name}.IV.", "Generate a fresh random IV for every encryption (SymmetricAlgorithm.GenerateIV()).");
                }

                if (property.Property.Name == "KeySize" && operation.Value.ConstantValue is { HasValue: true, Value: int bits } && bits < MinimumAsymmetricKeyBits && property.Instance?.Type is INamedTypeSymbol instanceType && IsAsymmetric(instanceType))
                {
                    Report(operation, "DOSAI-CRYPTO-WEAK-KEY-SIZE", "High", "High", $"{instanceType.Name} key size {bits.ToString(CultureInfo.InvariantCulture)} bits is below {MinimumAsymmetricKeyBits.ToString(CultureInfo.InvariantCulture)}.", "Use RSA keys of at least 2048 bits, or ECDSA P-256 or stronger.");
                }
            }
            else if (Strip(operation.Target) is ILocalReferenceOperation { Local.Name: var localName } && IsIvOrNonceName(localName) && StaticBytesKind(operation.Value) is { } staticLocal)
            {
                Report(operation, "DOSAI-CRYPTO-STATIC-IV", "High", "Medium", $"A {staticLocal} IV/nonce is assigned to {localName}.", "Generate a fresh random IV (or a unique nonce) for every encryption.");
            }

            var code = SafeSyntaxText.Text(operation.Syntax);
            if (code.Contains("CipherMode.ECB", StringComparison.OrdinalIgnoreCase) || code.Contains("ValidationCallback", StringComparison.OrdinalIgnoreCase))
            {
                var method = model.GetEnclosingSymbol(operation.Syntax.SpanStart) as IMethodSymbol;
                DetectLineMisuse(code, basePath, sourceFilePath, operation.Syntax.GetLocation().GetLineSpan().StartLinePosition.Line + 1, method?.ContainingNamespace?.ToDisplayString(), method?.ContainingType?.Name, method?.Name, reachability, result, semantic: true);
            }
            base.VisitSimpleAssignment(operation);
        }

        public override void VisitVariableDeclarator(IVariableDeclaratorOperation operation)
        {
            if (IsIvOrNonceName(operation.Symbol.Name) && operation.GetVariableInitializer()?.Value is { } initializer && StaticBytesKind(initializer) is { } staticKind)
            {
                Report(operation, "DOSAI-CRYPTO-STATIC-IV", "High", "Medium", $"A {staticKind} IV/nonce is assigned to {operation.Symbol.Name}.", "Generate a fresh random IV (or a unique nonce) for every encryption.");
            }

            base.VisitVariableDeclarator(operation);
        }

        private static bool IsAsymmetric(INamedTypeSymbol type)
        {
            for (var current = type; current is not null; current = current.BaseType)
            {
                if (current.Name == "AsymmetricAlgorithm")
                {
                    return true;
                }
            }

            return false;
        }

        public override void VisitLiteral(ILiteralOperation operation)
        {
            if (operation.ConstantValue is { HasValue: true, Value: string })
            {
                var method = model.GetEnclosingSymbol(operation.Syntax.SpanStart) as IMethodSymbol;
                var line = operation.Syntax.Parent is null ? SafeSyntaxText.Text(operation.Syntax) : SafeSyntaxText.Text(operation.Syntax.Parent);
                DetectLiteralMaterial(line, basePath, sourceFilePath, operation.Syntax.GetLocation().GetLineSpan().StartLinePosition.Line + 1, method?.ContainingNamespace?.ToDisplayString(), method?.ContainingType?.Name, method?.Name, reachability, result);
            }
            base.VisitLiteral(operation);
        }

        private void Record(IOperation operation, IMethodSymbol? symbol, string code)
        {
            if (symbol is null) return;
            var method = model.GetEnclosingSymbol(operation.Syntax.SpanStart) as IMethodSymbol;
            var linePosition = operation.Syntax.GetLocation().GetLineSpan().StartLinePosition;
            var symbolText = DescribeSymbol(symbol);
            RecordCryptoUse(symbolText, code, basePath, sourceFilePath, linePosition.Line + 1, linePosition.Character + 1, method?.ContainingNamespace?.ToDisplayString(), method?.ContainingType?.Name, method?.Name, reachability, result, "roslyn", boundSymbol: symbol);
        }

        private static string DescribeSymbol(ISymbol symbol)
        {
            if (symbol is IMethodSymbol methodSymbol)
            {
                var containingType = Normalize(methodSymbol.ContainingType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty);
                var methodName = methodSymbol.MethodKind == MethodKind.Constructor ? ".ctor" : methodSymbol.Name;
                var parameters = string.Join(",", methodSymbol.Parameters.Select(p => Normalize(p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))));
                return $"{containingType}.{methodName}({parameters})";
            }
            return Normalize(symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        }
    }

    private static class CryptoDataFlowCorrelator
    {
        private static readonly HashSet<string> CryptoSinkCategories = new(StringComparer.OrdinalIgnoreCase) { "crypto", "certificate", "tls", "jwt" };
        private static readonly HashSet<string> CryptoSourceCategories = new(StringComparer.OrdinalIgnoreCase) { "crypto-material", "secret" };
        public static void Attach(CryptoAnalysisResult result, DataFlowResult dataFlows)
        {
            var index = SliceIndex.Create(dataFlows);
            foreach (var material in result.Materials)
            {
                MergeUnique(material.DataFlowSliceIds, index.FindMaterialSliceIds(material));
                if (material.DataFlowSliceIds.Count > 0) material.Properties["dataFlowSliceIds"] = string.Join(",", material.DataFlowSliceIds);
            }
            foreach (var operation in result.Operations)
            {
                MergeUnique(operation.DataFlowSliceIds, index.FindOperationSliceIds(operation));
                if (operation.DataFlowSliceIds.Count > 0) operation.Properties["dataFlowSliceIds"] = string.Join(",", operation.DataFlowSliceIds);
            }
            var materialsById = result.Materials.ToDictionaryFirstWins(material => material.Id, StringComparer.Ordinal);
            var operationsById = result.Operations.ToDictionaryFirstWins(operation => operation.Id, StringComparer.Ordinal);
            var materialIdsBySliceId = BuildEvidenceIdsBySlice(result.Materials, material => material.DataFlowSliceIds, material => material.Id);
            var operationIdsBySliceId = BuildEvidenceIdsBySlice(result.Operations, operation => operation.DataFlowSliceIds, operation => operation.Id);
            var materialIdsByLocation = BuildEvidenceIdsByLocation(result.Materials, material => material.Location, material => material.Id);
            var operationIdsByLocation = BuildEvidenceIdsByLocation(result.Operations, operation => operation.Location, operation => operation.Id);
            foreach (var finding in result.Findings)
            {
                foreach (var materialId in finding.MaterialIds)
                {
                    if (materialsById.TryGetValue(materialId, out var material)) MergeUnique(finding.DataFlowSliceIds, material.DataFlowSliceIds);
                }
                foreach (var operationId in finding.OperationIds)
                {
                    if (operationsById.TryGetValue(operationId, out var operation)) MergeUnique(finding.DataFlowSliceIds, operation.DataFlowSliceIds);
                }
                MergeUnique(finding.DataFlowSliceIds, index.FindLocationSliceIds(finding.Location));
                MergeUnique(finding.SourceMaterialIds, finding.MaterialIds);
                MergeUnique(finding.SinkOperationIds, finding.OperationIds);
                MergeUnique(finding.SourceMaterialIds, Lookup(materialIdsByLocation, finding.Location));
                MergeUnique(finding.SinkOperationIds, Lookup(operationIdsByLocation, finding.Location));
                foreach (var sliceId in finding.DataFlowSliceIds.ToList())
                {
                    MergeUnique(finding.SourceMaterialIds, Lookup(materialIdsBySliceId, sliceId));
                    MergeUnique(finding.SinkOperationIds, Lookup(operationIdsBySliceId, sliceId));
                }
                if (finding.DataFlowSliceIds.Count > 0) finding.Properties["dataFlowSliceIds"] = string.Join(",", finding.DataFlowSliceIds);
                if (finding.SourceMaterialIds.Count > 0) finding.Properties["sourceMaterialIds"] = string.Join(",", finding.SourceMaterialIds);
                if (finding.SinkOperationIds.Count > 0) finding.Properties["sinkOperationIds"] = string.Join(",", finding.SinkOperationIds);
            }
        }
        private static Dictionary<string, List<string>> BuildEvidenceIdsBySlice<T>(IEnumerable<T> evidence, Func<T, IEnumerable<string>> sliceIds, Func<T, string> idSelector)
        {
            var index = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var item in evidence)
            {
                foreach (var sliceId in sliceIds(item).Distinct(StringComparer.Ordinal))
                {
                    Add(index, sliceId, idSelector(item));
                }
            }
            return index;
        }
        private static Dictionary<string, List<string>> BuildEvidenceIdsByLocation<T>(IEnumerable<T> evidence, Func<T, CodeLocation> locationSelector, Func<T, string> idSelector)
        {
            var index = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in evidence)
            {
                Add(index, LocationKey(locationSelector(item)), idSelector(item));
            }
            return index;
        }
        private static IReadOnlyList<string> Lookup(Dictionary<string, List<string>> index, CodeLocation location) => index.TryGetValue(LocationKey(location), out var values) ? values : [];
        private static IReadOnlyList<string> Lookup(Dictionary<string, List<string>> index, string key) => index.TryGetValue(key, out var values) ? values : [];
        private static void Add(Dictionary<string, List<string>> index, string key, string value)
        {
            if (!index.TryGetValue(key, out var values))
            {
                values = [];
                index[key] = values;
            }
            if (!values.Contains(value, StringComparer.Ordinal)) values.Add(value);
        }
        private static string LocationKey(CodeLocation location) => $"{location.Path ?? location.FileName ?? string.Empty}\u001f{location.FileName ?? string.Empty}\u001f{location.LineNumber}";
        private static bool SameFile(string? fileName, string? path, CodeLocation location)
        {
            if (!string.IsNullOrWhiteSpace(fileName) && !string.IsNullOrWhiteSpace(location.FileName) && string.Equals(fileName, location.FileName, StringComparison.OrdinalIgnoreCase)) return true;
            return !string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(location.Path) && string.Equals(path, location.Path, StringComparison.OrdinalIgnoreCase);
        }
        private sealed class SliceIndex
        {
            private readonly Dictionary<string, DataFlowSlice> _slicesById;
            private readonly Dictionary<string, List<string>> _sliceIdsByLocation;
            private readonly Dictionary<string, List<string>> _sourceSliceIdsByLocation;
            private readonly Dictionary<string, List<string>> _sinkSliceIdsByLocation;
            private readonly Dictionary<string, List<(DataFlowNode Node, string SliceId)>> _cryptoSourceNodesByFile;
            private readonly Dictionary<string, List<(DataFlowNode Node, string SliceId)>> _cryptoSinkNodesByFile;
            private SliceIndex(Dictionary<string, DataFlowSlice> slicesById, Dictionary<string, List<string>> sliceIdsByLocation, Dictionary<string, List<string>> sourceSliceIdsByLocation, Dictionary<string, List<string>> sinkSliceIdsByLocation, Dictionary<string, List<(DataFlowNode Node, string SliceId)>> cryptoSourceNodesByFile, Dictionary<string, List<(DataFlowNode Node, string SliceId)>> cryptoSinkNodesByFile)
            {
                _slicesById = slicesById;
                _sliceIdsByLocation = sliceIdsByLocation;
                _sourceSliceIdsByLocation = sourceSliceIdsByLocation;
                _sinkSliceIdsByLocation = sinkSliceIdsByLocation;
                _cryptoSourceNodesByFile = cryptoSourceNodesByFile;
                _cryptoSinkNodesByFile = cryptoSinkNodesByFile;
            }
            public static SliceIndex Create(DataFlowResult dataFlows)
            {
                var nodesById = dataFlows.Nodes.ToDictionaryFirstWins(node => node.Id, StringComparer.Ordinal);
                var slicesById = dataFlows.Slices.ToDictionaryFirstWins(slice => slice.Id, StringComparer.Ordinal);
                var sliceIdsByLocation = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var sourceSliceIdsByLocation = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var sinkSliceIdsByLocation = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var cryptoSourceNodesByFile = new Dictionary<string, List<(DataFlowNode Node, string SliceId)>>(StringComparer.OrdinalIgnoreCase);
                var cryptoSinkNodesByFile = new Dictionary<string, List<(DataFlowNode Node, string SliceId)>>(StringComparer.OrdinalIgnoreCase);
                foreach (var slice in dataFlows.Slices)
                {
                    var sliceNodes = slice.NodeIds.Select(nodeId => nodesById.TryGetValue(nodeId, out var node) ? node : null).Where(node => node is not null).Cast<DataFlowNode>().ToList();
                    foreach (var node in sliceNodes)
                    {
                        Add(sliceIdsByLocation, NodeLocationKey(node), slice.Id);
                        if (node.IsSource)
                        {
                            Add(sourceSliceIdsByLocation, NodeLocationKey(node), slice.Id);
                            if (CryptoSourceCategories.Contains(node.Category ?? string.Empty)) AddNodeByFile(cryptoSourceNodesByFile, node, slice.Id);
                        }
                        if (node.IsSink)
                        {
                            Add(sinkSliceIdsByLocation, NodeLocationKey(node), slice.Id);
                            if (CryptoSinkCategories.Contains(node.Category ?? string.Empty)) AddNodeByFile(cryptoSinkNodesByFile, node, slice.Id);
                        }
                    }
                }
                return new SliceIndex(slicesById, sliceIdsByLocation, sourceSliceIdsByLocation, sinkSliceIdsByLocation, cryptoSourceNodesByFile, cryptoSinkNodesByFile);
            }
            public IEnumerable<string> FindMaterialSliceIds(CryptoMaterial material)
            {
                foreach (var sliceId in Lookup(_sourceSliceIdsByLocation, LocationKey(material.Location))) yield return sliceId;
                if (string.IsNullOrWhiteSpace(material.Name)) yield break;
                foreach (var (node, sliceId) in LookupNodes(_cryptoSourceNodesByFile, material.Location))
                {
                    if (ContainsIdentifier(node.Name, material.Name) || ContainsIdentifier(node.Symbol, material.Name) || ContainsIdentifier(node.Code, material.Name)) yield return sliceId;
                }
            }
            public IEnumerable<string> FindOperationSliceIds(CryptoOperation operation)
            {
                foreach (var sliceId in Lookup(_sinkSliceIdsByLocation, LocationKey(operation.Location))) yield return sliceId;
                foreach (var (node, sliceId) in LookupNodes(_cryptoSinkNodesByFile, operation.Location))
                {
                    if (!_slicesById.TryGetValue(sliceId, out var slice) || slice.SinkId != node.Id) continue;
                    if (SliceSinkMatchesOperation(node, operation)) yield return sliceId;
                }
            }
            public IEnumerable<string> FindLocationSliceIds(CodeLocation location) => Lookup(_sliceIdsByLocation, LocationKey(location));
            private static bool SliceSinkMatchesOperation(DataFlowNode sink, CryptoOperation operation)
            {
                if (!SameFile(sink.FileName, sink.Path, operation.Location)) return false;
                if (!string.IsNullOrWhiteSpace(operation.MethodName) && ContainsIdentifier(sink.Symbol, operation.MethodName)) return true;
                return Math.Abs(sink.LineNumber - operation.Location.LineNumber) <= 1 &&
                       (string.IsNullOrWhiteSpace(operation.Symbol) ||
                        string.IsNullOrWhiteSpace(sink.Symbol) ||
                        sink.Symbol.Contains(operation.Algorithm, StringComparison.OrdinalIgnoreCase) ||
                        operation.Symbol.Contains(sink.Name, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(sink.MethodName, operation.MethodName, StringComparison.OrdinalIgnoreCase));
            }
            private static void AddNodeByFile(Dictionary<string, List<(DataFlowNode Node, string SliceId)>> index, DataFlowNode node, string sliceId)
            {
                var key = FileKey(node.FileName, node.Path);
                if (!index.TryGetValue(key, out var values))
                {
                    values = [];
                    index[key] = values;
                }
                values.Add((node, sliceId));
            }
            private static IEnumerable<(DataFlowNode Node, string SliceId)> LookupNodes(Dictionary<string, List<(DataFlowNode Node, string SliceId)>> index, CodeLocation location) => index.TryGetValue(FileKey(location.FileName, location.Path), out var values) ? values : [];
            private static string NodeLocationKey(DataFlowNode node) => $"{node.Path ?? node.FileName ?? string.Empty}\u001f{node.FileName ?? string.Empty}\u001f{node.LineNumber}";
            private static string FileKey(string? fileName, string? path) => $"{path ?? string.Empty}\u001f{fileName ?? string.Empty}";
        }
        private static bool ContainsIdentifier(string? value, string identifier) => !string.IsNullOrWhiteSpace(value) && value.Contains(identifier, StringComparison.OrdinalIgnoreCase);
    }
    private sealed record CryptoClassification(string Algorithm, string Family, string Strength, string OperationType, string? Standard, string? FindingRule, string? Severity, string? Confidence, string? Summary, string? Recommendation);

    private sealed class CryptoReachability
    {
        public static CryptoReachability Empty { get; } = new([], [], [], [], []);

        private const int ReverseWalkBudget = 4096;
        private const int ForwardWalkBudget = 100_000;

        private readonly Dictionary<string, string> _methodIdsByLooseKey;
        private readonly Dictionary<string, List<string>> _entryPointsByMethodId;
        private readonly Dictionary<string, List<string>> _entryPointsByFile;
        private readonly List<EntryPoint> _entryPoints;
        private readonly List<string> _diagnostics;
        private readonly HashSet<string> _fileFallbackReported = new(StringComparer.OrdinalIgnoreCase);

        private CryptoReachability(Dictionary<string, string> methodIdsByLooseKey, Dictionary<string, List<string>> entryPointsByMethodId, Dictionary<string, List<string>> entryPointsByFile, List<EntryPoint> entryPoints, List<string> diagnostics)
        {
            _methodIdsByLooseKey = methodIdsByLooseKey;
            _entryPointsByMethodId = entryPointsByMethodId;
            _entryPointsByFile = entryPointsByFile;
            _entryPoints = entryPoints;
            _diagnostics = diagnostics;
        }

        public static CryptoReachability From(MethodsSlice? slice, List<string>? diagnostics = null)
        {
            diagnostics ??= [];
            if (slice is null) return Empty;
            var methods = slice.Methods ?? [];
            var callGraph = slice.CallGraph ?? new CallGraph();
            var entryPoints = slice.EntryPoints ?? [];
            var methodIdsByLooseKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var method in methods)
            {
                var id = method.SourceSignature ?? method.AssemblySignature;
                if (string.IsNullOrWhiteSpace(id)) continue;
                AddKey(methodIdsByLooseKey, id, method.FileName, method.Namespace, method.ClassName, method.Name);
                AddKey(methodIdsByLooseKey, id, method.FileName, null, method.ClassName, method.Name);
                AddKey(methodIdsByLooseKey, id, null, method.Namespace, method.ClassName, method.Name);
                AddKey(methodIdsByLooseKey, id, null, null, method.ClassName, method.Name);
                AddKey(methodIdsByLooseKey, id, method.FileName, null, null, method.Name);
            }

            // When the methods slice carries the precomputed reachability index, per-node entry
            // points are exact graph facts, no re-walk, no caps, no file-level guessing.
            var byMethod = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var byFile = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entryPoints)
            {
                if (!string.IsNullOrWhiteSpace(entry.FileName))
                {
                    AddEntry(byFile, entry.FileName!, entry.Id);
                }
            }

            if (slice.Reachability is { Count: > 0 })
            {
                foreach (var nodeReachability in slice.Reachability)
                {
                    foreach (var entryPointId in nodeReachability.ReachableEntryPoints)
                    {
                        AddEntry(byMethod, nodeReachability.NodeId, entryPointId);
                    }
                }

                return new CryptoReachability(methodIdsByLooseKey, byMethod, byFile, entryPoints, diagnostics);
            }

            var adjacency = callGraph.Edges.GroupBy(edge => edge.SourceId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Select(edge => edge.TargetId).Distinct(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
            var reverseAdjacency = callGraph.Edges.GroupBy(edge => edge.TargetId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Select(edge => edge.SourceId).Distinct(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
            foreach (var entry in entryPoints)
            {
                var startIds = new HashSet<string>(StringComparer.Ordinal);
                if (!string.IsNullOrWhiteSpace(entry.MethodId)) startIds.Add(entry.MethodId!);
                if (methodIdsByLooseKey.TryGetValue(LooseKey(entry.FileName, entry.Namespace, entry.ClassName, entry.MethodName), out var looseId)) startIds.Add(looseId);
                if (methodIdsByLooseKey.TryGetValue(LooseKey(entry.FileName, null, entry.ClassName, entry.MethodName), out var fileClassId)) startIds.Add(fileClassId);
                if (methodIdsByLooseKey.TryGetValue(LooseKey(null, null, entry.ClassName, entry.MethodName), out var classId)) startIds.Add(classId);
                foreach (var method in methods.Where(method => string.Equals(method.FileName, entry.FileName, StringComparison.OrdinalIgnoreCase) && string.Equals(method.Name, entry.MethodName, StringComparison.OrdinalIgnoreCase)))
                {
                    if (!string.IsNullOrWhiteSpace(method.SourceSignature)) startIds.Add(method.SourceSignature!);
                }

                foreach (var reachable in Walk(startIds, adjacency, ForwardWalkBudget).Concat(Walk(startIds, reverseAdjacency, ReverseWalkBudget)).Distinct(StringComparer.Ordinal))
                {
                    AddEntry(byMethod, reachable, entry.Id);
                }
            }

            return new CryptoReachability(methodIdsByLooseKey, byMethod, byFile, entryPoints, diagnostics);
        }

        public string? ResolveMethodId(string file, string? namespaceName, string? className, string? methodName)
        {
            var fileName = Path.GetFileName(file);
            foreach (var key in new[]
            {
                LooseKey(fileName, namespaceName, className, methodName),
                LooseKey(fileName, null, className, methodName),
                LooseKey(null, namespaceName, className, methodName),
                LooseKey(null, null, className, methodName),
                LooseKey(fileName, null, null, methodName)
            })
            {
                if (_methodIdsByLooseKey.TryGetValue(key, out var id)) return id;
            }
            return null;
        }

        public List<string> EntryPointsFor(string? methodId, string file, string? methodName) =>
            EntryPointsFor(methodId, file, methodName, out _);

        /// <summary>
        ///     The file-level fallback used to silently mark every crypto usage in an
        ///     endpoint-bearing file as reachable, a guess that fed CycloneDX
        ///     reachableFromEntryPoint properties with High-confidence claims. It is now gated off
        ///     (returns no entry points) with a per-file diagnostic carrying the reason; reachability
        ///     claims must come from a graph path or an exact method match.
        /// </summary>
        public List<string> EntryPointsFor(string? methodId, string file, string? methodName, out bool fileLevelFallback)
        {
            if (!string.IsNullOrWhiteSpace(methodId) && _entryPointsByMethodId.TryGetValue(methodId, out var entries))
            {
                fileLevelFallback = false;
                return entries.ToList();
            }

            var fileName = Path.GetFileName(file);
            var direct = _entryPoints
                .Where(entry => string.Equals(entry.FileName, fileName, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(methodName) && string.Equals(entry.MethodName, methodName, StringComparison.OrdinalIgnoreCase))
                .Select(entry => entry.Id)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (direct.Count > 0)
            {
                fileLevelFallback = false;
                return direct;
            }

            if (_entryPointsByFile.TryGetValue(fileName, out var fileEntries))
            {
                fileLevelFallback = true;
                if (_fileFallbackReported.Add(fileName))
                {
                    _diagnostics.Add($"Crypto reachability for {fileName} matched only at file level (no graph path from an entry point); file-level reachability is no longer asserted. Confirm with a methods run.");
                }

                return [];
            }

            fileLevelFallback = false;
            return [];
        }

        private static void AddKey(Dictionary<string, string> index, string id, string? fileName, string? namespaceName, string? className, string? methodName)
        {
            index.TryAdd(LooseKey(fileName, namespaceName, className, methodName), id);
        }

        private static void AddEntry(Dictionary<string, List<string>> index, string key, string entryId)
        {
            if (!index.TryGetValue(key, out var entries))
            {
                entries = [];
                index[key] = entries;
            }
            if (!entries.Contains(entryId, StringComparer.Ordinal)) entries.Add(entryId);
        }

        private static IEnumerable<string> Walk(IEnumerable<string> starts, Dictionary<string, List<string>> adjacency, int visitedBudget)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>(starts.Where(start => !string.IsNullOrWhiteSpace(start)).Distinct(StringComparer.Ordinal));
            while (queue.Count > 0 && seen.Count < visitedBudget)
            {
                var current = queue.Dequeue();
                if (!seen.Add(current)) continue;
                yield return current;
                if (!adjacency.TryGetValue(current, out var targets)) continue;
                foreach (var target in targets)
                {
                    if (!seen.Contains(target)) queue.Enqueue(target);
                }
            }
        }

        private static string LooseKey(string? fileName, string? namespaceName, string? className, string? methodName) => $"{fileName ?? string.Empty}\u001f{namespaceName ?? string.Empty}\u001f{className ?? string.Empty}\u001f{methodName ?? string.Empty}";
    }

    private static string Normalize(string symbolName) => symbolName.Replace("global::", string.Empty, StringComparison.Ordinal).Replace("Global.", string.Empty, StringComparison.Ordinal);
}

public static class CryptoBomExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    ///     Component shape for the CycloneDX export. Hyphenated schema keys such as
    ///     <c>bom-ref</c> cannot be anonymous-type members, so the component (and the
    ///     vulnerability below) are records carrying <see cref="JsonPropertyNameAttribute" />.
    /// </summary>
    private sealed record CycloneDxComponent(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("version")] string? Version,
        [property: JsonPropertyName("bom-ref")] string? BomRef,
        [property: JsonPropertyName("cryptoProperties")] object? CryptoProperties,
        [property: JsonPropertyName("properties")] object? Properties);

    private sealed record CycloneDxVulnerability(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("bom-ref")] string? BomRef,
        [property: JsonPropertyName("source")] object Source,
        [property: JsonPropertyName("ratings")] IReadOnlyList<object> Ratings,
        [property: JsonPropertyName("cwes")] int[] Cwes,
        [property: JsonPropertyName("description")] string? Description,
        [property: JsonPropertyName("recommendation")] string? Recommendation,
        [property: JsonPropertyName("affects")] object Affects,
        [property: JsonPropertyName("properties")] object? Properties);

    public static string Export(CryptoAnalysisResult result, CryptoOutputFormat format)
    {
        using var buffer = new MemoryStream();
        Export(buffer, result, format);
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    ///     Serializes straight to <paramref name="stream" />. Both formats used to be built as
    ///     one string first; on a large tree that string passed the .NET array limit and the
    ///     crypto command died with OutOfMemoryException (issue #75). The serializer flushes to
    ///     the stream as it writes, so memory stays bounded by the serializer's own buffer.
    /// </summary>
    public static void Export(Stream stream, CryptoAnalysisResult result, CryptoOutputFormat format)
    {
        switch (format)
        {
            case CryptoOutputFormat.CycloneDx:
                ExportCycloneDx(stream, result);
                break;
            default:
                JsonSerializer.Serialize(stream, result, JsonOptions);
                break;
        }
    }

    /// <summary>
    ///     Emits a CycloneDX 1.6 CBOM. Every emitted key must exist in the 1.6 JSON schema:
    ///     component and vulnerability references are <c>bom-ref</c> (not <c>bomRef</c>), and a
    ///     <c>cryptographic-asset</c> component carries <c>cryptoProperties.assetType</c>. The
    ///     document also declares <c>$schema</c> so strict validators can locate the spec.
    /// </summary>
    private static void ExportCycloneDx(Stream stream, CryptoAnalysisResult result)
    {
        var components = new List<object>();
        components.AddRange(result.Assets.Select(asset => new CycloneDxComponent(
            Type: "cryptographic-asset",
            Name: asset.Name,
            Version: asset.Standard,
            BomRef: $"dosai:crypto:{asset.Id}",
            CryptoProperties: new
            {
                assetType = ToCycloneDxAssetType(asset.AssetType),
                algorithmProperties = ToCycloneDxPrimitive(asset.Name, asset.Family) is { } primitive
                    ? new { primitive }
                    : null
            },
            Properties: ToProperties(new Dictionary<string, string?>
            {
                ["dosai:crypto:evidenceType"] = "asset",
                ["dosai:crypto:assetType"] = asset.AssetType,
                ["dosai:crypto:family"] = asset.Family,
                ["dosai:crypto:strength"] = asset.Strength,
                ["dosai:crypto:standard"] = asset.Standard,
                ["dosai:crypto:reachableFromEntryPoint"] = asset.ReachableFromEntryPoint.ToString().ToLowerInvariant(),
                ["dosai:crypto:entryPointIds"] = string.Join(",", asset.EntryPointIds),
                ["dosai:location"] = FormatLocation(asset.Location)
            }))));
        components.AddRange(result.Operations.Select(operation => new CycloneDxComponent(
            Type: "data",
            Name: operation.Algorithm,
            Version: null,
            BomRef: $"dosai:crypto:operation:{operation.Id}",
            CryptoProperties: null,
            Properties: ToProperties(new Dictionary<string, string?>
            {
                ["dosai:crypto:evidenceType"] = "operation",
                ["dosai:crypto:operationType"] = operation.OperationType,
                ["dosai:crypto:algorithm"] = operation.Algorithm,
                ["dosai:crypto:symbol"] = operation.Symbol,
                ["dosai:method:id"] = operation.MethodId,
                ["dosai:method:name"] = operation.MethodName,
                ["dosai:class:name"] = operation.ClassName,
                ["dosai:namespace"] = operation.Namespace,
                ["dosai:crypto:reachableFromEntryPoint"] = operation.ReachableFromEntryPoint.ToString().ToLowerInvariant(),
                ["dosai:crypto:entryPointIds"] = string.Join(",", operation.EntryPointIds),
                ["dosai:crypto:dataFlowSliceIds"] = string.Join(",", operation.DataFlowSliceIds),
                ["dosai:location"] = FormatLocation(operation.Location)
            }))));
        components.AddRange(result.Materials.Select(material => new CycloneDxComponent(
            Type: "data",
            Name: material.MaterialType,
            Version: null,
            BomRef: $"dosai:crypto:material:{material.Id}",
            CryptoProperties: null,
            Properties: ToProperties(new Dictionary<string, string?>
            {
                ["dosai:crypto:evidenceType"] = "material",
                ["dosai:crypto:materialName"] = material.Name,
                ["dosai:crypto:materialType"] = material.MaterialType,
                ["dosai:crypto:storage"] = material.Storage,
                ["dosai:crypto:algorithm"] = material.Algorithm,
                ["dosai:crypto:redactedValue"] = material.RedactedValue,
                ["dosai:crypto:fingerprint"] = material.Fingerprint,
                ["dosai:crypto:confidence"] = material.Confidence,
                ["dosai:method:id"] = material.MethodId,
                ["dosai:crypto:reachableFromEntryPoint"] = material.ReachableFromEntryPoint.ToString().ToLowerInvariant(),
                ["dosai:crypto:entryPointIds"] = string.Join(",", material.EntryPointIds),
                ["dosai:crypto:dataFlowSliceIds"] = string.Join(",", material.DataFlowSliceIds),
                ["dosai:location"] = FormatLocation(material.Location)
            }))));
        components.AddRange(result.Protocols.Select(protocol => new CycloneDxComponent(
            Type: "cryptographic-asset",
            Name: protocol.Name,
            Version: protocol.Version,
            BomRef: $"dosai:crypto:protocol:{protocol.Id}",
            CryptoProperties: new
            {
                assetType = "protocol",
                protocolProperties = new
                {
                    type = ToCycloneDxProtocolType(protocol.Name),
                    version = protocol.Version
                }
            },
            Properties: ToProperties(new Dictionary<string, string?>
            {
                ["dosai:crypto:evidenceType"] = "protocol",
                ["dosai:crypto:protocol"] = protocol.Name,
                ["dosai:crypto:version"] = protocol.Version,
                ["dosai:crypto:strength"] = protocol.Strength,
                ["dosai:crypto:symbol"] = protocol.Symbol,
                ["dosai:method:id"] = protocol.MethodId,
                ["dosai:crypto:reachableFromEntryPoint"] = protocol.ReachableFromEntryPoint.ToString().ToLowerInvariant(),
                ["dosai:crypto:entryPointIds"] = string.Join(",", protocol.EntryPointIds),
                ["dosai:location"] = FormatLocation(protocol.Location)
            }))));

        var vulnerabilities = result.Findings.Select(finding => new CycloneDxVulnerability(
            Id: finding.RuleId,
            BomRef: $"dosai:crypto:finding:{finding.Id}",
            Source: new { name = "Dosai" },
            Ratings: [new { severity = finding.Severity.ToLowerInvariant(), method = "other", vector = finding.Confidence }],
            Cwes: string.IsNullOrWhiteSpace(finding.Cwe) ? [] : ParseCwe(finding.Cwe),
            Description: finding.Summary,
            Recommendation: finding.Recommendation,
            Affects: finding.AssetIds.Select(id => new { @ref = $"dosai:crypto:{id}" }).ToList(),
            Properties: ToProperties(new Dictionary<string, string?>
            {
                ["dosai:crypto:reachableFromEntryPoint"] = finding.ReachableFromEntryPoint.ToString().ToLowerInvariant(),
                ["dosai:crypto:entryPointIds"] = string.Join(",", finding.EntryPointIds),
                ["dosai:crypto:assetIds"] = string.Join(",", finding.AssetIds),
                ["dosai:crypto:operationIds"] = string.Join(",", finding.OperationIds),
                ["dosai:crypto:materialIds"] = string.Join(",", finding.MaterialIds),
                ["dosai:crypto:dataFlowSliceIds"] = string.Join(",", finding.DataFlowSliceIds),
                ["dosai:crypto:sourceMaterialIds"] = string.Join(",", finding.SourceMaterialIds),
                ["dosai:crypto:sinkOperationIds"] = string.Join(",", finding.SinkOperationIds),
                ["dosai:method:id"] = finding.MethodId,
                ["dosai:location"] = FormatLocation(finding.Location)
            }))).ToList();

        var dependencies = BuildDependencies(result).ToList();

        // `$schema` is not a legal C# identifier, so the root is a dictionary while the
        // nested sections stay anonymous objects.
        var bom = new Dictionary<string, object?>
        {
            ["$schema"] = "http://cyclonedx.org/schema/bom-1.6.schema.json",
            ["bomFormat"] = "CycloneDX",
            ["specVersion"] = "1.6",
            ["serialNumber"] = $"urn:uuid:{Guid.NewGuid()}",
            ["version"] = 1,
            ["metadata"] = new
            {
                timestamp = result.Metadata.GeneratedAt,
                tools = new[] { new { vendor = "OWASP", name = "Dosai", version = result.Metadata.AnalyzerVersion } },
                properties = ToProperties(new Dictionary<string, string?>
                {
                    ["dosai:inputPath"] = result.Metadata.InputPath,
                    ["dosai:crypto:assetCount"] = result.Statistics.AssetCount.ToString(CultureInfo.InvariantCulture),
                    ["dosai:crypto:operationCount"] = result.Statistics.OperationCount.ToString(CultureInfo.InvariantCulture),
                    ["dosai:crypto:materialCount"] = result.Statistics.MaterialCount.ToString(CultureInfo.InvariantCulture),
                    ["dosai:crypto:protocolCount"] = result.Statistics.ProtocolCount.ToString(CultureInfo.InvariantCulture),
                    ["dosai:crypto:findingCount"] = result.Statistics.FindingCount.ToString(CultureInfo.InvariantCulture),
                    ["dosai:crypto:dataFlowSliceCount"] = result.Statistics.CryptoDataFlowSliceCount.ToString(CultureInfo.InvariantCulture),
                    ["dosai:crypto:dependencyDataFlowSliceCount"] = result.Statistics.CryptoDependencyDataFlowSliceCount > 0 ? result.Statistics.CryptoDependencyDataFlowSliceCount.ToString(CultureInfo.InvariantCulture) : null
                })
            },
            ["components"] = components,
            ["dependencies"] = dependencies,
            ["vulnerabilities"] = vulnerabilities
        };
        JsonSerializer.Serialize(stream, bom, JsonOptions);
    }

    /// <summary>
    ///     Maps a dosai asset type onto the CycloneDX <c>cryptoProperties.assetType</c> enum.
    ///     The hyphenated <c>related-crypto-material</c> spelling accepts both dosai forms.
    /// </summary>
    private static string ToCycloneDxAssetType(string? assetType) => (assetType ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "certificate" => "certificate",
        "protocol" => "protocol",
        "relatedcryptomaterial" or "related-crypto-material" => "related-crypto-material",
        _ => "algorithm"
    };

    /// <summary>
    ///     Maps a dosai crypto family onto the CycloneDX <c>algorithmProperties.primitive</c>
    ///     enum when the concepts coincide; returns null otherwise so the property is omitted
    ///     rather than guessed (the family always survives as a dosai:crypto:family property).
    /// </summary>
    private static string? ToCycloneDxPrimitive(string? algorithm, string? family) => (algorithm ?? string.Empty).Trim() switch
    {
        // The algorithm decides first: dosai's families are coarser than the CycloneDX
        // primitives (ML-KEM is a key-agreement family member but a KEM, AES-GCM is symmetric but
        // authenticated encryption).
        "ML-KEM" or "Composite ML-KEM" => "kem",
        "AES-GCM" or "AES-CCM" or "ChaCha20-Poly1305" => "ae",
        "AES" or "3DES" or "DES/RC2/RC4" => "block-cipher",
        "HPKE" => "pke",
        "CSPRNG" => "drbg",
        "SHAKE" => "xof",
        "ECDSA" or "DSA" or "ML-DSA" or "SLH-DSA" or "Composite ML-DSA" => "signature",
        _ => ToCycloneDxPrimitive(family)
    };

    private static string? ToCycloneDxPrimitive(string? family) => (family ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "hash" => "hash",
        "mac" => "mac",
        "signature" => "signature",
        "kdf" => "kdf",
        "key-agreement" => "key-agree",
        "kem" => "kem",
        "block-cipher" => "block-cipher",
        "stream-cipher" => "stream-cipher",
        "pke" => "pke",
        "drbg" => "drbg",
        "xof" => "xof",
        "ae" => "ae",
        "combiner" => "combiner",
        _ => null
    };

    /// <summary>
    ///     Maps a dosai protocol name onto the CycloneDX <c>protocolProperties.type</c> enum;
    ///     an unrecognized protocol is reported as <c>other</c>, the schema's catch-all.
    /// </summary>
    private static string ToCycloneDxProtocolType(string? name) => (name ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "tls" => "tls",
        "ssh" => "ssh",
        "ipsec" => "ipsec",
        "ike" => "ike",
        "sstp" => "sstp",
        "wpa" => "wpa",
        _ => "other"
    };

    private static IEnumerable<object> BuildDependencies(CryptoAnalysisResult result)
    {
        var materialReferencesBySliceId = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var material in result.Materials)
        {
            var materialReference = $"dosai:crypto:material:{material.Id}";
            foreach (var sliceId in material.DataFlowSliceIds.Distinct(StringComparer.Ordinal))
            {
                if (!materialReferencesBySliceId.TryGetValue(sliceId, out var materialReferences))
                {
                    materialReferences = new SortedSet<string>(StringComparer.Ordinal);
                    materialReferencesBySliceId[sliceId] = materialReferences;
                }
                materialReferences.Add(materialReference);
            }
        }

        foreach (var operation in result.Operations)
        {
            var sourceMaterialReferences = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var sliceId in operation.DataFlowSliceIds.Distinct(StringComparer.Ordinal))
            {
                if (!materialReferencesBySliceId.TryGetValue(sliceId, out var materialReferences)) continue;
                sourceMaterialReferences.UnionWith(materialReferences);
            }
            var sourceMaterials = sourceMaterialReferences.ToArray();
            if (sourceMaterials.Length > 0)
            {
                yield return new { @ref = $"dosai:crypto:operation:{operation.Id}", dependsOn = sourceMaterials };
            }
        }
    }

    private static object[] ToProperties(Dictionary<string, string?> values) => values
        .Where(kvp => !string.IsNullOrWhiteSpace(kvp.Value))
        .Select(kvp => new { name = kvp.Key, value = kvp.Value })
        .ToArray();

    private static int[] ParseCwe(string cwe) => int.TryParse(cwe.Replace("CWE-", string.Empty, StringComparison.OrdinalIgnoreCase), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? [number] : [];

    private static string FormatLocation(CodeLocation location) => $"{location.Path ?? location.FileName}:{location.LineNumber}:{location.ColumnNumber}";
}
