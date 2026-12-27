using System.Text.Json;
using System.Text.Json.Serialization;
using Depscan.Crypto;
using Depscan.DataFlow;
using Depscan.Infrastructure;
using Depscan.Projects;
using Depscan.References;
using Depscan.Reports;

namespace Depscan;

public static class McpServer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static int Run(string? defaultPath = null, string? patternsPath = null, string? patternPacks = null, string? rootPath = null, TextReader? input = null, TextWriter? output = null)
    {
        input ??= Console.In;
        output ??= Console.Out;

        // Optional confinement: when set, every path the server touches (each path-valued tool
        // argument of PathArgumentNames, and the configured default path and patterns file)
        // must resolve under this directory, with symbolic links resolved on every existing
        // component. Analysis output carries source-derived text, so an unrestricted server
        // lets any connected client read any directory on the host through tool results.
        string? confinedRoot = null;
        if (!string.IsNullOrWhiteSpace(rootPath))
        {
            confinedRoot = Path.GetFullPath(rootPath);
            if (!Directory.Exists(confinedRoot))
            {
                WriteError(output, null, -32001, $"--mcp-root directory does not exist: {confinedRoot}");
                return 2;
            }

            if (!string.IsNullOrWhiteSpace(defaultPath) && !IsUnderRoot(defaultPath, confinedRoot))
            {
                WriteError(output, null, -32001, $"--path must fall under --mcp-root when confinement is enabled.");
                return 2;
            }

            if (!string.IsNullOrWhiteSpace(patternsPath) && !IsUnderRoot(patternsPath, confinedRoot))
            {
                WriteError(output, null, -32001, $"--patterns must fall under --mcp-root when confinement is enabled.");
                return 2;
            }
        }

        // Enumeration follows the same root as the argument checks: while this scope is active,
        // the shared tree walk does not follow a link out of the root.
        using var enumerationConfinement = confinedRoot is null ? null : SafeFileRead.ConfineTo(confinedRoot);

        string? line;
        while ((line = input.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonRpcRequest? request = null;
            try
            {
                request = JsonSerializer.Deserialize<JsonRpcRequest>(line, JsonOptions);
                if (request is null)
                {
                    WriteError(output, null, -32700, "Invalid JSON-RPC request.");
                    continue;
                }

                // Debug lines go to stderr through DebugLog; the JSON-RPC stream on the output
                // writer is untouched, so --debug never corrupts the protocol.
                using var requestPhase = DebugLog.Enabled ? DebugLog.Phase($"mcp request {request.Method}") : null;
                var result = Handle(request, defaultPath, patternsPath, patternPacks, confinedRoot);
                WriteResult(output, request.Id, result);
            }
            // Every non-fatal exception answers that one request with a JSON-RPC error
            // object and the loop continues: a malformed tool argument, a pattern file that
            // fails validation or an analysis that throws must not end a server other
            // requests still depend on (a NullReferenceException here used to end it).
            catch (Exception ex)
            {
                WriteError(output, request?.Id, -32000, ex.Message);
            }
        }

        return 0;
    }

    /// <summary>
    ///     True when <paramref name="candidate" /> resolves inside <paramref name="root" />:
    ///     every existing component of both paths is resolved to its final link target
    ///     (<see cref="SafeFileRead.TryResolvePhysicalPath" />), so a link placed under the root
    ///     cannot point the comparison at a directory outside it, and components past the first
    ///     missing one are compared as written. A path whose links cannot be resolved (a cycle, a
    ///     permission error) counts as outside the root. Comparison ignores case on macOS and
    ///     Windows, as the file system does.
    /// </summary>
    internal static bool IsUnderRoot(string candidate, string root)
    {
        var resolvedRoot = SafeFileRead.TryResolvePhysicalPath(root);
        if (resolvedRoot is null)
        {
            return false;
        }
        var resolvedCandidate = SafeFileRead.TryResolvePhysicalPath(candidate);
        return resolvedCandidate is not null && SafeFileRead.IsWithinRoot(resolvedCandidate, resolvedRoot);
    }

    private static object Handle(JsonRpcRequest request, string? defaultPath, string? patternsPath, string? patternPacks, string? confinedRoot = null)
    {
        return request.Method switch
        {
            "initialize" => new
            {
                protocolVersion = "2024-11-05",
                serverInfo = new { name = "dosai", version = typeof(Dosai).Assembly.GetName().Version?.ToString() ?? "dev" },
                capabilities = new { tools = new { } }
            },
            "tools/list" => new
            {
                tools = new[]
                {
                    Tool("dosai.methods", "Inspect source/assembly methods, call graph, endpoints, and reachability."),
                    Tool("dosai.dataflows", "Run source-to-sink data-flow slicing."),
                    Tool("dosai.crypto", "Detect cryptographic assets, operations, materials, misuse, and CBOM evidence."),
                    Tool("dosai.agent_context", "Generate compact agent context from data-flow analysis."),
                    Tool("dosai.services", "List detected framework services: inbound endpoints (MVC, minimal APIs, gRPC, hubs, functions) and outbound dependencies (inference endpoints, queues, vector stores), with resolved paths, confidence, trust zones, and data classifications."),
                    Tool("dosai.ai_components", "List AI inventory: models (ids and on-disk artifacts with SHA-256), MCP tools with JSON Schemas, prompts (redacted by default), agents, embeddings."),
                    Tool("dosai.query", "Filter Dosai JSON with queries like slices[sinkCategory=sql]."),
                    Tool("dosai.exploit_chains", "List exploit chains: resolved entry point → call path → taint slice → sink linkages with exposure classification."),
                    Tool("dosai.attack_surface", "Attack-surface view: entry points grouped by exposure (anonymous-http, rpc, cli, queue, mcp) with the weakness candidates and chains that reach each."),
                    Tool("dosai.reachability", "Per-node reachability facts from the call graph: which entry points reach a node, at what depth, plus fan-in/fan-out and dead-code flags.")
                }
            },
            "tools/call" => CallTool(request.Params, defaultPath, patternsPath, patternPacks, confinedRoot),
            _ => throw new ArgumentException($"Unsupported MCP/JSON-RPC method: {request.Method}")
        };
    }

    private static object CallTool(JsonElement? parameters, string? defaultPath, string? patternsPath, string? patternPacks, string? confinedRoot = null)
    {
        if (parameters is null)
        {
            throw new ArgumentException("Missing tool call parameters.");
        }

        var name = GetString(parameters.Value, "name") ?? throw new ArgumentException("Missing tool name.");
        // Per-root caches (targets, global usings, framework packs) outlive one analysis in this
        // long-lived process; a tree restored, built or edited between two calls must be seen
        // fresh, exactly as a new CLI process would see it.
        TargetFrameworkDetection.ResetCaches();
        LanguageVersionDetection.ResetCache();
        SafeFileRead.ResetInventory();
        GlobalUsings.ResetCache();
        MsBuildImports.ResetCache();
        FrameworkReferences.ResetTreeCache();
        TreeFrameworks.ResetCache();
        NuGetRestoreCache.ResetCache();
        ExternAliases.ResetCache();
        PackageUrlResolver.ResetMissingHintPathCache();
        // One scope per tool call: every analysis the tool runs reports the call's own failures.
        using var readFailures = SafeFileRead.BeginReadFailureScope();
        var arguments = GetProperty(parameters.Value, "arguments") ?? default;
        var path = GetString(arguments, "path") ?? defaultPath;
        var localPatterns = GetString(arguments, "patterns") ?? patternsPath;
        var localPatternPacks = GetString(arguments, "patternPacks") ?? patternPacks;

        // The server defaults were checked once at startup and an argument the client sent was
        // checked above; both are re-checked here on every request, against the links as they
        // resolve now, so the check sits directly before the reads the tool performs. A file
        // swapped after these checks is refused by the confined open that reads it.
        if (confinedRoot is not null)
        {
            if (path is not null && !IsUnderRoot(path, confinedRoot))
            {
                throw new ArgumentException($"{PathArgumentLabel("path")} is outside the --mcp-root confinement: {path}");
            }
            if (localPatterns is not null && !IsUnderRoot(localPatterns, confinedRoot))
            {
                throw new ArgumentException($"{PathArgumentLabel("patterns")} is outside the --mcp-root confinement: {localPatterns}");
            }
        }
        TestingHookAfterArgumentChecks?.Invoke();

        // One list of every path-valued argument (PathArgumentNames), checked with links
        // resolved, so a future path argument joins the list instead of an if-chain that can
        // miss it. The server-level defaults were already checked at startup.
        if (confinedRoot is not null)
        {
            foreach (var argumentName in PathArgumentNames)
            {
                var value = GetString(arguments, argumentName);
                if (value is not null && !IsUnderRoot(value, confinedRoot))
                {
                    throw new ArgumentException($"{PathArgumentLabel(argumentName)} is outside the --mcp-root confinement: {value}");
                }
            }
        }

        object payload = name switch
        {
            "dosai.methods" => JsonSerializer.Deserialize<object>(Dosai.GetMethods(RequirePath(path), MethodsSections.Parse(GetString(arguments, "sections"))), JsonOptions)!,
            "dosai.dataflows" => DataFlowAnalyzer.Analyze(RequirePath(path), localPatterns, localPatternPacks),
            "dosai.crypto" => JsonSerializer.Deserialize<object>(CryptoAnalyzer.GetCryptoAnalysis(RequirePath(path), GetString(arguments, "format") ?? "dosai", GetString(arguments, "crypto_dataflows")), JsonOptions)!,
            "dosai.agent_context" => TransparencyBuilder.BuildAgentContext(DataFlowAnalyzer.Analyze(RequirePath(path), localPatterns, localPatternPacks), RequirePath(path)),
            "dosai.services" => ServicesPayload(RequirePath(path)),
            "dosai.ai_components" => AiComponentsPayload(RequirePath(path)),
            "dosai.query" => JsonSerializer.Deserialize<object>(DosaiQueryEngine.QueryJson(LoadQueryInput(arguments, path, localPatterns, localPatternPacks), GetString(arguments, "query") ?? "slices"), JsonOptions)!,
            // Thin wrappers over one analyzer entry point each, no analysis logic lives here.
            "dosai.exploit_chains" => DataFlowAnalyzer.Analyze(RequirePath(path), localPatterns, localPatternPacks).ExploitChains,
            "dosai.attack_surface" => DataFlowAnalyzer.Analyze(RequirePath(path), localPatterns, localPatternPacks).AttackSurface,
            "dosai.reachability" => ReachabilityPayload(RequirePath(path), GetString(arguments, "nodeId")),
            _ => throw new ArgumentException($"Unsupported tool: {name}")
        };

        return new
        {
            content = new[]
            {
                new { type = "text", text = JsonSerializer.Serialize(payload, JsonOptions) }
            }
        };
    }

    /// <summary>Services payload for dosai.services: services with their operations and frameworks detected.</summary>
    private static object ServicesPayload(string path)
    {
        var slice = Dosai.GetMethodsSlice(path);
        return new
        {
            services = slice.Services,
            frameworks = slice.Frameworks,
            endpoints = slice.ApiEndpoints,
            diagnostics = slice.Diagnostics
        };
    }

    /// <summary>AI inventory payload for dosai.ai_components.</summary>
    private static object AiComponentsPayload(string path)
    {
        var slice = Dosai.GetMethodsSlice(path);
        return new { aiComponents = slice.AiComponents, diagnostics = slice.Diagnostics };
    }

    /// <summary>
    ///     Reachability payload for dosai.reachability: per-node entry points/depths/fan-outs.
    ///     The optional nodeId argument narrows to one node; absent it returns the full index.
    /// </summary>
    private static object ReachabilityPayload(string path, string? nodeId)
    {
        var slice = Dosai.GetMethodsSlice(path);
        var reachability = string.IsNullOrWhiteSpace(nodeId)
            ? slice.Reachability
            : (slice.Reachability ?? []).Where(facts => string.Equals(facts.NodeId, nodeId, StringComparison.Ordinal)).ToList();
        return new { reachability, deadCode = slice.DeadCode, diagnostics = slice.Diagnostics };
    }

    private static string LoadQueryInput(JsonElement arguments, string? path, string? patternsPath, string? patternPacks)
    {
        var inputFile = GetString(arguments, "input");
        if (!string.IsNullOrWhiteSpace(inputFile))
        {
            return SafeFileRead.TryReadAllText(inputFile, out var inputText) ? inputText : throw new IOException($"could not read the input file: {inputFile}");
        }
        return JsonSerializer.Serialize(DataFlowAnalyzer.Analyze(RequirePath(path), patternsPath, patternPacks), JsonOptions);
    }

    private static string RequirePath(string? path) => string.IsNullOrWhiteSpace(path) ? throw new ArgumentException("A path is required.") : path;

    /// <summary>
    ///     Every tool argument that names a file or directory the server reads, in tool-schema
    ///     spelling. Confinement checks each against --mcp-root before dispatch. The list is
    ///     pinned against the schema declared in <see cref="Tool" /> by a test, so a new
    ///     path-valued argument fails the suite until it joins this list.
    /// </summary>
    /// <summary>Test seam: runs once per tool call, after the argument checks and before dispatch, so a test can swap a file exactly between the check and the read.</summary>
    internal static Action? TestingHookAfterArgumentChecks;

    internal static readonly string[] PathArgumentNames = ["path", "patterns", "input"];

    private static string PathArgumentLabel(string argumentName) => argumentName switch
    {
        "path" => "Path",
        "patterns" => "Patterns file",
        "input" => "Input file",
        _ => argumentName
    };

    private static object Tool(string name, string description) => new
    {
        name,
        description,
        inputSchema = new
        {
            type = "object",
            // A property added here that names a file or directory must also join
            // PathArgumentNames, or confinement will not check it.
            properties = new Dictionary<string, object>
            {
                ["path"] = new { type = "string", description = "File or directory to inspect." },
                ["patterns"] = new { type = "string", description = "Optional data-flow pattern JSON file." },
                ["patternPacks"] = new { type = "string", description = "Comma-separated built-in pattern packs." },
                ["format"] = new { type = "string", description = "Output format for dosai.crypto: dosai, cyclonedx." },
                ["crypto_dataflows"] = new { type = "string", description = "How much of the crypto data-flow graph to include in dosai.crypto output: full (default), slices, none. Agents that only need assets/operations/materials should pass none." },
                ["sections"] = new { type = "string", description = "Comma-separated top-level sections to include in dosai.methods output, e.g. 'metadata,callgraph'. Metadata is always included, and Metadata.OmittedSections names what was left out." },
                ["input"] = new { type = "string", description = "Existing Dosai JSON file for dosai.query." },
                ["query"] = new { type = "string", description = "Query expression for dosai.query." },
                ["nodeId"] = new { type = "string", description = "Optional node id to narrow dosai.reachability to a single call-graph node." }
            }
        }
    };

    private static JsonElement? GetProperty(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        foreach (var property in element.EnumerateObject())
        {
            if (property.NameEquals(name)) return property.Value;
        }
        return null;
    }

    private static string? GetString(JsonElement element, string name)
    {
        var property = GetProperty(element, name);
        return property is { ValueKind: JsonValueKind.String } ? property.Value.GetString() : null;
    }

    private static void WriteResult(TextWriter output, JsonElement? id, object result)
    {
        output.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }, JsonOptions));
        output.Flush();
    }

    private static void WriteError(TextWriter output, JsonElement? id, int code, string message)
    {
        output.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }, JsonOptions));
        output.Flush();
    }

    private sealed class JsonRpcRequest
    {
        public string Jsonrpc { get; set; } = "2.0";
        public JsonElement? Id { get; set; }
        public required string Method { get; set; }
        public JsonElement? Params { get; set; }
    }
}
