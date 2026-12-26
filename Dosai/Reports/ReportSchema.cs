using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Text.Json.Schema;
using Depscan.DataFlow;
using Depscan.Model;

namespace Depscan.Reports;

/// <summary>
///     Generates the JSON Schema of the <c>methods</c> and <c>dataflows</c> reports (issue
///     #135). The shapes come from the result types through
///     <see cref="JsonSchemaExporter" /> with the same <see cref="JsonSerializerOptions" /> the
///     writers use, so nullability, optional properties and the enum values of the closed sets
///     are what the serializer actually writes; only the titles, the descriptions, the closed
///     string sets that are plain strings in the code, and the major-version constraint on
///     <c>Metadata.SchemaVersion</c> are layered on by this class. The generated files are
///     checked in under <c>schema/</c> and regenerated with the hidden
///     <c>dosai schema --report &lt;methods|dataflows&gt; --o &lt;file&gt;</c> command.
/// </summary>
internal static class ReportSchema
{
    /// <summary>
    ///     The exposures <see cref="TransparencyBuilder.ExposureFor" /> returns, in its switch
    ///     order: the schema enum and the classifier must stay in step.
    /// </summary>
    internal static readonly string[] Exposures =
    [
        "anonymous-http", "authenticated-http", "anonymous-rpc", "authenticated-rpc", "queue", "mcp", "cli", "internal", "anonymous"
    ];

    /// <summary>
    ///     The severities <see cref="TransparencyBuilder" /> ranks (<c>SeverityRank</c>) and a
    ///     pattern can declare: the schema enum and the rank table must stay in step.
    /// </summary>
    internal static readonly string[] Severities = ["info", "low", "medium", "high", "critical"];

    public static JsonNode Generate(string report)
    {
        var (rootType, writerOptions) = report switch
        {
            "dataflows" => (typeof(DataFlowResult), DataFlowAnalyzer.JsonOptions),
            _ => (typeof(MethodsSlice), Dosai.Options)
        };
        // The exporter insists on an explicit resolver; the writer's contract is the default
        // reflection one, so the copy carries it and nothing else changes.
        var options = new JsonSerializerOptions(writerOptions) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        var schema = (JsonObject)options.GetJsonSchemaAsNode(rootType, new JsonSchemaExporterOptions { TransformSchemaNode = TransformSchemaNode });
        schema.Insert(0, "$id", (JsonNode)$"https://raw.githubusercontent.com/owasp-dep-scan/dosai/main/schema/dosai-{report}-5.2.0.schema.json");
        schema.Insert(0, "$schema", (JsonNode)"https://json-schema.org/draft/2020-12/schema");
        return schema;
    }

    /// <summary>Formatted for checking in: the generator writes the file exactly like this.</summary>
    public static string GenerateText(string report) => Generate(report).ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    private static JsonNode TransformSchemaNode(JsonSchemaExporterContext context, JsonNode node)
    {
        if (node is not JsonObject schema)
        {
            return node;
        }

        // Property-level rules first: the closed string sets and the version constraint. A
        // $ref object takes no sibling keywords, and the exporter never meets both cases at
        // once (a $ref has no property context).
        if (context.PropertyInfo is { } property && property.DeclaringType is not null)
        {
            var key = $"{property.DeclaringType.Name}.{property.Name}";
            if (PropertyEnums.TryGetValue(key, out var values) && schema.ContainsKey("type"))
            {
                schema["enum"] = new JsonArray(values.Select(value => JsonValue.Create(value)).ToArray());
            }

            if (key == "AnalysisMetadata.SchemaVersion")
            {
                schema["pattern"] = "^5\\.";
                schema["description"] = "The schema major is 5; a report of another major version is not valid against this file.";
            }
        }

        // Type-level titles and descriptions, on every node that describes one of the known
        // objects (the exporter inlines, so each site carries them; a $ref stays bare because
        // 2020-12 allows siblings but a validator may ignore them).
        if (context.TypeInfo?.Type is { } declared && !schema.ContainsKey("$ref") && schema.ContainsKey("properties") && Types.TryGetValue(declared.Name, out var described))
        {
            schema.Insert(0, "description", JsonValue.Create(described.Description));
            schema.Insert(0, "title", JsonValue.Create(described.Title));
        }

        return schema;
    }

    /// <summary>The closed string sets the serializer would otherwise write as plain strings.</summary>
    private static readonly Dictionary<string, string[]> PropertyEnums = new(StringComparer.Ordinal)
    {
        // ExposureFor's switch arms; see Exposures.
        ["AttackSurfaceGroup.Exposure"] = Exposures,
        ["AttackSurfaceEntry.Exposure"] = Exposures,
        ["ExploitChain.Exposure"] = Exposures,
        // TrustZones constants (Frameworks/ServiceModel.cs).
        ["ServiceComponent.TrustZone"] = [Frameworks.TrustZones.Public, Frameworks.TrustZones.Authenticated, Frameworks.TrustZones.Internal, Frameworks.TrustZones.External, Frameworks.TrustZones.Unknown],
        // SeverityRank's table; see Severities. Slice and weakness severities are left open: a
        // --patterns file's severity passes through to them as written.
        ["SecurityFinding.Severity"] = Severities,
        // The one scope a flow can carry today (TransparencyBuilder.DependencyScope).
        ["DataFlowSlice.Scope"] = [TransparencyBuilder.DependencyScope],
        ["WeaknessCandidate.Scope"] = [TransparencyBuilder.DependencyScope]
    };

    private sealed record TypeDescription(string Title, string Description);

    /// <summary>One entry per object type of the two reports, named the way the exporter names its definitions.</summary>
    private static readonly Dictionary<string, TypeDescription> Types = new(StringComparer.Ordinal)
    {
        ["MethodsSlice"] = new("Dosai methods report", "The report of the methods command: the tree's methods, calls, endpoints, reachability facts and derived review sections."),
        ["DataFlowResult"] = new("Dosai dataflows report", "The report of the dataflows command: the taint graph, its slices, and the weaknesses, chains and reachability derived from them."),
        ["AnalysisMetadata"] = new("Report metadata", "The report's identity: schema and analyzer versions, when it was written, for which input, and which target frameworks governed conditional compilation."),
        ["ProjectGuardTarget"] = new("Per-project guard target", "One project's detected target frameworks and the single one its files' conditional-compilation guards resolved against."),
        ["Dependency"] = new("Dependency", "A namespace or assembly the tree uses, with the package purl when one is known."),
        ["Method"] = new("Method", "One method or constructor of the tree, with its signature, parameters and attributes."),
        ["MethodIdentity"] = new("Method identity", "The stable identity of a method across passes and projects."),
        ["Parameter"] = new("Parameter", "One parameter of a method."),
        ["CustomAttributeInfo"] = new("Custom attribute", "One attribute applied to a member, with its constructor and named arguments."),
        ["CustomAttributeArgumentInfo"] = new("Attribute constructor argument", "One constructor argument of an attribute in the structured form of schema 5.1.0: a scalar carries its value, an array sets IsArray and lists Elements, a null constant sets IsNull."),
        ["NamedArgumentInfo"] = new("Attribute named argument", "One named argument of an attribute; Value is null when the argument is null."),
        ["AnalysisEvidence"] = new("Analysis evidence", "How one fact was derived: the kind of analysis, where in the tree, and with what confidence."),
        ["MethodCalls"] = new("Call site", "One call site: caller, callee, the call's kind and the evidence it was found by."),
        ["CallLocation"] = new("Call location", "Where a call site sits: file, line, column and the member's own location."),
        ["AssemblyInformation"] = new("Assembly information", "One inspected assembly's identity, target framework and references."),
        ["PropertyInfo"] = new("Property", "One property of the tree with its type and attributes."),
        ["FieldInfo"] = new("Field", "One field of the tree with its type and attributes."),
        ["EventInfo"] = new("Event", "One event of the tree with its handler type and attributes."),
        ["ConstructorInfo"] = new("Constructor", "One constructor of the tree with its parameters and attributes."),
        ["CallGraph"] = new("Call graph", "The merged source and assembly call graph: every method node and every call edge."),
        ["MethodNode"] = new("Call-graph node", "One method in the call graph, with its signature, location and package purl."),
        ["MethodCallEdge"] = new("Call-graph edge", "One call edge: source and target method ids, the call type, and the evidence kind that produced it."),
        ["ApiEndpoint"] = new("API endpoint", "One HTTP endpoint the tree serves: path, verb, route template, authorization and the framework that mapped it."),
        ["EntryPoint"] = new("Entry point", "One attacker-reachable entry point: an HTTP route, an RPC handler, a queue consumer, a CLI main, with its MethodId into the call graph."),
        ["NodeReachability"] = new("Node reachability", "Which entry points reach one call-graph node, how deep it sits and its cycle membership. ReachableEntryPoints is bounded to 16; Reachable is exact."),
        ["RecursionCluster"] = new("Recursion cluster", "A strongly-connected component with more than one member, or a self-recursive method."),
        ["DeadCodeEntry"] = new("Dead code", "A method no entry point reaches and no reflection or DI evidence keeps alive."),
        ["SecurityFinding"] = new("Security finding", "One rule-based security finding of the framework analyzers, with severity and evidence."),
        ["PackageReachability"] = new("Package reachability", "What one package purl is reachable from: the nodes, edges and slices that carry it, the entry points that reach it, and the locations that evidence it."),
        ["ReachabilityLocation"] = new("Reachability location", "A file and line one reachability fact came from."),
        ["SourceAssemblyMapping"] = new("Source-assembly mapping", "Which assembly a source file's members lowered into, for joining the two passes' rows."),
        ["ServiceComponent"] = new("Service", "One service of the tree (an HTTP service, a hub, a job host) with its operations and trust zone."),
        ["ServiceOperation"] = new("Service operation", "One operation of a service: verb, path, route template, authentication and the method that implements it."),
        ["ServiceDataFlow"] = new("Service data classification", "One classification of the data a service takes in or returns, with the member that triggered it."),
        ["AiComponent"] = new("AI component", "One AI model or agent integration the tree uses."),
        ["DetectedFramework"] = new("Detected framework", "One framework detected in the tree, with version and evidence."),
        ["DataFlowNode"] = new("Data-flow node", "One node of the taint graph: a source, sink, assignment or call, with its method, location and package purl."),
        ["DataFlowEdge"] = new("Data-flow edge", "One propagation of taint between two nodes, with its kind and the argument it flowed through."),
        ["DataFlowSlice"] = new("Data-flow slice", "One source-to-sink path through the taint graph, with its categories, evidence and severity."),
        ["DataFlowMethodSummary"] = new("Method summary", "The interprocedural summary of one method: what it taints, sanitizes and sinks."),
        ["SanitizedFlow"] = new("Sanitized flow", "One taint path that a sanitizer stopped, with the sanitizer that stopped it."),
        ["ExploitChain"] = new("Exploit chain", "One concrete route an attacker takes: the entry point, the call path to the sink, and the entry point's exposure."),
        ["AttackSurfaceGroup"] = new("Attack-surface group", "The entry points of one exposure class with per-group rollups of chains and weaknesses."),
        ["AttackSurfaceEntry"] = new("Attack-surface entry", "One entry point's row in the attack-surface view."),
        ["WeaknessCandidate"] = new("Weakness candidate", "One candidate weakness over a data-flow slice, with its CWE, confidence and severity."),
        ["DangerousApiReachability"] = new("Dangerous-API reachability", "Which entry points reach one dangerous API category, with the slices that evidence it."),
        ["DataFlowPattern"] = new("Data-flow pattern", "One source, sink, sanitizer or passthrough pattern, built in or user-supplied."),
        ["DataFlowStatistics"] = new("Data-flow statistics", "Counts of the analyzed files, nodes, edges, slices and findings.")
    };
}
