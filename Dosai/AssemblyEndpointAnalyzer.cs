using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Depscan;

/// <summary>
///     HTTP endpoints of assembly-only inputs, read from metadata and IL: MVC controllers
///     (<c>[HttpGet]</c> and friends, <c>[Route]</c> with <c>[controller]</c>/<c>[action]</c>
///     tokens, <c>[Authorize]</c>/<c>[AllowAnonymous]</c>, <c>[ApiController]</c>, a
///     <c>ControllerBase</c>/<c>Controller</c> base type) and minimal-API registrations (a route
///     <c>ldstr</c> and a handler <c>ldftn</c> feeding a <c>Map*</c> call, the delegate shape the IL
///     call graph resolves). An assembly the tree builds from source is skipped: the source
///     providers already report its endpoints with full fidelity.
/// </summary>
internal static class AssemblyEndpointAnalyzer
{
    internal const string Framework = "assembly-il";

    private static readonly Dictionary<string, string> HttpAttributes = new(StringComparer.Ordinal)
    {
        ["HttpGetAttribute"] = "GET", ["HttpPostAttribute"] = "POST", ["HttpPutAttribute"] = "PUT", ["HttpDeleteAttribute"] = "DELETE",
        ["HttpPatchAttribute"] = "PATCH", ["HttpHeadAttribute"] = "HEAD", ["HttpOptionsAttribute"] = "OPTIONS"
    };

    private static readonly Dictionary<string, string> MapVerbs = new(StringComparer.Ordinal)
    {
        ["MapGet"] = "GET", ["MapPost"] = "POST", ["MapPut"] = "PUT", ["MapDelete"] = "DELETE", ["MapPatch"] = "PATCH", ["Map"] = "ANY", ["MapMethods"] = "ANY", ["MapFallback"] = "ANY"
    };

    /// <summary>One endpoint's handler: its assembly, metadata token, and the call-graph / data-flow id.</summary>
    /// <param name="ExposingAssemblyPath">
    ///     The assembly that exposes the route: the controller's file for an action (an inherited
    ///     action's method may live in a package), the registering assembly for a minimal API.
    /// </param>
    internal sealed record Handler(string AssemblyPath, int MetadataToken, string MethodId, string Route, string ExposingAssemblyPath);

    internal sealed record Result(List<ApiEndpoint> Endpoints, List<EntryPoint> EntryPoints, List<Handler> Handlers)
    {
        /// <summary>Per endpoint, the data classifications of its handler's inputs and a mass-assignment-shaped request type.</summary>
        public Dictionary<ApiEndpoint, (List<string> Sensitive, string? MassAssignmentDto)> Inputs { get; } = new(ReferenceEqualityComparer.Instance);

        /// <summary>Whether any analyzed assembly registers <c>AutoValidateAntiforgeryTokenAttribute</c> as a global filter.</summary>
        public bool GlobalAntiforgery { get; set; }

        /// <summary>Every operation id emitted so far, so a later method on the same verb and path gets an id of its own.</summary>
        public HashSet<string> OperationIds { get; } = new(StringComparer.Ordinal);

        /// <summary>Every (operation id, method id) pair the conventional expansion emitted: one method under two patterns that expand alike is one row.</summary>
        public HashSet<(string OperationId, string MethodId)> ConventionalRows { get; } = [];

        /// <summary>The endpoints with their inputs, for the metadata-only security rules.</summary>
        public List<(ApiEndpoint Endpoint, IReadOnlyList<string> Sensitive, string? MassAssignmentDto)> ForSecurityRules() =>
            [.. Endpoints.Select(endpoint => Inputs.TryGetValue(endpoint, out var inputs) ? (endpoint, (IReadOnlyList<string>)inputs.Sensitive, inputs.MassAssignmentDto) : (endpoint, [], null))];
    }

    /// <summary>Endpoints of every analyzable assembly under <paramref name="path" /> that the tree does not build from source.</summary>
    internal static Result Analyze(string path, IReadOnlyList<Method>? knownMethods, ICollection<string> diagnostics)
    {
        var result = new Result([], [], []);
        List<string> files;
        try
        {
            files = AssemblyScope.GetAssemblyFiles(path, includeBuildArtifacts: false, excludeBinWhenSourceFilesPresent: false, diagnostics.Add);
            files = AssemblyCopies.Collapse(path, files).Distinct.ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result;
        }

        var root = SourceDocumentPaths.Root(path);
        files = files.Where(file => root is null || !TreeFrameworks.IsBuiltFromSource(root, file)).ToList();

        // Every file opens once and stays open for the whole pass: the controller pass follows
        // base types across assemblies (issue #142's M2), so one reader per file is shared.
        var (readers, assemblyPaths, relativePaths, fileNames) = OpenSet(files, root, diagnostics.Add);
        var unreadableBodies = new UnreadableMethodBodies();
        foreach (var peReader in readers)
        {
            try
            {
                result.GlobalAntiforgery |= RegistersGlobalAntiforgery(peReader, unreadableBodies);
            }
            catch (BadImageFormatException)
            {
                continue;
            }
        }

        try
        {
            var scan = BuildScanContext(readers, assemblyPaths, relativePaths, fileNames, unreadableBodies);
            for (var index = 0; index < readers.Count; index++)
            {
                try
                {
                    AnalyzeAssembly(scan, index, knownMethods, result);
                }
                catch (BadImageFormatException ex)
                {
                    diagnostics.Add($"Could not read endpoints from {relativePaths[index]}: {ex.Message}");
                }
            }

            foreach (var description in unreadableBodies.Describe(readers, relativePaths))
            {
                diagnostics.Add(description);
            }
        }
        finally
        {
            foreach (var peReader in readers)
            {
                peReader.Dispose();
            }
        }

        return result;
    }

    /// <summary>
    ///     The handlers of the whole set: the IL data-flow pass seeds their parameters, and a
    ///     controller's actions may be declared by a base of another file, so the handler list
    ///     needs the same cross-assembly view the endpoint pass has.
    /// </summary>
    internal static List<Handler> Handlers(string basePath, IEnumerable<string> assemblyPaths)
    {
        var root = SourceDocumentPaths.Root(basePath);
        var files = assemblyPaths.Where(file => root is null || !TreeFrameworks.IsBuiltFromSource(root, file)).ToList();
        // One unreadable file skips itself; the handler list must survive a locked or truncated neighbour.
        var (readers, paths, relative, names) = OpenSet(files, root, _ => { });
        try
        {
            var result = new Result([], [], []);
            // Not reported here: Analyze names the bodies of the files it reads, and the data-flow IL pass those of the dependencies it analyzes.
            var unreadableBodies = new UnreadableMethodBodies();
            var scan = BuildScanContext(readers, paths, relative, names, unreadableBodies);
            for (var index = 0; index < readers.Count; index++)
            {
                try
                {
                    AnalyzeAssembly(scan, index, null, result);
                }
                catch (BadImageFormatException)
                {
                }
            }

            return result.Handlers;
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException)
        {
            return [];
        }
        finally
        {
            foreach (var peReader in readers)
            {
                peReader.Dispose();
            }
        }
    }

    /// <summary>
    ///     Opens every file of the set that carries metadata, skipping (and reporting) one that
    ///     cannot be read. Each reader owns its stream and closes it when disposed.
    /// </summary>
    private static (List<PEReader> Readers, List<string> Paths, List<string> RelativePaths, List<string> FileNames) OpenSet(IEnumerable<string> files, string? root, Action<string> report)
    {
        var opened = (Readers: new List<PEReader>(), Paths: new List<string>(), RelativePaths: new List<string>(), FileNames: new List<string>());
        foreach (var file in files)
        {
            PEReader? peReader = null;
            try
            {
                peReader = new PEReader(SafeFileRead.OpenRead(file));
                if (!peReader.HasMetadata)
                {
                    peReader.Dispose();
                    continue;
                }

                opened.Readers.Add(peReader);
                opened.Paths.Add(file);
                opened.FileNames.Add(Path.GetFileName(file));
                opened.RelativePaths.Add(root is { } ? SourceDocumentPaths.RelativePath(root, file) : Path.GetFileName(file));
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                if (peReader is { } && !opened.Readers.Contains(peReader))
                {
                    peReader.Dispose();
                }

                report($"Could not read endpoints from {file}: {ex.Message}");
            }
        }

        return opened;
    }

    /// <summary>Framework assemblies declare no application endpoints and are not followed.</summary>
    private static bool IsFrameworkAssembly(MetadataReader reader, string assemblyPath)
    {
        var name = reader.IsAssembly ? reader.GetString(reader.GetAssemblyDefinition().Name) : Path.GetFileNameWithoutExtension(assemblyPath);
        return name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Microsoft.", StringComparison.Ordinal) || name is "System" or "mscorlib" or "netstandard";
    }

    /// <summary>Builds the shared scan context: conventional registrations, the host flag, and the name-keyed type index.</summary>
    private static IlScanContext BuildScanContext(
        IReadOnlyList<PEReader> readers
        , IReadOnlyList<string> assemblyPaths
        , IReadOnlyList<string> relativePaths
        , IReadOnlyList<string> fileNames
        , UnreadableMethodBodies unreadableBodies
    )
    {
        var templates = new List<IlConventionalTemplate>();
        var typesByName = new Dictionary<string, (int File, TypeDefinitionHandle Type)>(StringComparer.Ordinal);
        var metadataReaders = readers.Select(peReader => peReader.GetMetadataReader()).ToList();
        var anyArea = false;
        var fileByAssemblyName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < metadataReaders.Count; index++)
        {
            var reader = metadataReaders[index];
            if (IsFrameworkAssembly(reader, assemblyPaths[index]))
            {
                continue;
            }

            var assemblyName = reader.IsAssembly ? reader.GetString(reader.GetAssemblyDefinition().Name) : Path.GetFileNameWithoutExtension(assemblyPaths[index]);
            fileByAssemblyName.TryAdd(assemblyName, index);

            // Each registration names the assembly that made it, so a controller is expanded
            // only under the registrations of its own assembly and of the assemblies that load
            // it (issue #173); identical registrations of two apps are two registrations.
            try
            {
                foreach (var template in ConventionalTemplatesWithDefaults(readers[index], unreadableBodies).Select(template => template with { SourceFile = index }))
                {
                    if (!templates.Any(existing => existing.SourceFile == index && existing.SameRegistration(template)))
                    {
                        templates.Add(template);
                    }
                }
            }
            catch (BadImageFormatException)
            {
            }

            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var full = FullTypeName(reader, typeHandle);
                if (!typesByName.ContainsKey(full))
                {
                    typesByName[full] = (index, typeHandle);
                }

                anyArea |= Attributes(reader, reader.GetTypeDefinition(typeHandle).GetCustomAttributes()).Any(attribute => attribute.Name == "AreaAttribute");
            }
        }

        var referencedFiles = new Dictionary<int, HashSet<int>>();
        for (var index = 0; index < metadataReaders.Count; index++)
        {
            var reader = metadataReaders[index];
            if (IsFrameworkAssembly(reader, assemblyPaths[index]))
            {
                continue;
            }

            foreach (var handle in reader.AssemblyReferences)
            {
                if (fileByAssemblyName.TryGetValue(reader.GetString(reader.GetAssemblyReference(handle).Name), out var target) && target != index)
                {
                    if (!referencedFiles.TryGetValue(index, out var targets))
                    {
                        targets = [];
                        referencedFiles.Add(index, targets);
                    }

                    targets.Add(target);
                }
            }
        }

        return new IlScanContext
        {
            Templates = templates,
            HostPresent = AnyHostAssembly(readers),
            AreaIsRequiredValue = anyArea,
            TypesByName = typesByName,
            PeReaders = readers,
            Readers = metadataReaders,
            AssemblyPaths = assemblyPaths,
            RelativePaths = relativePaths,
            FileNames = fileNames,
            ReferencedFiles = referencedFiles,
            UnreadableBodies = unreadableBodies,
        };
    }

    private static void AnalyzeAssembly(IlScanContext scan, int file, IReadOnlyList<Method>? knownMethods, Result result)
    {
        var peReader = scan.PeReaders[file];
        var reader = scan.Readers[file];
        if (IsFrameworkAssembly(reader, scan.AssemblyPaths[file]))
        {
            return;
        }

        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            if (IsIlController(scan, file, typeHandle, type))
            {
                AnalyzeIlController(scan, file, typeHandle, knownMethods, result);
            }
        }

        AnalyzeCompiledRazorPages(reader, scan.AssemblyPaths[file], scan.FileNames[file], scan.RelativePaths[file], knownMethods, result);

        foreach (var methodHandle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(methodHandle);
            if (method.RelativeVirtualAddress != 0)
            {
                AnalyzeMapCalls(reader, peReader, methodHandle, method, scan.AssemblyPaths[file], scan.FileNames[file], scan.RelativePaths[file], knownMethods, result, scan.UnreadableBodies);
            }
        }
    }

    /// <summary>
    ///     A concrete controller as DefaultControllerTypeProvider sees it: public, non-abstract,
    ///     non-generic, named *Controller or deriving from ControllerBase/Controller or carrying a
    ///     [Controller] on its own chain, with a [NonController] anywhere on the chain winning
    ///     (issue #142's M11, M14).
    /// </summary>
    private static bool IsIlController(IlScanContext scan, int file, TypeDefinitionHandle handle, TypeDefinition type)
    {
        var visibility = type.Attributes & TypeAttributes.VisibilityMask;
        if (visibility is not (TypeAttributes.Public or TypeAttributes.NestedPublic) || (type.Attributes & TypeAttributes.Abstract) != 0 || type.GetGenericParameters().Count > 0)
        {
            return false;
        }

        if (ChainCarries(scan, file, handle, "NonControllerAttribute"))
        {
            return false;
        }

        var reader = scan.Readers[file];
        var name = reader.GetString(type.Name);
        var namedController = name.EndsWith("Controller", StringComparison.Ordinal) && !name.Equals("Controller", StringComparison.Ordinal) && !name.EndsWith("ControllerBase", StringComparison.Ordinal);
        return namedController || DerivesFromControllerBase(scan, file, handle) || ChainCarries(scan, file, handle, "ControllerAttribute");
    }

    /// <summary>
    ///     Minimal-API registrations in one body: the route string and the handler's <c>ldftn</c>
    ///     that precede a <c>Map*</c> call (the cached-delegate branch between them is skipped by
    ///     reading in instruction order), then the fluent <c>RequireAuthorization</c> /
    ///     <c>AllowAnonymous</c> calls that follow it.
    /// </summary>
    private static void AnalyzeMapCalls(MetadataReader reader, PEReader peReader, MethodDefinitionHandle owner, MethodDefinition method, string assemblyPath, string fileName, string relativePath, IReadOnlyList<Method>? knownMethods, Result result, UnreadableMethodBodies unreadableBodies)
    {
        MethodBodyBlock? body;
        try
        {
            body = IlMethodBody.Read(peReader, method);
            if (body is null)
            {
                return;
            }
        }
        catch (BadImageFormatException ex)
        {
            unreadableBodies.Record(peReader, owner, ex);
            return;
        }
        var instructions = AssemblyCallGraphAnalyzer.Decode(body.GetILReader()).ToList();
        string? route = null;
        MethodDefinitionHandle? handler = null;
        for (var index = 0; index < instructions.Count; index++)
        {
            var (_, opCode, operand) = instructions[index];
            if (opCode == OpCodes.Ldstr && operand is int stringToken)
            {
                route = reader.GetUserString(MetadataTokens.UserStringHandle(stringToken));
                handler = null;
                continue;
            }

            if ((opCode == OpCodes.Ldftn || opCode == OpCodes.Ldvirtftn) && operand is int functionToken && MetadataTokens.EntityHandle(functionToken) is { Kind: HandleKind.MethodDefinition } function)
            {
                handler = (MethodDefinitionHandle)function;
                continue;
            }

            if ((opCode != OpCodes.Call && opCode != OpCodes.Callvirt) || operand is not int callToken || CalleeName(reader, callToken) is not { } callee ||
                !MapVerbs.TryGetValue(callee.Name, out var verb) || !callee.Type.Contains("EndpointRouteBuilder", StringComparison.Ordinal) && !callee.Type.Contains("WebApplication", StringComparison.Ordinal) && !callee.Type.Contains("RouteGroupBuilder", StringComparison.Ordinal))
            {
                continue;
            }

            if (route is null || handler is not { } handlerHandle)
            {
                route = null;
                handler = null;
                continue;
            }

            var resolved = Frameworks.RouteTemplateResolver.Resolve(route);
            var handlerMethod = reader.GetMethodDefinition(handlerHandle);
            var declaringType = reader.GetTypeDefinition(handlerMethod.GetDeclaringType());
            var endpoint = new ApiEndpoint
            {
                Path = resolved.Path ?? route,
                Route = route,
                FilePath = relativePath,
                FileName = fileName,
                Namespace = reader.GetString(declaringType.Namespace),
                ClassName = reader.GetString(declaringType.Name),
                MethodName = reader.GetString(handlerMethod.Name),
                HttpMethod = verb,
                EndpointKind = "MinimalApi",
                RoutingKind = "MinimalApi",
                Framework = Framework,
                Confidence = "medium",
                RouteParameters = resolved.Parameters,
                Evidence = new AnalysisEvidence { Kind = AnalysisEvidenceKind.AssemblyIlDelegateTarget, Source = "assembly-il", Description = $"{callee.Name} registration with an ldftn handler in {fileName}." }
            };

            // The fluent conventions on the returned builder, until the value is dropped or stored.
            for (var next = index + 1; next < instructions.Count && next <= index + 8; next++)
            {
                var (_, nextOpCode, nextOperand) = instructions[next];
                if (nextOpCode == OpCodes.Pop || nextOpCode.Name?.StartsWith("stloc", StringComparison.Ordinal) == true)
                {
                    break;
                }

                if ((nextOpCode == OpCodes.Call || nextOpCode == OpCodes.Callvirt) && nextOperand is int conventionToken && CalleeName(reader, conventionToken) is { } convention)
                {
                    if (convention.Name == "RequireAuthorization" && !endpoint.AllowAnonymous)
                    {
                        endpoint.AuthorizationRequired = true;
                    }
                    else if (convention.Name == "AllowAnonymous")
                    {
                        endpoint.AllowAnonymous = true;
                        endpoint.AuthorizationRequired = false;
                    }
                    else if (convention.Name == "DisableAntiforgery")
                    {
                        endpoint.AntiForgeryRequired = false;
                    }
                }
            }

            ApplyAuthorization(endpoint, Attributes(reader, handlerMethod.GetCustomAttributes()).ToList(), keepExisting: true);
            Add(result, endpoint, "HttpMinimalApi", AssemblyCallGraphAnalyzer.MethodId(reader, handlerHandle, assemblyPath, knownMethods), assemblyPath, MetadataTokens.GetToken(handlerHandle), reader);
            route = null;
            handler = null;
        }
    }

    /// <summary>One conventional template with the defaults its registration fixes (issue #143's M16).</summary>
    internal sealed record IlConventionalTemplate(string Template, Dictionary<string, string> Defaults, int SourceFile = -1)
    {
        /// <summary>Whether two registrations are one: the same template with the same defaults (two areas often share a pattern).</summary>
        public bool SameRegistration(IlConventionalTemplate other) =>
            Template.Equals(other.Template, StringComparison.Ordinal) &&
            Defaults.Count == other.Defaults.Count &&
            Defaults.All(pair => other.Defaults.TryGetValue(pair.Key, out var value) && value.Equals(pair.Value, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     The conventional registrations of one assembly, with the defaults an anonymous object
    ///     fixes (<c>defaults: new &#123; controller = "Blog" &#125;</c>): the property names of
    ///     the anonymous type the <c>newobj</c> before the <c>Map*</c> call constructs, paired
    ///     positionally with the string arguments loaded after the template.
    /// </summary>
    internal static List<IlConventionalTemplate> ConventionalTemplatesWithDefaults(PEReader peReader, UnreadableMethodBodies unreadableBodies)
    {
        var reader = peReader.GetMetadataReader();
        var templates = new List<IlConventionalTemplate>();
        foreach (var methodHandle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(methodHandle);
            MethodBodyBlock? body;
            try
            {
                body = IlMethodBody.Read(peReader, method);
                if (body is null)
                {
                    continue;
                }
            }
            catch (BadImageFormatException ex)
            {
                unreadableBodies.Record(peReader, methodHandle, ex);
                continue;
            }

            var strings = new List<string>();
            var defaultProperties = new List<string>();
            foreach (var (_, opCode, operand) in AssemblyCallGraphAnalyzer.Decode(body.GetILReader()))
            {
                if (opCode == OpCodes.Ldstr && operand is int stringToken)
                {
                    strings.Add(reader.GetUserString(MetadataTokens.UserStringHandle(stringToken)));
                    continue;
                }

                if (opCode == OpCodes.Newobj && operand is int ctorToken &&
                    AnonymousPropertyNames(reader, MetadataTokens.EntityHandle(ctorToken)) is { Count: > 0 } names)
                {
                    defaultProperties = names;
                    continue;
                }

                if (opCode != OpCodes.Call && opCode != OpCodes.Callvirt || operand is not int callToken)
                {
                    continue;
                }

                var name = CalleeName(reader, callToken)?.Name;
                var template = name switch
                {
                    "MapControllerRoute" or "MapRoute" => strings.Count >= 2 ? strings[1] : strings.LastOrDefault(),
                    "MapAreaControllerRoute" => strings.Count >= 3 ? strings[2] : strings.LastOrDefault(),
                    "MapDefaultControllerRoute" => "{controller=Home}/{action=Index}/{id?}",
                    _ => null
                };
                if (template is not null)
                {

                    var values = name == "MapAreaControllerRoute" && strings.Count >= 3 ? strings.Skip(3) : strings.Count >= 2 ? strings.Skip(2) : Enumerable.Empty<string>();
                    var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (property, value) in defaultProperties.Zip(values))
                    {
                        defaults[property] = value;
                    }

                    // MapAreaControllerRoute(name, areaName, pattern, ...) records its area name
                    // as a default, which pins the pattern to the controllers of that area.
                    if (name == "MapAreaControllerRoute" && strings.Count >= 3)
                    {
                        defaults["area"] = strings[1];
                    }

                    var registration = new IlConventionalTemplate(template, defaults);
                    if (!templates.Any(existing => existing.SameRegistration(registration)))
                    {
                        templates.Add(registration);
                    }
                }

                strings.Clear();
                defaultProperties.Clear();
            }
        }

        return templates;
    }

    /// <summary>
    ///     The property names of the anonymous type a constructor token belongs to, in
    ///     constructor order. An anonymous type is declared by the assembly that uses it, so the
    ///     constructor is a same-module definition, or a member of a generic instance (a
    ///     TypeSpec) whose open type is one.
    /// </summary>
    private static List<string>? AnonymousPropertyNames(MetadataReader reader, EntityHandle constructor)
    {
        try
        {
            var parent = constructor.Kind switch
            {
                HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)constructor).Parent,
                HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
                _ => default
            };
            if (!parent.IsNil && parent.Kind == HandleKind.TypeSpecification)
            {
                var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
                if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                {
                    return null;
                }

                blob.ReadSignatureTypeCode();
                parent = blob.ReadTypeHandle();
            }

            if (parent.IsNil || parent.Kind != HandleKind.TypeDefinition)
            {
                return null;
            }

            var type = reader.GetTypeDefinition((TypeDefinitionHandle)parent);
            var name = reader.GetString(type.Name);
            if (!name.StartsWith("<>", StringComparison.Ordinal) || !name.Contains("AnonymousType", StringComparison.Ordinal))
            {
                return null;
            }

            return [.. type.GetProperties().Select(property => reader.GetString(reader.GetPropertyDefinition(property).Name))];
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Whether any assembly of the set is a host: an executable with an entry point. A host
    ///     that maps no conventional route means none exists for the application (issue #142's
    ///     M13): the <c>{controller}/{action}</c> fallback must not invent one.
    /// </summary>
    private static bool AnyHostAssembly(IEnumerable<PEReader> readers) =>
        readers.Any(peReader => peReader.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress is > 0);

    internal sealed class UnreadableMethodBodies
    {
        private readonly HashSet<(PEReader Reader, MethodDefinitionHandle Method)> recorded = [];
        private readonly List<(PEReader Reader, string MethodName, string Message)> bodies = [];

        public void Record(PEReader peReader, MethodDefinitionHandle method, BadImageFormatException exception)
        {
            if (recorded.Add((peReader, method)))
            {
                bodies.Add((peReader, AssemblyCallGraphAnalyzer.DiagnosticMethodName(peReader.GetMetadataReader(), method), exception.Message));
            }
        }

        public IEnumerable<string> Describe(IReadOnlyList<PEReader> readers, IReadOnlyList<string> relativePaths)
        {
            foreach (var (peReader, methodName, message) in bodies)
            {
                var file = Enumerable.Range(0, readers.Count).First(index => ReferenceEquals(readers[index], peReader));
                yield return $"Could not read the IL body of {methodName} in {relativePaths[file]} for endpoints: {message}";
            }
        }
    }

    /// <summary>
    ///     Everything the controller pass of one scan shares: the conventional registrations of
    ///     the whole set (with their defaults), whether a host assembly is present, and a
    ///     name-keyed index of every type the set defines, so a base type of one assembly is
    ///     followed into the file that declares it (issue #142's M2).
    /// </summary>
    private sealed class IlScanContext
    {
        public required List<IlConventionalTemplate> Templates { get; init; }
        public required bool HostPresent { get; init; }

        /// <summary>Whether any type of the set declares an area, which makes the area a required route value of every action.</summary>
        public required bool AreaIsRequiredValue { get; init; }
        public required Dictionary<string, (int File, TypeDefinitionHandle Type)> TypesByName { get; init; }
        public required IReadOnlyList<PEReader> PeReaders { get; init; }
        public required IReadOnlyList<MetadataReader> Readers { get; init; }
        public required IReadOnlyList<string> AssemblyPaths { get; init; }
        public required IReadOnlyList<string> RelativePaths { get; init; }
        public required IReadOnlyList<string> FileNames { get; init; }

        /// <summary>Forward reference edges of the scanned set: assembly index → the assemblies it references, by simple name.</summary>
        public required Dictionary<int, HashSet<int>> ReferencedFiles { get; init; }
        public required UnreadableMethodBodies UnreadableBodies { get; init; }

        private readonly Dictionary<int, HashSet<int>> reachByFile = new();

        /// <summary>The assemblies one assembly of the set loads, itself included, over the reference edges.</summary>
        public HashSet<int> ReachOf(int file)
        {
            if (reachByFile.TryGetValue(file, out var cached))
            {
                return cached;
            }

            var reach = new HashSet<int> { file };
            var queue = new Queue<int>(reach);
            while (queue.Count > 0)
            {
                foreach (var target in ReferencedFiles.GetValueOrDefault(queue.Dequeue()) ?? [])
                {
                    if (reach.Add(target))
                    {
                        queue.Enqueue(target);
                    }
                }
            }

            reachByFile[file] = reach;
            return reach;
        }

        /// <summary>
        ///     The registrations that reach one assembly's controllers: those the assembly made
        ///     itself, those of every assembly that loads it, and those of every assembly it
        ///     loads (a package whose extension method registers the app's routes), never a
        ///     sibling app's (issue #173). A registration without a source (the no-host
        ///     fallback) reaches every assembly as before.
        /// </summary>
        public List<IlConventionalTemplate> TemplatesFor(int file) =>
            Templates.Where(template => template.SourceFile < 0 || ReachOf(template.SourceFile).Contains(file) || ReachOf(file).Contains(template.SourceFile)).ToList();
    }

    private static string TypeKey(string namespaceName, string name) =>
        namespaceName.Length == 0 ? name : $"{namespaceName}.{name}";

    /// <summary>Nesting and inheritance levels the controller pass follows; inspected metadata is untrusted and may form a cycle.</summary>
    private const int MaxChainDepth = 64;

    /// <summary>
    ///     A type definition's cross-assembly key: the namespace of its outermost declaring type,
    ///     then the declaring chain joined by <c>/</c>. The walk stops at a cycle or after
    ///     <see cref="MaxChainDepth" /> levels, because a NestedClass cycle in untrusted metadata
    ///     would otherwise never end.
    /// </summary>
    private static string FullTypeName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        var name = reader.GetString(type.Name);
        var outermost = type;
        var seen = new HashSet<TypeDefinitionHandle> { handle };
        for (var scope = type.GetDeclaringType(); !scope.IsNil && seen.Count < MaxChainDepth && seen.Add(scope); scope = outermost.GetDeclaringType())
        {
            outermost = reader.GetTypeDefinition(scope);
            name = $"{reader.GetString(outermost.Name)}/{name}";
        }

        return TypeKey(reader.GetString(outermost.Namespace), name);
    }

    /// <summary>A type reference's key in the form <see cref="FullTypeName" /> gives, following a nested reference's resolution scope.</summary>
    private static string TypeReferenceName(MetadataReader reader, TypeReferenceHandle handle)
    {
        var reference = reader.GetTypeReference(handle);
        var name = reader.GetString(reference.Name);
        for (var depth = 0; reference.ResolutionScope.Kind == HandleKind.TypeReference && depth < MaxChainDepth; depth++)
        {
            reference = reader.GetTypeReference((TypeReferenceHandle)reference.ResolutionScope);
            name = $"{reader.GetString(reference.Name)}/{name}";
        }

        return TypeKey(reader.GetString(reference.Namespace), name);
    }

    /// <summary>The base type of a definition as a cross-assembly key, opening a generic instance to its definition's name.</summary>
    private static string? BaseTypeName(MetadataReader reader, EntityHandle baseType)
    {
        switch (baseType.Kind)
        {
            case HandleKind.TypeReference:
                return TypeReferenceName(reader, (TypeReferenceHandle)baseType);
            case HandleKind.TypeDefinition:
                return FullTypeName(reader, (TypeDefinitionHandle)baseType);
            case HandleKind.TypeSpecification:
                try
                {
                    var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)baseType).Signature);
                    if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                    {
                        return null;
                    }

                    blob.ReadSignatureTypeCode();
                    var open = blob.ReadTypeHandle();
                    return open.Kind switch
                    {
                        HandleKind.TypeReference => TypeReferenceName(reader, (TypeReferenceHandle)open),
                        HandleKind.TypeDefinition => FullTypeName(reader, (TypeDefinitionHandle)open),
                        _ => null
                    };
                }
                catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException)
                {
                    return null;
                }
            default:
                return null;
        }
    }

    /// <summary>One type of the chain that leads to a controller: its own metadata reader and place in the scan.</summary>
    /// <param name="GenericArguments">
    ///     The type arguments that close this link as the controller derives from it
    ///     (<c>Int32</c> for <c>GenOne&lt;T&gt;</c> under <c>Gen1Controller : GenOne&lt;int&gt;</c>),
    ///     empty for the controller itself and for a non-generic base.
    /// </param>
    private sealed record IlChainType(int File, TypeDefinitionHandle Handle, string MetadataName, string Name, string Namespace, List<DecodedAttribute> Attributes, MetadataReader Reader, ImmutableArray<string> GenericArguments);

    private static List<IlChainType> ControllerChain(IlScanContext scan, int file, TypeDefinitionHandle handle)
    {
        var chain = new List<IlChainType>();
        var currentFile = file;
        var currentHandle = handle;
        var arguments = ImmutableArray<string>.Empty;
        for (var depth = 0; depth < MaxChainDepth; depth++)
        {
            var reader = scan.Readers[currentFile];
            var type = reader.GetTypeDefinition(currentHandle);
            var name = reader.GetString(type.Name);
            var metadataName = name;
            chain.Add(new IlChainType(currentFile, currentHandle, metadataName, name, reader.GetString(type.Namespace), Attributes(reader, type.GetCustomAttributes()).ToList(), reader, arguments));
            if (name is "ControllerBase" or "Controller" && chain[^1].Namespace == "Microsoft.AspNetCore.Mvc" || chain[^1].Namespace == "System" && name == "Object")
            {
                break;
            }

            var baseName = BaseTypeName(reader, type.BaseType);
            if (baseName is null || !scan.TypesByName.TryGetValue(baseName, out var next))
            {
                break;
            }

            arguments = BaseTypeArguments(reader, type.BaseType, arguments);
            currentFile = next.File;
            currentHandle = next.Type;
        }

        return chain;
    }

    /// <summary>Most type arguments a base type instance is read with; inspected metadata is untrusted.</summary>
    private const int MaxGenericArguments = 64;

    /// <summary>
    ///     The type arguments of a generic base type instance, rendered as overload keys render
    ///     types, with the deriving link's own type parameters replaced by
    ///     <paramref name="context" />, so every link's arguments are those the controller
    ///     closes it with.
    /// </summary>
    private static ImmutableArray<string> BaseTypeArguments(MetadataReader reader, EntityHandle baseType, ImmutableArray<string> context)
    {
        if (baseType.Kind != HandleKind.TypeSpecification)
        {
            return ImmutableArray<string>.Empty;
        }

        try
        {
            var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)baseType).Signature);
            if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
            {
                return ImmutableArray<string>.Empty;
            }

            blob.ReadSignatureTypeCode();
            blob.ReadTypeHandle();
            var count = blob.ReadCompressedInteger();
            if (count > MaxGenericArguments)
            {
                return ImmutableArray<string>.Empty;
            }

            var decoder = new SignatureDecoder<string, IReadOnlyList<string>?>(TypeNameProvider.Qualified, reader, context);
            var builder = ImmutableArray.CreateBuilder<string>(count);
            for (var index = 0; index < count; index++)
            {
                builder.Add(decoder.DecodeType(ref blob));
            }

            return builder.MoveToImmutable();
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException)
        {
            return ImmutableArray<string>.Empty;
        }
    }

    /// <summary>Whether a type, or any base of it that the scan can see, carries the attribute.</summary>
    private static bool ChainCarries(IlScanContext scan, int file, TypeDefinitionHandle handle, string attributeName)
    {
        for (var (type, depth) = (handle, 0); depth < MaxChainDepth; depth++)
        {
            var reader = scan.Readers[file];
            var definition = reader.GetTypeDefinition(type);
            if (Attributes(reader, definition.GetCustomAttributes()).Any(attribute => attribute.Name == attributeName))
            {
                return true;
            }

            var baseName = BaseTypeName(reader, definition.BaseType);
            if (baseName is null || !scan.TypesByName.TryGetValue(baseName, out var next))
            {
                return false;
            }

            file = next.File;
            type = next.Type;
        }

        return false;
    }

    /// <summary>Whether the chain of a type ends at ControllerBase/Controller of ASP.NET Core MVC anywhere in the scan.</summary>
    private static bool DerivesFromControllerBase(IlScanContext scan, int file, TypeDefinitionHandle handle)
    {
        for (var depth = 0; depth < MaxChainDepth; depth++)
        {
            var reader = scan.Readers[file];
            var definition = reader.GetTypeDefinition(handle);
            var baseName = BaseTypeName(reader, definition.BaseType);
            if (baseName is null)
            {
                return false;
            }

            if (baseName is "Microsoft.AspNetCore.Mvc.ControllerBase" or "Microsoft.AspNetCore.Mvc.Controller" or "System.Web.Mvc.Controller" or "System.Web.Http.ApiController")
            {
                return baseName is "Microsoft.AspNetCore.Mvc.ControllerBase" or "Microsoft.AspNetCore.Mvc.Controller";
            }

            if (!scan.TypesByName.TryGetValue(baseName, out var next))
            {
                return false;
            }

            file = next.File;
            handle = next.Type;
        }

        return false;
    }
    /// <summary>One action of an IL controller: the most-derived method of its slot, with the chain's attributes.</summary>
    private sealed record IlAction(IlChainType Declaring, MethodDefinitionHandle Handle, string MethodName, List<DecodedAttribute> ChainAttributes, List<DecodedAttribute> RoutingAttributes, string ActionName, List<(string Verb, string? Template)> Templates, List<string> ConventionalVerbs);

    /// <summary>One method of an action's override chain: the chain link that declares it and its handle.</summary>
    private readonly record struct IlChainMethod(IlChainType Link, MethodDefinitionHandle Handle)
    {
        public MethodDefinition Definition => Link.Reader.GetMethodDefinition(Handle);
    }

    /// <summary>
    ///     An overload identity a derived type's override can be matched by: the method name
    ///     plus its parameter types' full names, nested types through their declaring chain
    ///     (<c>Rv.A/Dto</c>), and the link's type parameters replaced by the arguments the
    ///     controller closes it with, so <c>Find(T)</c> of <c>GenOne&lt;T&gt;</c> reads
    ///     <c>Find(Int32)</c> under <c>Gen1Controller : GenOne&lt;int&gt;</c>. Definitions and
    ///     references render alike, so overloads and their overrides compare across assemblies.
    /// </summary>
    private static string OverloadKey(IlChainType link, MethodDefinition method)
    {
        var parameterTypes = method.DecodeSignature(TypeNameProvider.Qualified, link.GenericArguments).ParameterTypes;
        return link.Reader.GetString(method.Name) + "(" + string.Join(",", parameterTypes) + ")";
    }

    /// <summary>Whether a method is virtual and overrides its base slot (not a `new` slot).</summary>
    private static bool OverridesBase(MethodDefinition method) =>
        (method.Attributes & MethodAttributes.Virtual) != 0 && (method.Attributes & MethodAttributes.NewSlot) == 0;

    /// <summary>
    ///     The override chain of a method declared by <c>chain[index]</c>, most derived first:
    ///     each step is the virtual member of the nearest deeper link with the same name and
    ///     overload key. A link that declares no such member is skipped, not the end of the
    ///     chain (<c>SkipController : MidBase : RootBase</c>, where only the root declares
    ///     <c>Run</c>), and the chain ends at a `new` slot, which overrides nothing (issue
    ///     #142's M10).
    /// </summary>
    private static List<IlChainMethod> OverrideChain(List<IlChainType> chain, int index, MethodDefinitionHandle handle, string methodName, string key)
    {
        var steps = new List<IlChainMethod> { new(chain[index], handle) };
        for (var deeper = index + 1; deeper < chain.Count && OverridesBase(steps[^1].Definition); deeper++)
        {
            var link = chain[deeper];
            foreach (var candidateHandle in link.Reader.GetTypeDefinition(link.Handle).GetMethods())
            {
                var candidate = link.Reader.GetMethodDefinition(candidateHandle);
                if ((candidate.Attributes & MethodAttributes.Virtual) != 0 && !candidate.Name.IsNil &&
                    link.Reader.GetString(candidate.Name) == methodName && OverloadKey(link, candidate).Equals(key, StringComparison.Ordinal))
                {
                    steps.Add(new IlChainMethod(link, candidateHandle));
                    break;
                }
            }
        }

        return steps;
    }

    /// <summary>
    ///     Every action an IL controller exposes, the way reflection's <c>GetMethods()</c> lists
    ///     them: the public instance non-generic methods of the controller and every base,
    ///     where an override replaces each member of its chain, even when the override is no
    ///     action itself (a <c>[NonAction]</c> override hides the base action too).
    /// </summary>
    private static List<IlAction> IlActionsOf(List<IlChainType> chain)
    {
        var actions = new List<IlAction>();
        var replaced = new HashSet<(int File, MethodDefinitionHandle Handle)>();
        for (var index = 0; index < chain.Count; index++)
        {
            var link = chain[index];
            var accessors = AccessorsOf(link);
            foreach (var methodHandle in link.Reader.GetTypeDefinition(link.Handle).GetMethods())
            {
                var method = link.Reader.GetMethodDefinition(methodHandle);
                if (accessors.Contains(methodHandle) || replaced.Contains((link.File, methodHandle)) || method.Name.IsNil)
                {
                    continue;
                }

                var methodName = link.Reader.GetString(method.Name);
                if (methodName is ".ctor" or ".cctor" ||
                    (method.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public ||
                    (method.Attributes & MethodAttributes.Static) != 0 ||
                    method.GetGenericParameters().Count > 0)
                {
                    continue;
                }

                var actionChain = OverrideChain(chain, index, methodHandle, methodName, OverloadKey(link, method));
                foreach (var step in actionChain.Skip(1))
                {
                    replaced.Add((step.Link.File, step.Handle));
                }

                if (IlActionOf(chain, actionChain, methodName) is { } action)
                {
                    actions.Add(action);
                }
            }
        }

        return actions;
    }

    /// <summary>A type's property and event accessors, which are never actions.</summary>
    private static HashSet<MethodDefinitionHandle> AccessorsOf(IlChainType link)
    {
        var typeDefinition = link.Reader.GetTypeDefinition(link.Handle);
        var accessors = new HashSet<MethodDefinitionHandle>();
        foreach (var propertyHandle in typeDefinition.GetProperties())
        {
            var access = link.Reader.GetPropertyDefinition(propertyHandle).GetAccessors();
            if (!access.Getter.IsNil) accessors.Add(access.Getter);
            if (!access.Setter.IsNil) accessors.Add(access.Setter);
        }

        foreach (var eventHandle in typeDefinition.GetEvents())
        {
            var access = link.Reader.GetEventDefinition(eventHandle).GetAccessors();
            if (!access.Adder.IsNil) accessors.Add(access.Adder);
            if (!access.Remover.IsNil) accessors.Add(access.Remover);
        }

        return accessors;
    }

    /// <summary>The action a public instance method is, or null when [NonAction], an object override or the IDisposable.Dispose implementation rules it out.</summary>
    private static IlAction? IlActionOf(List<IlChainType> chain, List<IlChainMethod> actionChain, string methodName)
    {
        var method = actionChain[0].Definition;
        var chainAttributes = actionChain.SelectMany(step => Attributes(step.Link.Reader, step.Definition.GetCustomAttributes())).ToList();
        if (chainAttributes.Any(attribute => attribute.Name == "NonActionAttribute"))
        {
            return null;
        }

        // An override of a System.Object member is never an action (issue #143's M15):
        // the controller chain declares none of ToString, Equals or GetHashCode.
        if (methodName is "ToString" or "Equals" or "GetHashCode" && (method.Attributes & MethodAttributes.Virtual) != 0)
        {
            return null;
        }

        // Only the IDisposable.Dispose implementation is skipped; a `new Dispose()` stays.
        var reader = actionChain[0].Link.Reader;
        if (methodName == "Dispose" && !method.GetParameters().Any(handle => reader.GetParameter(handle).SequenceNumber > 0) &&
            (method.Attributes & MethodAttributes.Virtual) != 0 && ImplementsIDisposable(chain[0]))
        {
            return null;
        }

        // ASP.NET reads route attributes from the action itself or from the root of its
        // override chain (GetBaseDefinition), never from a middle override: an override with
        // its own attribute replaces the base-most declaration's, and one without inherits
        // the base-most declaration's.
        var routing = RoutingAttributesOf(actionChain[0]);
        if (routing.Count == 0)
        {
            routing = RoutingAttributesOf(actionChain[^1]);
        }

        var actionName = chainAttributes.FirstOrDefault(attribute => attribute.Name == "ActionNameAttribute")?.FirstString ?? ActionNameOf(methodName);
        var templates = GroupRoutingAttributes(routing);
        return new IlAction(
            actionChain[0].Link,
            actionChain[0].Handle,
            methodName,
            chainAttributes,
            routing,
            actionName,
            templates,
            templates.Where(template => template.Template is null).Select(template => template.Verb).Distinct(StringComparer.Ordinal).ToList());
    }

    /// <summary>Whether any interface the type implements (through its own chain) is IDisposable.</summary>
    private static bool ImplementsIDisposable(IlChainType type)
    {
        foreach (var implementation in type.Reader.GetTypeDefinition(type.Handle).GetInterfaceImplementations())
        {
            var name = BaseTypeName(type.Reader, type.Reader.GetInterfaceImplementation(implementation).Interface);
            if (name is "System.IDisposable" or "System.Runtime.InteropServices.IDisposable")
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRoutingAttribute(DecodedAttribute attribute) =>
        attribute.Name == "RouteAttribute" || HttpAttributes.ContainsKey(attribute.Name) || attribute.Name == "AcceptVerbsAttribute";

    /// <summary>The routing attributes of one method of an action's chain.</summary>
    private static List<DecodedAttribute> RoutingAttributesOf(IlChainMethod step) =>
        Attributes(step.Link.Reader, step.Definition.GetCustomAttributes()).Where(IsRoutingAttribute).ToList();

    /// <summary>Strips the Async suffix the way the source pass names actions.</summary>
    private static string ActionNameOf(string methodName) =>
        methodName.EndsWith("Async", StringComparison.Ordinal) && methodName.Length > 5 ? methodName[..^5] : methodName;

    /// <summary>
    ///     The selector grouping of the source pass, on decoded attributes: a bare templateless
    ///     verb constrains a templated Route and is absorbed by it; beside a templated verb, or
    ///     an AcceptVerbs without a Route, each templateless verb is its own selector.
    /// </summary>
    private static List<(string Verb, string? Template)> GroupRoutingAttributes(List<DecodedAttribute> routing)
    {
        List<(string Verb, string? Template, string Kind)> entries = routing.Select(attribute =>
        {
            if (HttpAttributes.TryGetValue(attribute.Name, out var verb))
            {
                return (verb, attribute.FirstString, "verb");
            }

            if (attribute.Name == "AcceptVerbsAttribute")
            {
                var verbs = (attribute.Fixed?.OfType<string>().SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) ?? [])
                    .Select(value => value.ToUpperInvariant())
                    .ToList();
                return (string.Join("|", verbs), attribute.Named.GetValueOrDefault("Route"), "verbs");
            }

            return ("ANY", attribute.FirstString, "route");
        }).ToList();
        var hasTemplatedRoute = entries.Any(entry => entry.Kind == "route" && entry.Template is not null);
        var constraining = entries.Where(entry => entry.Template is null && entry.Kind is "verb" or "verbs").SelectMany(entry => entry.Verb.Split('|')).Distinct(StringComparer.Ordinal).ToList();
        var templates = new List<(string Verb, string? Template)>();
        var emittedTemplateless = false;
        foreach (var entry in entries)
        {
            if (entry.Template is null)
            {
                if (!hasTemplatedRoute && !emittedTemplateless)
                {
                    emittedTemplateless = true;
                    foreach (var verb in constraining.DefaultIfEmpty("ANY"))
                    {
                        templates.Add((verb, (string?)null));
                    }
                }

                continue;
            }

            List<string> verbs;
            if (entry.Kind == "verb")
            {
                verbs = [entry.Verb];
            }
            else if (entry.Kind == "verbs")
            {
                verbs = [.. entry.Verb.Split('|')];
            }
            else
            {
                verbs = constraining.Count == 0 ? ["ANY"] : [.. constraining];
            }

            foreach (var verb in verbs)
            {
                templates.Add((verb, entry.Template));
            }
        }

        return templates;
    }

    /// <summary>
    ///     One IL controller's endpoints, on the model the source pass builds: the class route
    ///     from the nearest chain type that declares one, the area and authorization from the
    ///     chain, the per-action routing decision, and the conventional patterns of the whole
    ///     scan (issue #142's M2, M11, M12, M13, M14, M16).
    /// </summary>
    private static void AnalyzeIlController(IlScanContext scan, int file, TypeDefinitionHandle handle, IReadOnlyList<Method>? knownMethods, Result result)
    {
        var reader = scan.Readers[file];
        var type = reader.GetTypeDefinition(handle);
        var typeName = reader.GetString(type.Name);
        var controllerName = typeName.EndsWith("Controller", StringComparison.Ordinal) ? typeName[..^"Controller".Length] : typeName;
        var chain = ControllerChain(scan, file, handle);
        var chainAttributes = chain.SelectMany(link => link.Attributes).ToList();
        var classRoutes = chain
            .Select(link => link.Attributes.Where(attribute => attribute.Name == "RouteAttribute" && attribute.FirstString is not null).Select(attribute => attribute.FirstString!).ToList())
            .FirstOrDefault(routes => routes.Count > 0) ?? [];
        var area = chainAttributes.FirstOrDefault(attribute => attribute.Name == "AreaAttribute")?.FirstString;
        var apiController = chainAttributes.Any(attribute => attribute.Name == "ApiControllerAttribute");
        var templates = scan.Templates.Count > 0 ? scan.TemplatesFor(file) : scan.HostPresent
            ? []
            : [new IlConventionalTemplate("{controller}/{action}", [])];

        foreach (var action in IlActionsOf(chain))
        {
            var hasTemplate = action.Templates.Any(template => template.Template is not null);
            if (classRoutes.Count > 0 || hasTemplate)
            {
                foreach (var group in action.Templates.Where(template => template.Template is not null).GroupBy(template => template.Template))
                {
                    var template = group.Key!;
                    var verbs = group.Select(entry => entry.Verb).Distinct(StringComparer.Ordinal).ToList();
                    var prefixes = template.StartsWith("/", StringComparison.Ordinal) || template.StartsWith("~/", StringComparison.Ordinal)
                        ? [string.Empty]
                        : classRoutes.Count > 0 ? classRoutes : [string.Empty];
                    foreach (var prefix in prefixes)
                    {
                        foreach (var verb in verbs)
                        {
                            AddControllerEndpoint(scan, result, file, handle, chainAttributes, area, action, verb, prefix, template, null, null, knownMethods);
                        }
                    }
                }

                var templatelessVerbs = action.Templates.Where(template => template.Template is null).Select(template => template.Verb).Distinct(StringComparer.Ordinal).ToList();
                if (action.RoutingAttributes.Count == 0)
                {
                    templatelessVerbs = ["ANY"];
                }

                foreach (var verb in templatelessVerbs)
                {
                    foreach (var prefix in classRoutes)
                    {
                        AddControllerEndpoint(scan, result, file, handle, chainAttributes, area, action, verb, prefix, string.Empty, null, null, knownMethods);
                    }
                }

                continue;
            }

            if (apiController)
            {
                continue;
            }

            foreach (var template in templates)
            {
                if (!Frameworks.RouteTemplateResolver.ConventionalRouteAccepts(template.Template, template.Defaults, controllerName, action.ActionName, area, scan.AreaIsRequiredValue))
                {
                    continue;
                }

                var resolved = Frameworks.RouteTemplateResolver.ExpandConventional(template.Template, controllerName, action.ActionName, area);
                if (resolved?.Path is null)
                {
                    continue;
                }

                foreach (var verb in action.ConventionalVerbs.DefaultIfEmpty("ANY"))
                {
                    AddControllerEndpoint(scan, result, file, handle, chainAttributes, area, action, verb, null, null, resolved, template.Template, knownMethods);
                }
            }
        }
    }

    private static void AddControllerEndpoint(IlScanContext scan, Result result, int controllerFile, TypeDefinitionHandle controllerHandle, List<DecodedAttribute> controllerAttributes, string? area, IlAction action, string verb, string? classRoute, string? template, Frameworks.ResolvedRouteTemplate? conventional, string? conventionalPattern, IReadOnlyList<Method>? knownMethods)
    {
        var declaringFile = action.Declaring.File;
        var declaringReader = scan.Readers[declaringFile];
        var declaringPath = scan.AssemblyPaths[declaringFile];
        var controllerReader = scan.Readers[controllerFile];
        var controllerType = controllerReader.GetTypeDefinition(controllerHandle);
        var combined = conventional is null ? Frameworks.RouteTemplateResolver.Combine(classRoute, template) : conventionalPattern;
        var controllerTypeName = controllerReader.GetString(controllerType.Name);
        var tokens = new Frameworks.RouteTokenValues
        {
            Controller = controllerTypeName.EndsWith("Controller", StringComparison.Ordinal) ? controllerTypeName[..^"Controller".Length] : controllerTypeName,
            Action = action.ActionName,
            Area = area
        };
        // One path form for both routing kinds: the conventional expansion re-resolves through
        // the shared parser, so a conventional path carries bare parameter names like an
        // attribute path does while RouteParameters keeps the constraints.
        var resolved = conventional is null
            ? Frameworks.RouteTemplateResolver.Resolve(combined, tokens)
            : Frameworks.RouteTemplateResolver.Resolve(conventional.NormalizedTemplate);
        var methodId = AssemblyCallGraphAnalyzer.MethodId(declaringReader, action.Handle, declaringPath, knownMethods);
        var endpoint = new ApiEndpoint
        {
            Path = resolved.Path ?? combined,
            Route = combined,
            FilePath = scan.RelativePaths[controllerFile],
            FileName = scan.FileNames[controllerFile],
            Namespace = controllerReader.GetString(controllerType.Namespace),
            ClassName = controllerReader.GetString(controllerType.Name),
            DeclaringType = action.Declaring.MetadataName,
            MethodName = action.MethodName,
            HttpMethod = verb,
            EndpointKind = "Controller",
            RoutingKind = conventional is null ? "Attribute" : "Conventional",
            Framework = Framework,
            Confidence = "medium",
            RouteParameters = resolved.Parameters,
            Evidence = new AnalysisEvidence { Kind = AnalysisEvidenceKind.AssemblyIlDirect, Source = "assembly-il", Description = $"Controller action declared by {action.Declaring.MetadataName} in {scan.FileNames[declaringFile]}." }
        };
        ApplyAuthorization(endpoint, [.. action.ChainAttributes, .. controllerAttributes], anonymousKeepsAuthorization: true);
        Add(result, endpoint, "HttpController", methodId, declaringPath, MetadataTokens.GetToken(action.Handle), declaringReader, scan.AssemblyPaths[controllerFile]);
    }

    /// <summary>
    ///     Razor Pages compiled into the assembly: <c>[assembly: RazorCompiledItem(type,
    ///     "mvc.1.0.razor-page", "/Pages/X.cshtml")]</c> (route from the identifier plus the page
    ///     type's <c>RouteTemplate</c> metadata) and ASP.NET Core 2.x
    ///     <c>[assembly: RazorPage(path, type, routeTemplate)]</c>. The page type's <c>Model</c>
    ///     property names the PageModel, whose <c>On{Verb}[Handler][Async]</c> methods are the
    ///     endpoints; authorization comes from the page and PageModel attributes. Views
    ///     (<c>mvc.1.0.view</c>) are not endpoints.
    /// </summary>
    private static void AnalyzeCompiledRazorPages(MetadataReader reader, string assemblyPath, string fileName, string relativePath, IReadOnlyList<Method>? knownMethods, Result result)
    {
        if (!reader.IsAssembly)
        {
            return;
        }

        foreach (var attribute in Attributes(reader, reader.GetAssemblyDefinition().GetCustomAttributes()))
        {
            string? typeName, identifier, routeTemplate = null;
            switch (attribute.Name)
            {
                case "RazorCompiledItemAttribute" when attribute.Fixed is [string type, "mvc.1.0.razor-page", string id]:
                    (typeName, identifier) = (type, id);
                    break;
                case "RazorPageAttribute" when attribute.Fixed is [string path, string type, var template]:
                    (typeName, identifier, routeTemplate) = (type, path, template as string);
                    break;
                default:
                    continue;
            }

            var pageType = FindType(reader, typeName.Split(',')[0].Trim());
            var pageAttributes = pageType is { } page ? Attributes(reader, reader.GetTypeDefinition(page).GetCustomAttributes()).ToList() : [];
            routeTemplate ??= pageAttributes.FirstOrDefault(candidate => candidate.Name == "RazorCompiledItemMetadataAttribute" && candidate.Fixed is ["RouteTemplate", string])?.Fixed![1] as string;
            var conventional = CompiledPageRoute(identifier);
            var route = string.IsNullOrEmpty(routeTemplate) ? conventional
                : routeTemplate.StartsWith('/') || routeTemplate.StartsWith("~/", StringComparison.Ordinal) ? "/" + routeTemplate.TrimStart('~', '/')
                : conventional.TrimEnd('/') + "/" + routeTemplate;
            var resolved = Frameworks.RouteTemplateResolver.Resolve(route);
            var pagePath = resolved.Path ?? route;

            var modelType = pageType is { } typed ? ModelType(reader, typed) : null;
            var modelAttributes = modelType is { } model ? Attributes(reader, reader.GetTypeDefinition(model).GetCustomAttributes()).ToList() : [];
            var handlers = new List<(string Verb, string? Handler, MethodDefinitionHandle? Method)>();
            if (modelType is { } modelHandle)
            {
                foreach (var methodHandle in reader.GetTypeDefinition(modelHandle).GetMethods())
                {
                    var method = reader.GetMethodDefinition(methodHandle);
                    var match = PageHandlerName.Match(reader.GetString(method.Name));
                    if (match.Success && (method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public)
                    {
                        var handlerName = match.Groups[2].Length > 0 ? match.Groups[2].Value : null;
                        handlers.Add((match.Groups[1].Value.ToUpperInvariant(), handlerName, methodHandle));
                    }
                }
            }

            if (handlers.Count == 0)
            {
                handlers.Add(("GET", null, null));
            }

            foreach (var (verb, handlerName, methodHandle) in handlers)
            {
                var path = handlerName is null ? pagePath : $"{pagePath}?handler={handlerName}";
                var method = methodHandle is { } handle ? reader.GetMethodDefinition(handle) : (MethodDefinition?)null;
                var declaring = method is { } definition ? reader.GetTypeDefinition(definition.GetDeclaringType()) : (TypeDefinition?)null;
                var endpoint = new ApiEndpoint
                {
                    Path = path,
                    Route = route,
                    FilePath = relativePath,
                    FileName = fileName,
                    Namespace = declaring is { } owner ? reader.GetString(owner.Namespace) : null,
                    ClassName = declaring is { } named ? reader.GetString(named.Name) : null,
                    MethodName = method is { } handlerMethod ? reader.GetString(handlerMethod.Name) : null,
                    HttpMethod = verb,
                    EndpointKind = "RazorPage",
                    RoutingKind = "Template",
                    Framework = Framework,
                    Confidence = "medium",
                    RouteParameters = resolved.Parameters,
                    Evidence = new AnalysisEvidence { Kind = AnalysisEvidenceKind.AssemblyIlDirect, Source = "assembly-il", Description = $"Compiled Razor Page {identifier} in {fileName}." }
                };
                ApplyAuthorization(endpoint, pageAttributes.Concat(modelAttributes).ToList());
                Add(result, endpoint, "HttpRazorPage", methodHandle is { } id ? AssemblyCallGraphAnalyzer.MethodId(reader, id, assemblyPath, knownMethods) : null, assemblyPath, methodHandle is { } token ? MetadataTokens.GetToken(token) : 0, reader);
            }
        }
    }

    private static readonly System.Text.RegularExpressions.Regex PageHandlerName = new(@"^On(Get|Post|Put|Delete|Patch|Head|Options)([A-Z]\w*?)?(Async)?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.NonBacktracking);

    /// <summary>A compiled page's conventional route: its path under <c>Pages</c> (or an area's), without the extension, <c>Index</c> naming its folder.</summary>
    private static string CompiledPageRoute(string identifier)
    {
        var segments = identifier.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (segments.Count >= 3 && segments[0].Equals("Areas", StringComparison.OrdinalIgnoreCase) && segments[2].Equals("Pages", StringComparison.OrdinalIgnoreCase))
        {
            segments.RemoveAt(2);
            segments.RemoveAt(0);
        }
        else if (segments.Count > 0 && segments[0].Equals("Pages", StringComparison.OrdinalIgnoreCase))
        {
            segments.RemoveAt(0);
        }

        if (segments.Count > 0)
        {
            segments[^1] = Path.GetFileNameWithoutExtension(segments[^1]);
            if (segments[^1].Equals("Index", StringComparison.OrdinalIgnoreCase))
            {
                segments.RemoveAt(segments.Count - 1);
            }
        }

        return "/" + string.Join('/', segments);
    }

    private static TypeDefinitionHandle? FindType(MetadataReader reader, string fullName)
    {
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            var name = reader.GetString(type.Name);
            var space = reader.GetString(type.Namespace);
            if ((space.Length == 0 ? name : $"{space}.{name}") == fullName)
            {
                return handle;
            }
        }

        return null;
    }

    /// <summary>The PageModel a compiled page exposes through its <c>Model</c> property, when this assembly declares it.</summary>
    private static TypeDefinitionHandle? ModelType(MetadataReader reader, TypeDefinitionHandle page)
    {
        foreach (var propertyHandle in reader.GetTypeDefinition(page).GetProperties())
        {
            var property = reader.GetPropertyDefinition(propertyHandle);
            if (reader.GetString(property.Name) != "Model")
            {
                continue;
            }

            var blob = reader.GetBlobReader(property.Signature);
            blob.ReadSignatureHeader();
            blob.ReadCompressedInteger(); // parameter count
            var code = blob.ReadSignatureTypeCode();
            if (code is SignatureTypeCode.TypeHandle && blob.ReadTypeHandle() is { Kind: HandleKind.TypeDefinition } model)
            {
                return (TypeDefinitionHandle)model;
            }
        }

        return null;
    }

    private static void Add(Result result, ApiEndpoint endpoint, string kind, string? methodId, string assemblyPath, int token, MetadataReader reader, string? exposingAssemblyPath = null)
    {
        var operationId = $"op:{Framework}:{endpoint.FilePath}#{endpoint.HttpMethod}:{endpoint.Path}:{endpoint.MethodName}";
        // The rule of the source pass: one method that two conventional patterns expand alike
        // is one row, and a later method on the same verb and path takes its parameter list
        // into the id, since ASP.NET maps one endpoint per method.
        if (endpoint.RoutingKind == "Conventional" && !result.ConventionalRows.Add((operationId, methodId ?? string.Empty)))
        {
            return;
        }

        if (token != 0)
        {
            result.Inputs[endpoint] = ClassifyInputs(reader, MetadataTokens.MethodDefinitionHandle(token & 0xFFFFFF));
        }

        operationId = Frameworks.FrameworkIds.UniqueOperation(result.OperationIds, operationId, string.Empty, methodId);
        endpoint.OperationId = operationId;
        result.Endpoints.Add(endpoint);
        result.EntryPoints.Add(new EntryPoint
        {
            Id = $"ep:{operationId}",
            Kind = kind,
            MethodId = methodId,
            MethodName = endpoint.MethodName,
            ClassName = endpoint.ClassName,
            Namespace = endpoint.Namespace,
            FileName = endpoint.FileName,
            Path = endpoint.FilePath,
            HttpMethod = endpoint.HttpMethod,
            Route = endpoint.Path,
            AuthorizationRequired = endpoint.AuthorizationRequired,
            AuthorizationPolicies = endpoint.AuthorizationPolicies,
            Roles = endpoint.Roles,
            AllowAnonymous = endpoint.AllowAnonymous
        });
        if (methodId is not null)
        {
            result.Handlers.Add(new Handler(assemblyPath, token, methodId, endpoint.Path ?? string.Empty, exposingAssemblyPath ?? assemblyPath));
        }
    }

    private static void ApplyAuthorization(ApiEndpoint endpoint, List<DecodedAttribute> attributes, bool keepExisting = false, bool anonymousKeepsAuthorization = false)
    {
        if (attributes.Any(attribute => attribute.Name is "ValidateAntiForgeryTokenAttribute" or "AutoValidateAntiforgeryTokenAttribute" or "RequireAntiforgeryTokenAttribute"))
        {
            endpoint.AntiForgeryRequired = true;
        }

        if (attributes.Any(attribute => attribute.Name is "IgnoreAntiforgeryTokenAttribute"))
        {
            endpoint.AntiForgeryRequired = false;
        }

        foreach (var authorize in attributes.Where(attribute => attribute.Name == "AuthorizeAttribute"))
        {
            endpoint.AuthorizationRequired = true;
            if (authorize.FirstString is { } policy) Frameworks.ProviderHelpers.AddDistinct(endpoint.AuthorizationPolicies, policy);
            if (authorize.Named.GetValueOrDefault("Policy") is { } named) Frameworks.ProviderHelpers.AddDistinct(endpoint.AuthorizationPolicies, named);
            foreach (var role in (authorize.Named.GetValueOrDefault("Roles") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) Frameworks.ProviderHelpers.AddDistinct(endpoint.Roles, role);
            foreach (var scheme in (authorize.Named.GetValueOrDefault("AuthenticationSchemes") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) Frameworks.ProviderHelpers.AddDistinct(endpoint.AuthenticationSchemes, scheme);
        }

        // [AllowAnonymous] wins over every authorization attribute; their roles and policies stay
        // listed (the AllowAnonymousOverridesAuthorization finding reads them). A controller
        // chain that carries both reports both (issue #142's M6): the source pass keeps
        // [Authorize] on the endpoint beside [AllowAnonymous], matching the metadata ASP.NET
        // builds, so only that pass opts out of clearing the requirement here.
        if (attributes.Any(attribute => attribute.Name == "AllowAnonymousAttribute"))
        {
            endpoint.AllowAnonymous = true;
            if (!anonymousKeepsAuthorization)
            {
                endpoint.AuthorizationRequired = false;
            }
        }
    }

    /// <summary>
    ///     A handler's request data, classified by name as the source providers classify bound
    ///     types: its parameter names and, for a parameter of a type this assembly declares, its
    ///     public properties (one level), plus that type's name when a property is shaped like a
    ///     role or enablement flag.
    /// </summary>
    private static (List<string> Sensitive, string? MassAssignmentDto) ClassifyInputs(MetadataReader reader, MethodDefinitionHandle handle)
    {
        var sensitive = new List<string>();
        string? massAssignment = null;
        var method = reader.GetMethodDefinition(handle);
        var signature = method.DecodeSignature(TypeNameProvider.RowTokens, null);
        foreach (var parameterHandle in method.GetParameters())
        {
            var parameter = reader.GetParameter(parameterHandle);
            if (parameter.SequenceNumber == 0)
            {
                continue;
            }

            Classify(reader.GetString(parameter.Name));
            if (parameter.SequenceNumber - 1 < signature.ParameterTypes.Length && signature.ParameterTypes[parameter.SequenceNumber - 1] is { } type && type.StartsWith('#') &&
                int.TryParse(type.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var row))
            {
                var definition = reader.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(row));
                foreach (var propertyHandle in definition.GetProperties())
                {
                    var name = reader.GetString(reader.GetPropertyDefinition(propertyHandle).Name);
                    Classify(name);
                    if (massAssignment is null && Frameworks.SecurityAnalyzer.IsMassAssignmentMemberName(name))
                    {
                        massAssignment = reader.GetString(definition.Name);
                    }
                }
            }
        }

        return (sensitive, massAssignment);

        void Classify(string name)
        {
            foreach (var classification in Frameworks.DataClassifier.ClassifyName(name).Where(classification => !sensitive.Contains(classification, StringComparer.Ordinal)))
            {
                sensitive.Add(classification);
            }
        }
    }

    /// <summary>
    ///     Whether the assembly registers <c>AutoValidateAntiforgeryTokenAttribute</c> as a global
    ///     MVC filter: <c>Filters.Add&lt;AutoValidateAntiforgeryTokenAttribute&gt;()</c> (a generic
    ///     instantiation naming it) or <c>Filters.Add(new AutoValidateAntiforgeryTokenAttribute())</c>
    ///     (a <c>newobj</c> of it in a method body, never an attribute application).
    /// </summary>
    internal static bool RegistersGlobalAntiforgery(PEReader peReader, UnreadableMethodBodies unreadableBodies)
    {
        const string Filter = "Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute";
        var reader = peReader.GetMetadataReader();
        for (var row = 1; row <= reader.GetTableRowCount(TableIndex.MethodSpec); row++)
        {
            try
            {
                if (reader.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row)).DecodeSignature(TypeNameProvider.RowTokens, null).Contains(Filter))
                {
                    return true;
                }
            }
            catch (BadImageFormatException)
            {
                // Not decodable: not the filter registration.
            }
        }

        foreach (var methodHandle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(methodHandle);
            if (method.RelativeVirtualAddress == 0)
            {
                continue;
            }

            MethodBodyBlock? body;
            try
            {
                body = IlMethodBody.Read(peReader, method);
                if (body is null)
                {
                    continue;
                }
            }
            catch (BadImageFormatException ex)
            {
                unreadableBodies.Record(peReader, methodHandle, ex);
                continue;
            }

            foreach (var (_, opCode, operand) in AssemblyCallGraphAnalyzer.Decode(body.GetILReader()))
            {
                if (opCode == OpCodes.Newobj && operand is int token && MetadataTokens.EntityHandle(token) is { Kind: HandleKind.MemberReference } reference &&
                    reader.GetMemberReference((MemberReferenceHandle)reference).Parent is { Kind: HandleKind.TypeReference } parent &&
                    TypeNameProvider.RowTokens.GetTypeFromReference(reader, (TypeReferenceHandle)parent, 0) == Filter)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    ///     Type names for signatures, in one of two modes. <see cref="RowTokens" /> names this
    ///     assembly's definitions <c>#row</c> and references by namespace and name, and drops a
    ///     generic instance's arguments: the input classification and the global filter check
    ///     read it. <see cref="Qualified" /> names definitions and references alike through
    ///     their declaring chain (<c>Rv.A/Dto</c>, bounded like every chain walk here), keeps
    ///     generic arguments, and replaces a type parameter with the argument the generic
    ///     context supplies: overload keys read it.
    /// </summary>
    private sealed class TypeNameProvider : ISignatureTypeProvider<string, IReadOnlyList<string>?>
    {
        public static readonly TypeNameProvider RowTokens = new(qualified: false);
        public static readonly TypeNameProvider Qualified = new(qualified: true);

        private readonly bool _qualified;

        private TypeNameProvider(bool qualified) => _qualified = qualified;

        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) =>
            _qualified ? genericType + "<" + string.Join(",", typeArguments) + ">" : genericType;
        public string GetGenericMethodParameter(IReadOnlyList<string>? genericContext, int index) => "!!" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        public string GetGenericTypeParameter(IReadOnlyList<string>? genericContext, int index) =>
            _qualified && genericContext is not null && index < genericContext.Count ? genericContext[index] : "!" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetPinnedType(string elementType) => elementType;
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            _qualified ? FullTypeName(reader, handle) : "#" + MetadataTokens.GetRowNumber(handle).ToString(System.Globalization.CultureInfo.InvariantCulture);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            if (_qualified)
            {
                return TypeReferenceName(reader, handle);
            }

            var reference = reader.GetTypeReference(handle);
            var space = reader.GetString(reference.Namespace);
            return space.Length == 0 ? reader.GetString(reference.Name) : $"{space}.{reader.GetString(reference.Name)}";
        }

        public string GetTypeFromSpecification(MetadataReader reader, IReadOnlyList<string>? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    }

    private sealed record DecodedAttribute(string Name, string? FirstString, Dictionary<string, string?> Named, List<object?>? Fixed = null);

    private static IEnumerable<DecodedAttribute> Attributes(MetadataReader reader, CustomAttributeHandleCollection handles)
    {
        foreach (var handle in handles)
        {
            var attribute = reader.GetCustomAttribute(handle);
            var parent = attribute.Constructor.Kind switch
            {
                HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent,
                HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType(),
                _ => default
            };
            var name = parent.Kind switch
            {
                HandleKind.TypeReference => reader.GetString(reader.GetTypeReference((TypeReferenceHandle)parent).Name),
                HandleKind.TypeDefinition => reader.GetString(reader.GetTypeDefinition((TypeDefinitionHandle)parent).Name),
                _ => null
            };
            if (name is null)
            {
                continue;
            }

            string? first = null;
            List<object?>? fixedValues = null;
            var named = new Dictionary<string, string?>(StringComparer.Ordinal);
            try
            {
                var value = attribute.DecodeValue(StringTypeProvider.Instance);
                first = value.FixedArguments.Select(argument => argument.Value).OfType<string>().FirstOrDefault();
                fixedValues = [.. value.FixedArguments.Select(argument => argument.Value)];
                foreach (var argument in value.NamedArguments)
                {
                    if (argument.Name is { } argumentName) named[argumentName] = argument.Value as string;
                }
            }
            catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                // An enum or type argument from an assembly we cannot see: keep the name.
            }

            yield return new DecodedAttribute(name, first, named, fixedValues);
        }
    }

    private static (string Name, string Type)? CalleeName(MetadataReader reader, int token)
    {
        var handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind == HandleKind.MethodSpecification)
        {
            handle = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
        }

        return handle.Kind switch
        {
            HandleKind.MemberReference => (reader.GetString(reader.GetMemberReference((MemberReferenceHandle)handle).Name), TypeName(reader, reader.GetMemberReference((MemberReferenceHandle)handle).Parent)),
            HandleKind.MethodDefinition => (reader.GetString(reader.GetMethodDefinition((MethodDefinitionHandle)handle).Name), TypeName(reader, reader.GetMethodDefinition((MethodDefinitionHandle)handle).GetDeclaringType())),
            _ => null
        };
    }

    private static string TypeName(MetadataReader reader, EntityHandle handle) => handle.Kind switch
    {
        HandleKind.TypeReference => reader.GetString(reader.GetTypeReference((TypeReferenceHandle)handle).Name),
        HandleKind.TypeDefinition => reader.GetString(reader.GetTypeDefinition((TypeDefinitionHandle)handle).Name),
        _ => string.Empty
    };

    /// <summary>Decodes attribute arguments far enough to read strings; every other type is opaque.</summary>
    internal sealed class StringTypeProvider : ICustomAttributeTypeProvider<string>
    {
        public static readonly StringTypeProvider Instance = new();
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetSystemType() => "System.Type";
        public string GetSZArrayType(string elementType) => elementType + "[]";
        // Full names: a `System.Type` argument is told apart from an enum by its name.
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => Qualified(reader.GetString(reader.GetTypeDefinition(handle).Namespace), reader.GetString(reader.GetTypeDefinition(handle).Name));
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => Qualified(reader.GetString(reader.GetTypeReference(handle).Namespace), reader.GetString(reader.GetTypeReference(handle).Name));
        private static string Qualified(string space, string name) => space.Length == 0 ? name : $"{space}.{name}";
        public string GetTypeFromSerializedName(string name) => name;
        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;
        public bool IsSystemType(string type) => type == "System.Type";
    }
}
