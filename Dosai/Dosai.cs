using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Depscan.Assemblies;
using Depscan.CallGraphs;
using Depscan.DataFlow;
using Depscan.Frameworks;
using Depscan.Infrastructure;
using Depscan.Model;
using Depscan.Projects;
using Depscan.References;
using Depscan.Reports;
using Depscan.Source;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.VisualBasic;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;
using System.IO.Compression;
using System.Runtime.Loader;
using CompilationUnitSyntax = Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax;
using ExpressionSyntax = Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax;
using FieldDeclarationSyntax = Microsoft.CodeAnalysis.CSharp.Syntax.FieldDeclarationSyntax;
using IdentifierNameSyntax = Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax;
using InvocationExpressionSyntax = Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax;
using MemberAccessExpressionSyntax = Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax;
using ObjectCreationExpressionSyntax = Microsoft.CodeAnalysis.CSharp.Syntax.ObjectCreationExpressionSyntax;
using ConstructorInfo = Depscan.Model.ConstructorInfo;
using EventInfo = Depscan.Model.EventInfo;
using FieldInfo = Depscan.Model.FieldInfo;
using PropertyInfo = Depscan.Model.PropertyInfo;

namespace Depscan;

internal static partial class FSharpRegex
{
    [GeneratedRegex(@"^\s*module\s+([\w\.]+)", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    internal static partial Regex Module();

    [GeneratedRegex(@"^\s*type\s+(\w+)", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    internal static partial Regex Type();

    [GeneratedRegex(@"^\s*let\s+(rec\s+)?(\w+)", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    internal static partial Regex Function();

    [GeneratedRegex(@"^\s*member\s+(\w+|\.)\.(\w+)", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    internal static partial Regex Member();

    [GeneratedRegex(@"^\s*new\s*\(", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    internal static partial Regex Constructor();

    [GeneratedRegex(@"^\s*open\s+([\w\.]+)", RegexOptions.Multiline | RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    internal static partial Regex Open();

    [GeneratedRegex(@"(\w+)\s*\(", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    internal static partial Regex MethodCall();
}

/// <summary>
///     An enhanced AssemblyLoadContext that resolves dependencies from a list of specified
///     search paths. Inspected paths are searched before shared-framework paths, matching the
///     probing order callers expect for an application's own dependencies.
/// </summary>
/// <remarks>
///     Assemblies from the inspected paths are read into memory instead of being loaded from
///     their file path. <see cref="AssemblyLoadContext.LoadFromAssemblyPath" /> memory-maps the
///     file and keeps it open for the lifetime of the context, and unloading a collectible
///     context is asynchronous, so an analyzed assembly stayed locked well after inspection
///     finished. On Windows that made the analyzed build output undeletable for the rest of the
///     process - a caller could not scan its own output directory and then clean or replace it.
///     Shared-framework assemblies keep the mapped path: they are immutable, nobody deletes
///     them, and copying them per inspected assembly would read tens of megabytes each time.
///     One context is shared by every inspected file of a directory (issue #76) instead of one
///     per file: dependencies load once per directory rather than once per inspected assembly,
///     and on Windows each <see cref="AssemblyLoadContext.LoadFromStream(Stream)" /> pays an
///     AMSI scan, so the per-file contexts paid that scan again for every neighbour. The
///     caller releases a directory's context after its last file, before the async unload
///     window can overlap the next directory.
/// </remarks>
internal sealed class InspectionAssemblyLoadContext(
    IEnumerable<string> inspectedPaths,
    IEnumerable<string> sharedFrameworkPaths,
    Action<string>? referenceAssemblyRefused = null)
    : AssemblyLoadContext(isCollectible: true)
{
    private readonly List<string> _inspectedDirectories = inspectedPaths.Distinct().ToList();
    private readonly List<string> _sharedFrameworkDirectories = sharedFrameworkPaths.Distinct().ToList();

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // The reference name comes from the inspected assembly's metadata and joins the probed
        // directories as one segment; a name carrying separators would probe past the layout.
        var referenceName = assemblyName.Name;
        if (!PathSegments.IsSafeSegment(referenceName))
        {
            return null;
        }
        var fileName = referenceName + Constants.AssemblyExtension;
        return Probe(_inspectedDirectories, fileName, LoadWithoutLockingFile)
               ?? Probe(_sharedFrameworkDirectories, fileName, LoadFromAssemblyPath);
    }

    /// <summary>
    ///     Loads an inspected assembly by value so no handle outlives the read. A reference
    ///     assembly is refused here, with the runtime's own exception, and never reaches the
    ///     runtime loader: a failed load of one in a collectible context leaves a binding-cache
    ///     entry on the context's heap that outlives it and crashes the process
    ///     (<see cref="ReferenceAssemblyImage" />).
    /// </summary>
    internal Assembly LoadWithoutLockingFile(string assemblyPath)
    {
        // Inspected assemblies are tree content: the confined open keeps a swapped file out.
        using var stream = SafeFileRead.OpenRead(assemblyPath);
        if (ReferenceAssemblyImage.ReferenceAssemblyName(stream) is { } referenceAssembly)
        {
            referenceAssemblyRefused?.Invoke(assemblyPath);
            throw ReferenceAssemblyImage.Refusal(referenceAssembly, assemblyPath);
        }

        return LoadFromStream(stream);
    }

    private static Assembly? Probe(List<string> directories, string fileName, Func<string, Assembly> load)
    {
        foreach (var directory in directories)
        {
            var candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate))
            {
                return load(candidate);
            }
        }

        return null;
    }
}

/// <summary>
/// Dotnet Source and Assembly Inspector
/// </summary>
public static partial class Dosai
{
    #region Signature Helpers

    /// <summary>
    /// Generates a unique signature for an IMethodSymbol (Method or Constructor).
    /// Format: Namespace.ClassName.MethodName`Arity(ParamType1,ParamType2,...):ReturnType, where
    /// a generic method's name carries the metadata arity marker (<c>Run`1</c>) and a by-ref,
    /// out or in parameter's type carries the byref suffix (<c>int&amp;</c>) the IL signatures
    /// spell. For constructors, ReturnType is typically omitted or the class name.
    /// </summary>
    private static string GenerateMethodSignature(IMethodSymbol? methodSymbol)
    {
        if (methodSymbol is null)
            return string.Empty;

        var method = methodSymbol.ReducedFrom ?? methodSymbol.OriginalDefinition;
        var containingType = NormalizeSymbolName(method.ContainingType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty);
        // A generic method's id carries the arity marker (`Run`1`) so Run<T>(int) and
        // Run<T1,T2>(int) are two members (issue #164); Roslyn's MetadataName carries no
        // arity for methods. GraphIdNormalizer.SignatureKey strips the marker where the IL
        // ids, which spell no method arity, are matched against the source ones.
        var methodName = method.MethodKind switch
        {
            MethodKind.Constructor => ".ctor",
            _ when IsNestedFunction(method) => NestedFunctionName(method),
            _ => method.Arity > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{method.MetadataName}`{method.Arity}")
                : method.MetadataName
        };
        // Constructors and static constructors carry no return type, matching the IL passes'
        // ids (`Ns.T..ctor()`, `Ns.T..cctor()`); a `:void` suffix on the static one used to
        // give it two nodes (issue #130).
        var returnType = method.MethodKind is MethodKind.Constructor or MethodKind.StaticConstructor ? "" : NormalizeSymbolName(method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));

        // A ref, out, in or ref-readonly parameter spells the passing convention the IL
        // signature decoder writes (`int&`), so Run(int) and Run(ref int) are two members
        // instead of one id that reports the uncalled overload's calls and sinks (issue #164).
        var parameters = method.Parameters.Select(p => NormalizeSymbolName(p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
            + (p.RefKind is not RefKind.None ? "&" : string.Empty)).ToList();
        var paramString = string.Join(",", parameters);
        var signature = $"{containingType}.{methodName}({paramString})";
        if (!string.IsNullOrEmpty(returnType))
        {
            signature += $":{returnType}";
        }
        return signature;
    }

    /// <summary>
    ///     Signature for an IMethodSymbol in Dosai's stable format. Exposed for framework
    ///     providers so ServiceOperation.MethodId matches Methods[].SourceSignature exactly.
    ///     Uncached: the source pipeline renders through <see cref="SourceRenderCache" />, which
    ///     memoizes per symbol so one member costs one render and one string instance per run.
    /// </summary>
    internal static string FormatMethodSignature(IMethodSymbol methodSymbol) => GenerateMethodSignature(methodSymbol);

    /// <summary>
    ///     The constructors the compiler runs a member initializer in, as real method symbols
    ///     (issue #130): a static member resolves to the type's declared or implicitly declared
    ///     static constructor, an instance member to every declared instance constructor in
    ///     declaration order - or, when a reference type declares none, the implicitly declared
    ///     parameterless one; constructors that chain with <c>: this(...)</c> are left out, as
    ///     the constructor they chain to is the one that runs it. A struct's implicit parameterless constructor only zeroes fields
    ///     and never runs initializers, so a struct without a declared constructor has no owner
    ///     (C# itself requires one before a struct may have field initializers). A record's
    ///     copy constructor copies fields and does not run initializers, so it is excluded; the
    ///     primary constructor runs them and stays.
    /// </summary>
    internal static IReadOnlyList<IMethodSymbol> InitializerOwnerConstructors(ISymbol member)
    {
        var type = member.ContainingType;
        if (type is null)
        {
            return [];
        }

        if (member.IsStatic)
        {
            return type.StaticConstructors.ToArray();
        }

        // A constructor that chains with `: this(...)` runs no initializers: the constructor it
        // chains to does (every other constructor of a primary-constructor type chains). A
        // struct's chain to its implicit parameterless `this()` is the exception, the implicit
        // constructor being the one that runs the initializers there.
        var declared = type.InstanceConstructors.Where(constructor => !constructor.IsImplicitlyDeclared && !ChainsToAnotherConstructor(constructor, type.IsValueType && !type.InstanceConstructors.Any(other => !other.IsImplicitlyDeclared && other.Parameters.Length == 0))).ToArray();
        if (declared.Length > 0)
        {
            return declared;
        }

        return type.IsValueType ? [] : type.InstanceConstructors.Where(constructor => constructor.IsImplicitlyDeclared).ToArray();
    }

    /// <summary>
    ///     The part of a constructor that can hold its initializer: of a partial constructor, the
    ///     implementing one.
    /// </summary>
    private static IMethodSymbol InitializerPart(IMethodSymbol constructor) =>
        constructor.PartialImplementationPart ?? constructor;

    private static bool ChainsToAnotherConstructor(IMethodSymbol constructor, bool thisChainIsImplicit)
    {
        foreach (var reference in InitializerPart(constructor).DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax { Initializer: { } initializer }
                && initializer.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ThisConstructorInitializer)
                && !(thisChainIsImplicit && initializer.ArgumentList.Arguments.Count == 0))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>An anonymous function (lambda, anonymous method) or a local function: named after the member that declares it.</summary>
    internal static bool IsNestedFunction(IMethodSymbol method) => method.MethodKind is MethodKind.AnonymousFunction or MethodKind.LocalFunction;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<INamedTypeSymbol, System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyDictionary<(SyntaxTree Tree, Microsoft.CodeAnalysis.Text.TextSpan Span, bool Query), string>>> NestedFunctionNamesByType = new();

    /// <summary>
    ///     The name of an anonymous or local function, after the member that declares it, the way
    ///     the compiler names the methods it generates for them: <c>&lt;Run&gt;lambda2</c> is the
    ///     second anonymous function in the type's members named <c>Run</c> (every overload and
    ///     partial part, in source order, nested ones included), <c>&lt;Run&gt;Helper</c> a local
    ///     function (<c>&lt;Run&gt;Helper|2</c> for a second one of that name), and
    ///     <c>&lt;Run&gt;query1</c> the lambdas the compiler makes of the first query expression's
    ///     clauses (<c>from</c>, <c>where</c>, <c>select</c>, ...), one node per query. An
    ///     anonymous function has no name and a local function one that is only unique in its
    ///     scope, so their plain signatures merged every lambda of a type with the same shape into
    ///     one call-graph node (<c>Ns.Type.():void</c>), and a local function into a same-named
    ///     member. Ordinals come from syntax alone, so the name is the same in every run and worker.
    /// </summary>
    internal static string NestedFunctionName(IMethodSymbol function)
    {
        ISymbol? member = function.ContainingSymbol;
        while (member is IMethodSymbol enclosing && IsNestedFunction(enclosing))
        {
            member = enclosing.ContainingSymbol;
        }

        // An auto-property initializer belongs to the property's backing field.
        if (member is IFieldSymbol { AssociatedSymbol: IPropertySymbol property })
        {
            member = property;
        }

        var memberName = member?.MetadataName ?? string.Empty;
        // A query clause's lambda is implicit: C# declares it by the clause's expression, Visual
        // Basic only locates it. Either way it belongs to the nearest query expression around
        // that expression - not to a query that is the expression (`select from c in ...`).
        var isQuery = function is { IsImplicitlyDeclared: true, MethodKind: MethodKind.AnonymousFunction };
        SyntaxNode? syntax;
        if (isQuery)
        {
            var clause = function.Locations.FirstOrDefault(location => location.IsInSource) is { SourceTree: { } tree } location
                ? tree.GetRoot().FindNode(location.SourceSpan, getInnermostNodeForTie: true)
                : null;
            syntax = (clause is not null && IsQueryExpression(clause) ? clause.Parent : clause)?.AncestorsAndSelf().FirstOrDefault(IsQueryExpression);
        }
        else
        {
            syntax = function.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        }

        if (syntax is Microsoft.CodeAnalysis.VisualBasic.Syntax.LambdaHeaderSyntax { Parent: { } lambda })
        {
            syntax = lambda;
        }

        if (member?.ContainingType is { } type && syntax is not null
            && NestedFunctionNamesByType.GetOrCreateValue(type).GetOrAdd(memberName, name => IndexNestedFunctions(type, name)).TryGetValue((syntax.SyntaxTree, syntax.Span, isQuery), out var nestedName))
        {
            return nestedName;
        }

        // Outside its member's declarations - not a shape the compiler produces - the position
        // still tells it apart.
        var position = function.Locations.FirstOrDefault()?.GetLineSpan().StartLinePosition ?? default;
        var kind = function.MethodKind == MethodKind.LocalFunction ? function.MetadataName : "lambda";
        return string.Create(CultureInfo.InvariantCulture, $"<{memberName}>{kind}@{position.Line + 1}_{position.Character + 1}");
    }

    /// <summary>The name of every anonymous and local function declared by the type's members of one name, keyed by syntax.</summary>
    private static IReadOnlyDictionary<(SyntaxTree Tree, Microsoft.CodeAnalysis.Text.TextSpan Span, bool Query), string> IndexNestedFunctions(INamedTypeSymbol type, string memberName)
    {
        var declarations = type.GetMembers(memberName)
            .SelectMany(member => member switch
            {
                IMethodSymbol { PartialImplementationPart: { } implementation } method => method.DeclaringSyntaxReferences.Concat(implementation.DeclaringSyntaxReferences),
                IPropertySymbol { PartialImplementationPart: { } implementation } property => property.DeclaringSyntaxReferences.Concat(implementation.DeclaringSyntaxReferences),
                _ => member.DeclaringSyntaxReferences
            })
            .Select(reference => reference.GetSyntax())
            .Distinct()
            // '/' and '\' sort differently against letters: one separator keeps the ordinals, and so
            // the ids, the same on every OS.
            .OrderBy(declaration => declaration.SyntaxTree.FilePath.Replace('\\', '/'), StringComparer.Ordinal)
            .ThenBy(declaration => declaration.SpanStart);
        var names = new Dictionary<(SyntaxTree, Microsoft.CodeAnalysis.Text.TextSpan, bool), string>();
        var anonymousFunctions = 0;
        var queries = 0;
        var localFunctions = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var root in declarations.SelectMany(NestedFunctionScope))
        {
            foreach (var node in root.DescendantNodesAndSelf())
            {
                switch (node)
                {
                    case AnonymousFunctionExpressionSyntax or Microsoft.CodeAnalysis.VisualBasic.Syntax.LambdaExpressionSyntax:
                        names[(node.SyntaxTree, node.Span, false)] = string.Create(CultureInfo.InvariantCulture, $"<{memberName}>lambda{++anonymousFunctions}");
                        break;
                    case var query when IsQueryExpression(query):
                        names[(node.SyntaxTree, node.Span, true)] = string.Create(CultureInfo.InvariantCulture, $"<{memberName}>query{++queries}");
                        break;
                    case LocalFunctionStatementSyntax local:
                        // A local function keeps its source name; the arity marker a generic
                        // method id carries (`Run`1`) is not part of a nested-function name.
                        var localName = local.Identifier.ValueText;
                        var occurrence = localFunctions[localName] = localFunctions.GetValueOrDefault(localName) + 1;
                        names[(node.SyntaxTree, node.Span, false)] = occurrence == 1
                            ? $"<{memberName}>{localName}"
                            : string.Create(CultureInfo.InvariantCulture, $"<{memberName}>{localName}|{occurrence}");
                        break;
                }
            }
        }

        return names;
    }

    private static bool IsQueryExpression(SyntaxNode node) =>
        node is Microsoft.CodeAnalysis.CSharp.Syntax.QueryExpressionSyntax or Microsoft.CodeAnalysis.VisualBasic.Syntax.QueryExpressionSyntax;

    /// <summary>
    ///     The syntax a member's nested functions live in: its declaration, except top-level
    ///     statements (<c>&lt;Main&gt;$</c>, declared by the whole file) and a primary constructor
    ///     (declared by the whole type), whose own code is only their statements, parameters and
    ///     base-type arguments. Visual Basic declares a member by its header statement and a
    ///     field by its name, so the scope is the block or declarator around them.
    /// </summary>
    private static IEnumerable<SyntaxNode> NestedFunctionScope(SyntaxNode declaration) => declaration switch
    {
        CompilationUnitSyntax unit => unit.Members.OfType<GlobalStatementSyntax>(),
        TypeDeclarationSyntax type => new SyntaxNode?[] { type.ParameterList, type.BaseList }.OfType<SyntaxNode>(),
        Microsoft.CodeAnalysis.VisualBasic.Syntax.StatementSyntax { Parent: Microsoft.CodeAnalysis.VisualBasic.Syntax.MethodBlockBaseSyntax or Microsoft.CodeAnalysis.VisualBasic.Syntax.PropertyBlockSyntax or Microsoft.CodeAnalysis.VisualBasic.Syntax.EventBlockSyntax } header => [header.Parent!],
        Microsoft.CodeAnalysis.VisualBasic.Syntax.ModifiedIdentifierSyntax { Parent: Microsoft.CodeAnalysis.VisualBasic.Syntax.VariableDeclaratorSyntax declarator } => [declarator],
        _ => [declaration]
    };

    internal static string NormalizeSymbolName(string symbolName) => symbolName
        .Replace("global::", string.Empty, StringComparison.Ordinal)
        .Replace("Global.", string.Empty, StringComparison.Ordinal);

    private static string CreateMemberId(string? namespaceName, string? className, string? memberName, IEnumerable<Parameter>? parameters = null, string? returnType = null)
    {
        var typeName = string.Join('.', new[] { namespaceName, className }.Where(part => !string.IsNullOrWhiteSpace(part)));
        var parameterTypes = parameters?.Select(p => NormalizeSymbolName(p.TypeFullName ?? p.Type ?? string.Empty)) ?? [];
        var id = $"{typeName}.{memberName}({string.Join(",", parameterTypes)})";
        if (!string.IsNullOrWhiteSpace(returnType) && memberName is not ".ctor" and not ".cctor")
        {
            id += $":{NormalizeSymbolName(returnType)}";
        }
        return id;
    }

    /// <summary>
    ///     Formats one Roslyn attribute constructor argument into its structured output shape -
    ///     see <see cref="CustomAttributeArgumentInfo" /> for the encoding. Array-typed constants
    ///     (params string[] constructor arguments such as HttpTriggerAttribute's methods) carry
    ///     their elements in <see cref="TypedConstant.Values" />; reading <see cref="TypedConstant.Value" />
    ///     on them throws. A null-valued constant (<c>[Routes(null)]</c>, issue #56) leaves
    ///     <see cref="TypedConstant.Values" /> at its default, so null is decided before Values
    ///     is ever touched - touching the default array throws NullReferenceException.
    /// </summary>
    private static CustomAttributeArgumentInfo ToAttributeArgumentInfo(TypedConstant constant)
    {
        var info = new CustomAttributeArgumentInfo { Type = constant.Type?.ToDisplayString() };
        if (constant.IsNull)
        {
            info.IsNull = true;
            info.IsArray = constant.Kind == TypedConstantKind.Array;
            return info;
        }

        if (constant.Kind == TypedConstantKind.Array)
        {
            info.IsArray = true;
            info.Elements = constant.Values.IsDefault
                ? []
                : constant.Values.Select(ToAttributeArgumentInfo).ToList();
            return info;
        }

        info.Value = constant.Value switch
        {
            null => null,
            string text => text,
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            var other => other.ToString()
        };
        return info;
    }

    /// <summary>
    ///     Named arguments keep their scalar string shape: a null named constant is null, and an
    ///     array-valued named constant flattens comma-joined (a null element flattens to the
    ///     empty string). Named array arguments are rare; constructor arguments, where the
    ///     issue-#56 shapes live, use the lossless structured encoding instead.
    /// </summary>
    private static string? FormatNamedArgumentValue(TypedConstant constant)
    {
        if (constant.IsNull)
        {
            return null;
        }

        return constant.Kind == TypedConstantKind.Array
            ? (constant.Values.IsDefault
                ? string.Empty
                : string.Join(",", constant.Values.Select(value => FormatNamedArgumentValue(value) ?? string.Empty)))
            : constant.Value switch
            {
                null => null,
                string text => text,
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                var other => other.ToString()
            };
    }

    /// <summary>
    ///     Reflection-side counterpart of <see cref="ToAttributeArgumentInfo(Microsoft.CodeAnalysis.TypedConstant)" />:
    ///     produces the same structured encoding for the same attribute so a source scan and an
    ///     assembly scan of one code base agree. A <see cref="CustomAttributeTypedArgument" />
    ///     wraps an array value as a read-only collection of nested arguments - the assembly
    ///     path used to stringify that wrapper as a type name - and a null array arrives as a
    ///     null <see cref="CustomAttributeTypedArgument.Value" /> over an array
    ///     <see cref="CustomAttributeTypedArgument.ArgumentType" />, so null is decided before
    ///     the collection is ever touched. Scalar text is formatted invariantly to match the
    ///     Roslyn side on every machine.
    /// </summary>
    private static CustomAttributeArgumentInfo ToAttributeArgumentInfo(CustomAttributeTypedArgument argument)
    {
        var info = new CustomAttributeArgumentInfo { Type = argument.ArgumentType.ToString() };
        if (argument.Value is null)
        {
            info.IsNull = true;
            info.IsArray = argument.ArgumentType.IsArray;
            return info;
        }

        if (argument.ArgumentType.IsArray && argument.Value is IReadOnlyCollection<CustomAttributeTypedArgument> elements)
        {
            info.IsArray = true;
            info.Elements = elements.Select(ToAttributeArgumentInfo).ToList();
            return info;
        }

        info.Value = Convert.ToString(argument.Value, CultureInfo.InvariantCulture);
        return info;
    }

    /// <summary>Reflection-side counterpart of <see cref="FormatNamedArgumentValue(Microsoft.CodeAnalysis.TypedConstant)" />, same encoding.</summary>
    private static string? FormatNamedArgumentValue(CustomAttributeTypedArgument argument)
    {
        if (argument.Value is null)
        {
            return null;
        }

        if (argument.ArgumentType.IsArray && argument.Value is IReadOnlyCollection<CustomAttributeTypedArgument> elements)
        {
            return string.Join(",", elements.Select(element => FormatNamedArgumentValue(element) ?? string.Empty));
        }

        return Convert.ToString(argument.Value, CultureInfo.InvariantCulture);
    }

    #endregion

    internal static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    ///     Extracts the custom attribute list of one symbol, degrading to an empty list when a
    ///     malformed attribute throws (the issue-#56 containment). One bad attribute costs this
    ///     one symbol's attribute inventory - never the scan - and the failure is appended to
    ///     <paramref name="diagnostics" /> (which reaches <see cref="MethodsSlice.Diagnostics" />)
    ///     instead of vanishing. The catch is scoped to exactly this block; a bug anywhere else
    ///     in the pipeline still surfaces.
    /// </summary>
    /// <summary>
    ///     Reflection-side counterpart of the symbol overload, with the same containment: a
    ///     member whose attribute blob is malformed - unresolvable attribute type, a custom
    ///     attribute whose arguments cannot be decoded - costs that member's attribute inventory
    ///     and a diagnostic, not the assembly. The enclosing per-assembly handler would otherwise
    ///     drop every remaining type in the file.
    /// </summary>
    internal static List<CustomAttributeInfo> ExtractCustomAttributes(MemberInfo member, ICollection<string> diagnostics)
    {
        try
        {
            return member.GetCustomAttributesData().Select(attr => new CustomAttributeInfo
            {
                Name = attr.AttributeType.Name,
                FullName = attr.AttributeType.FullName,
                ConstructorArguments = attr.ConstructorArguments.Select(ToAttributeArgumentInfo).ToList(),
                NamedArguments = attr.NamedArguments.Select(na => new NamedArgumentInfo
                {
                    Name = na.MemberName,
                    Value = FormatNamedArgumentValue(na.TypedValue)
                }).ToList()
            }).ToList();
        }
        catch (Exception ex)
        {
            diagnostics.Add($"Attribute extraction failed for '{member.DeclaringType?.FullName}.{member.Name}': {ex.GetType().Name}: {ex.Message}. This member's attributes are omitted; the rest of the analysis is unaffected.");
            return [];
        }
    }

    internal static List<CustomAttributeInfo> ExtractCustomAttributes(ISymbol symbol, ICollection<string> diagnostics)
    {
        try
        {
            return symbol.GetAttributes().Select(attr => new CustomAttributeInfo
            {
                Name = attr.AttributeClass?.Name,
                FullName = attr.AttributeClass?.ToDisplayString(),
                ConstructorArguments = attr.ConstructorArguments.Select(ToAttributeArgumentInfo).ToList(),
                NamedArguments = attr.NamedArguments.Select(na => new NamedArgumentInfo
                {
                    Name = na.Key,
                    Value = FormatNamedArgumentValue(na.Value)
                }).ToList()
            }).ToList();
        }
        catch (Exception ex)
        {
            diagnostics.Add($"Attribute extraction failed for '{symbol.ToDisplayString()}': {ex.GetType().Name}: {ex.Message}. This symbol's attributes are omitted; the rest of the analysis is unaffected.");
            return [];
        }
    }

    /// <summary>
    /// Get all assembly/source methods for the given path to assembly/source or directory of assemblies/source
    /// </summary>
    /// <param name="path">Filesystem path to assembly/source file or directory containing assembly/source files</param>
    /// <param name="sections">
    ///     Which top-level sections to write (see <see cref="MethodsSections" />); null writes
    ///     every section. The slice built underneath is always complete - the filter applies to
    ///     the serialized bytes only.
    /// </param>
    /// <returns>JSON list of assembly/source methods</returns>
    public static string GetMethods(string path, MethodsSections? sections = null)
    {
        var slice = GetMethodsSlice(path);
        var json = string.Empty;
        (sections ?? MethodsSections.All).Write(slice, Options, options => json = JsonSerializer.Serialize(slice, options));
        return json;
    }

    /// <summary>
    /// Build the <see cref="MethodsSlice"/> for the given path without serializing it. Exposed so callers that
    /// write the result to a file can stream the JSON (see <see cref="WriteMethods"/>) instead of materialising a
    /// single multi-hundred-MB string, which is what drove peak RSS into the multi-GB range and eventually
    /// overflowed the string allocator on large assembly trees.
    /// </summary>
    /// <remarks>
    ///     Runs on a dedicated thread with <see cref="DedicatedStack.AnalysisStackSize" /> of stack. The
    ///     source-analysis phases ask Roslyn for <c>IOperation</c> trees, and the operation factory recurses
    ///     roughly one frame set per call in a chain, so one long fluent chain in ordinary C# overflows the
    ///     default main-thread stack inside <c>SemanticModel.GetOperation</c> and terminates the process -
    ///     an uncatchable failure that writes no output and names no file (issue #60). The larger stack
    ///     moves that limit far beyond the chain depth of real code, for every caller of this entry point.
    /// </remarks>
    public static MethodsSlice GetMethodsSlice(string path, Frameworks.FrameworkAnalysisOptions? frameworkOptions = null, BuildPreparationMode buildPreparation = BuildPreparationMode.None)
        => DedicatedStack.Run("Dosai methods analysis", () => BuildMethodsSlice(path, frameworkOptions, buildPreparation));

    private static MethodsSlice BuildMethodsSlice(string path, Frameworks.FrameworkAnalysisOptions? frameworkOptions, BuildPreparationMode buildPreparation)
    {
        // A tree must never supply the dotnet that the runtime probe or a restore runs: the
        // root is excluded from executable resolution for this analysis and everything it
        // starts (the probe is memoized once per process, so the first analysis decides).
        using var readFailures = SafeFileRead.BeginReadFailureScope();
        using var inventoryScope = SafeFileRead.BeginInventoryScope();
        using var executableRoots = SafeProcess.ExcludeFromExecutableResolution(path);
        DebugLog.Measure("methods.build-preparation", () => BuildPreparation.Prepare(path, buildPreparation));
        var purlResolver = DebugLog.Measure("methods.package-url-resolver", () => PackageUrlResolver.Create(path));
        var assemblyDiagnostics = new List<string>();
        List<Method> methods;
        using (DebugLog.Phase("methods.assembly-inspection"))
        {
            methods = GetAssemblyMethods(path, assemblyDiagnostics);
        }
        DebugLog.Count("assembly methods", methods.Count);

        // Source analysis and every consumer of its compilations (framework analysis, the
        // security analyzer) run inside AnalyzeSourcesAndFrameworks, which returns only their
        // results. The compilations pin every parsed tree - the largest object the pipeline
        // holds - and none of the phases below reads them, so they must be unreachable before
        // the IL call graph, merges, enrichment, reachability and serialization run (the memory
        // wall of issue #65). Scoping them in a helper frame is what makes that true. Holding
        // them in a local here and reassigning it did not: the security-analysis lambda
        // captured the framework context into a closure object, and this method runs once, so
        // it stays at Tier-0, where the JIT reports every IL local (the closure's included)
        // live until the method returns - a heap snapshot at enrichment still held the
        // compilation and every syntax tree.
        var stage = AnalyzeSourcesAndFrameworks(path, methods, purlResolver, frameworkOptions);
        if (CompilationReleaseProbe.Value is { } releaseProbe)
        {
            releaseProbe.RecordAfterRelease();
        }

        if (DebugLog.Enabled)
        {
            GC.Collect(generation: GC.MaxGeneration, mode: GCCollectionMode.Forced, blocking: true, compacting: false);
            DebugLog.Log("released source compilations after framework analysis");
        }

        var sourceMethods = stage.SourceMethods;
        var usings = stage.UsingDirectives;
        var methodCalls = stage.MethodCalls;
        var properties = stage.Properties;
        var fields = stage.Fields;
        var events = stage.Events;
        var constructors = stage.Constructors;
        var callGraph = stage.CallGraph;
        var sourceAssemblyMapping = stage.SourceAssemblyMappings;
        var sourceMode = stage.SourceMode;
        var sourceDiagnostics = stage.Diagnostics;
        var frameworkResult = stage.FrameworkResult;
        var legacyEndpoints = stage.LegacyEndpoints;
        var apiEndpoints = stage.ApiEndpoints;
        var securityFindings = stage.SecurityFindings;

        List<MethodCalls> assemblyMethodCalls;
        CallGraph assemblyCallGraph;
        using (DebugLog.Phase("methods.assembly-call-graph"))
        {
            (assemblyMethodCalls, assemblyCallGraph) = AssemblyCallGraphAnalyzer.Analyze(path, methods, assemblyDiagnostics);
        }

        // Endpoints of assemblies the tree does not build from source (assembly-only inputs):
        // controller attributes and minimal-API Map* registrations read from metadata and IL.
        var ilEndpoints = DebugLog.Measure("methods.assembly-endpoints", () => AssemblyEndpointAnalyzer.Analyze(path, methods, assemblyDiagnostics));
        apiEndpoints.AddRange(ilEndpoints.Endpoints);
        frameworkResult.EntryPoints.AddRange(ilEndpoints.EntryPoints);
        // The source security analyzer never saw them: the endpoint rules read their metadata.
        securityFindings.AddRange(Frameworks.SecurityAnalyzer.AssessEndpointMetadata(ilEndpoints.ForSecurityRules(), ilEndpoints.GlobalAntiforgery));
        DebugLog.Count("call graph (assembly IL) nodes", assemblyCallGraph.Nodes.Count);
        DebugLog.Count("call graph (assembly IL) edges", assemblyCallGraph.Edges.Count);
        NormalizeAssemblyGraphToSourceIds(assemblyMethodCalls, assemblyCallGraph, sourceAssemblyMapping);
        NormalizeTemplateCallsToSourceIds(assemblyMethodCalls, assemblyCallGraph, callGraph);
        DebugLog.Count("assembly IL call sites normalized to source ids", assemblyMethodCalls.Count);
        methodCalls.AddRange(assemblyMethodCalls);
        MergeCallGraph(callGraph, assemblyCallGraph);
        // Trust boundaries sweep the merged graph's public inbound services; it needs the
        // framework result (already computed) and the merged graph (just built), in that order.
        Frameworks.FrameworkRegistry.ApplyTrustBoundaries(frameworkResult, callGraph);
        DebugLog.Count("call graph (merged) nodes", callGraph.Nodes.Count);
        DebugLog.Count("call graph (merged) edges", callGraph.Edges.Count);
        var assemblyInformation = DebugLog.Measure("methods.assembly-information", () => GetAssemblyInformation(path));
        DebugLog.Count("assembly information entries", assemblyInformation.Count);

        methods.AddRange(sourceMethods);
        using (DebugLog.Phase("methods.enrichment"))
        {
            EnrichPackageUrls(purlResolver, path, methods, usings, methodCalls, properties, fields, events, constructors, callGraph, assemblyInformation, sourceAssemblyMapping, stage.TreeBoundAssemblyNames);
        }
        var entryPoints = DebugLog.Measure("methods.entry-points", () => MergeEntryPoints(TransparencyBuilder.BuildEntryPoints(legacyEndpoints, methods, path), frameworkResult.EntryPoints));
        DebugLog.Count("entry points (merged)", entryPoints.Count);
        using (DebugLog.Phase("methods.method-identities"))
        {
            EnrichMethodIdentities(methods, callGraph, sourceMode);
        }
        var packageReachability = DebugLog.Measure("methods.package-reachability", () => TransparencyBuilder.BuildPackageReachability(callGraph, dependencies: usings));
        DebugLog.Count("package reachability entries", packageReachability.Count);

        // Collapse repeated call sites of the same (source, target, call type, evidence) pair
        // into one edge with a count, then compute the reachability section once over the
        // merged graph. Bounded walks; diagnostics land in the slice.
        List<NodeReachability> reachability;
        List<RecursionCluster> recursionClusters;
        bool budgetExhausted;
        List<DeadCodeEntry> deadCode;
        var reachabilityDiagnostics = new List<string>();
        using (DebugLog.Phase("methods.reachability"))
        {
            var edgesBeforeCollapse = callGraph.Edges.Count;
            ReachabilityAnalyzer.CollapseDuplicateCallSites(callGraph);
            DebugLog.Count("call graph (collapsed) edges", callGraph.Edges.Count);
            // Same-site collapsing replaced edges the reachability section still names (issue
            // #129); reconcile the ids when anything collapsed, so an uncollapsed graph
            // allocates nothing.
            if (callGraph.Edges.Count < edgesBeforeCollapse)
            {
                TransparencyBuilder.DropDanglingEdgeIds(packageReachability, callGraph);
            }
            (reachability, recursionClusters, budgetExhausted) = ReachabilityAnalyzer.Compute(callGraph, entryPoints, reachabilityDiagnostics);
            deadCode = ReachabilityAnalyzer.BuildDeadCode(callGraph, reachability, sourceMode, budgetExhausted, reachabilityDiagnostics);
        }

        // The package facts were built before the walk; the entry points each purl's nodes are
        // reachable from join them now (issue #140).
        TransparencyBuilder.FillPackageReachabilityEntryPoints(packageReachability, callGraph, reachability);
        // Reachability node/component counts come from ReachabilityAnalyzer.Compute itself,
        // next to the bucketing-path decision; only the derived reports are counted here.
        DebugLog.Count("recursion clusters", recursionClusters.Count);
        DebugLog.Count("dead code entries", deadCode.Count);

        var sliceDiagnostics = frameworkResult.Diagnostics.Select(diagnostic => $"{diagnostic.FrameworkId}: {diagnostic.Message}").Concat(reachabilityDiagnostics).ToList();
        // Restore-output and unresolved-call diagnostics explain why package reachability may
        // sit at Low confidence: unbuilt trees degrade semantic binding, and that fact should
        // reach consumers instead of hiding behind silently missing call edges.
        sliceDiagnostics.AddRange(NuGetRestoreCache.GetDiagnostics(path));
        // Packages restored at different versions by different projects, and sources of one
        // project that disagree on a version: every record's purl follows its own project, and
        // the report says where versions split (issue #72).
        sliceDiagnostics.AddRange(purlResolver.VersionDiagnostics);
        sliceDiagnostics.AddRange(sourceDiagnostics);
        sliceDiagnostics.AddRange(assemblyDiagnostics);
        // A read failure truncates what the report covers; the count says so to a caller
        // reading the exit code and the report, where stderr alone said it before.
        var unreadableFiles = readFailures.Count;
        if (unreadableFiles > 0)
        {
            sliceDiagnostics.Add(string.Create(CultureInfo.InvariantCulture, $"{unreadableFiles} tree file read(s) failed (open or read); the report covers the readable remainder."));
        }
        var unresolvedCallCount = methodCalls.Count(call => call.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved);
        if (unresolvedCallCount > 0)
        {
            sliceDiagnostics.Add(UnresolvedCallDiagnostic(unresolvedCallCount, FrameworkReferences.ForTree(path), sourceDiagnostics, NuGetRestoreCache.IsEveryProjectRestored(path), PackageUrlResolver.MissingHintPathReferences(path), SiblingOfferedHintNames(path)));
        }

        // Conditional-compilation guards were evaluated against the detected target frameworks;
        // consumers should see what was assumed, and the fallback to the latest modern net must
        // be visible rather than silent.
        var metadata = TransparencyBuilder.CreateMetadata(path);
        var detectedTargetFrameworks = TargetFrameworkDetection.Detect(path);
        if (detectedTargetFrameworks.Count > 0)
        {
            metadata.TargetFrameworks = [.. detectedTargetFrameworks];
            // Which one the guards resolved against is not derivable from the list, and on a
            // multi-target tree it decides which `#if` arms are in the results at all.
            if (detectedTargetFrameworks.Count > 1 && FrameworkPreprocessorDefines.TrySelectRepresentative(detectedTargetFrameworks, out var representative))
            {
                metadata.GuardTargetFramework = representative;
                // Each file's guards resolve against its nearest project's targets; the root-wide
                // representative only covers files outside any project with a readable target.
                var projectGuards = ProjectGuardTargets(path);
                if (projectGuards.Count > 1)
                {
                    metadata.ProjectGuardTargetFrameworks = projectGuards;
                    sliceDiagnostics.Add(string.Create(CultureInfo.InvariantCulture, $"Multiple target frameworks detected ({string.Join(", ", detectedTargetFrameworks)}); conditional-compilation guards were evaluated per project against each project's most modern target (Metadata.ProjectGuardTargetFrameworks, {projectGuards.Count} projects), and against '{representative}' for files outside a project with a readable target. Arms exclusive to a project's other targets are not analyzed."));
                }
                else
                {
                    sliceDiagnostics.Add($"Multiple target frameworks detected ({string.Join(", ", detectedTargetFrameworks)}); conditional-compilation guards were evaluated against '{representative}'. Arms exclusive to the other targets are not analyzed.");
                }
            }
            else if (detectedTargetFrameworks.Count == 1)
            {
                metadata.GuardTargetFramework = detectedTargetFrameworks[0];
            }
        }
        else
        {
            sliceDiagnostics.Add($"No TargetFramework detected in project files or runtimeconfig under '{path}'; conditional-compilation guards assume the latest modern .NET (net{FrameworkPreprocessorDefines.LatestModernNetMajor}_0).");
        }

        return new MethodsSlice
        {
            Metadata = metadata,
            Dependencies = usings,
            Methods = methods,
            MethodCalls = methodCalls,
            Properties = properties,
            Fields = fields,
            Events = events,
            Constructors = constructors,
            CallGraph = callGraph,
            ApiEndpoints = apiEndpoints,
            EntryPoints = entryPoints,
            Reachability = reachability,
            RecursionClusters = recursionClusters,
            DeadCode = deadCode,
            SecurityFindings = securityFindings,
            PackageReachability = packageReachability,
            AssemblyInformation = assemblyInformation,
            SourceAssemblyMapping = sourceAssemblyMapping,
            Services = frameworkResult.Services,
            AiComponents = frameworkResult.AiComponents,
            Frameworks = frameworkResult.Frameworks,
            Diagnostics = sliceDiagnostics
        };
    }

    private static readonly AsyncLocal<ReleaseProbe?> CompilationReleaseProbe = new();

    /// <summary>
    ///     Test hook for the compilation-release contract: weakly observes the source
    ///     compilations when they are built and, once source and framework analysis have
    ///     returned, forces a full collection and records whether any of them survived. Applies
    ///     to the current execution context and the analysis threads it starts.
    /// </summary>
    internal static IDisposable ObserveCompilationRelease(out ReleaseProbe probe)
    {
        var previous = CompilationReleaseProbe.Value;
        var current = new ReleaseProbe();
        probe = current;
        CompilationReleaseProbe.Value = current;
        return new ScopeRestore(() => CompilationReleaseProbe.Value = previous);
    }

    internal sealed class ReleaseProbe
    {
        private readonly List<WeakReference> _compilations = [];

        /// <summary>Compilations observed; zero means source analysis built none.</summary>
        public int Observed => _compilations.Count;

        /// <summary>Compilations still reachable after the release point, or null before it ran.</summary>
        public int? AliveAfterRelease { get; private set; }

        internal void Observe(Frameworks.SourceCompilations compilations)
        {
            foreach (var compilation in compilations.CSharpAll)
            {
                _compilations.Add(new WeakReference(compilation));
            }

            foreach (var compilation in compilations.VisualBasicAll)
            {
                _compilations.Add(new WeakReference(compilation));
            }
        }

        internal void RecordAfterRelease()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            AliveAfterRelease = _compilations.Count(reference => reference.IsAlive);
        }
    }

    private sealed class ScopeRestore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    /// <summary>
    ///     The guard target each C# and F# project with a readable target framework resolved to,
    ///     sorted by project path: the per-project decisions the parser made
    ///     (<see cref="TargetFrameworkDetection.ForFile" />).
    /// </summary>
    /// <summary>
    ///     The diagnostic for unresolved source call sites, choosing the advice that matches why
    ///     binding failed: no framework references at all, missing installed packs, a net4x or
    ///     netstandard family whose reference-assemblies package the NuGet cache lacks (the cases
    ///     a restore fixes, because restore auto-fetches those packages; the family diagnostics
    ///     carry these on a mixed tree, whose per-family bases the root set does not name), else
    ///     the generic missing-or-conflicting message.
    /// </summary>
    /// <param name="unresolvedCallCount">How many unresolved call rows the slice has.</param>
    /// <param name="treeReferences">The root's framework reference set.</param>
    /// <param name="sourceDiagnostics">The source pass's diagnostics.</param>
    /// <param name="treeRestored">
    ///     Whether every project of the tree has its restore output (issue #157): then restoring
    ///     or building again binds none of the sites, and the generic message says what does
    ///     leave a call unresolved instead of advising it.
    /// </param>
    internal static string UnresolvedCallDiagnostic(int unresolvedCallCount, FrameworkReferenceSet treeReferences, IEnumerable<string> sourceDiagnostics, bool treeRestored = false, IReadOnlyList<(string SimpleName, string HintPath, string ProjectDirectory)>? missingHintPaths = null, IReadOnlySet<string>? offeredHintNames = null)
    {
        var notes = sourceDiagnostics.Append(treeReferences.Diagnostic).OfType<string>().ToList();
        var aliasNote = notes.Any(note => note.Contains(ExternAliases.UnappliedMarker, StringComparison.Ordinal))
            ? " Some of them are written through an extern alias that no reference of their project carries (see the extern alias diagnostic)."
            : string.Empty;
        var message = FrameworkReferences.Current.References.Count == 0
            ? string.Create(CultureInfo.InvariantCulture, $"Semantic binding failed for {unresolvedCallCount} call sites: Dosai resolved no framework metadata references (see the framework-reference diagnostic), so every framework call is unresolved regardless of the tree's restore state.")
            : treeReferences.Diagnostic is { } treeNote && treeNote.Contains("No reference pack", StringComparison.Ordinal)
                ? string.Create(CultureInfo.InvariantCulture, $"Semantic binding failed for {unresolvedCallCount} call sites: reference assemblies are missing (see the framework-reference diagnostics naming the packs); installing the SDK or runtime that ships them fixes it, restoring or building the tree does not.")
                : notes.Any(note => note.Contains(FrameworkReferences.NetFrameworkPackAbsentMarker, StringComparison.Ordinal))
                    ? string.Create(CultureInfo.InvariantCulture, $"Semantic binding failed for {unresolvedCallCount} call sites: the .NET Framework reference assemblies are missing from the NuGet cache (see the framework-reference diagnostic); restoring the tree fetches them.")
                    : notes.Any(note => note.Contains(FrameworkReferences.NetStandardPackAbsentMarker, StringComparison.Ordinal))
                        ? string.Create(CultureInfo.InvariantCulture, $"Semantic binding failed for {unresolvedCallCount} call sites: the netstandard reference assemblies are missing from the NuGet cache (see the framework-reference diagnostic); restoring the tree fetches them.")
                        : treeRestored
                            ? string.Create(CultureInfo.InvariantCulture, $"Semantic binding failed for {unresolvedCallCount} call sites.{aliasNote} Every project's restore output was read, so restoring or building the tree again does not bind them: a call also stays unresolved when one of its arguments or its receiver does not bind, when it is late bound (dynamic), or when its target's assembly is not among the tree's references.")
                            : string.Create(CultureInfo.InvariantCulture, $"Semantic binding failed for {unresolvedCallCount} call sites: target assemblies were missing or conflicted with other references.{aliasNote} Restoring or building the tree (--restore/--build) helps when packages are involved; framework references come from installed packs, not from the tree.");
        if (missingHintPaths is { Count: > 0 })
        {
            // A call whose assembly a project names by a hint path that is not in the tree
            // lacks that file, whatever framework note the tree also carries (issue #181):
            // name the hint path instead of letting one cause speak for every site.
            // The sibling clause is said only for a hint path whose assembly name a sibling's
            // restore output holds: a package that ships the assembly under another name offers
            // the binding nothing.
            var offered = offeredHintNames is { Count: > 0 } && missingHintPaths.Any(missing => offeredHintNames.Contains(missing.SimpleName));
            var siblingClause = offered ? ", and a sibling project's restore output of the same assembly is offered to the binding" : string.Empty;
            message += string.Create(CultureInfo.InvariantCulture, $" {missingHintPaths.Count} project reference(s) name an assembly by a hint path whose file is absent (for example {missingHintPaths[0].HintPath}); restoring that packages folder provides the assembly{siblingClause}.");
        }

        return message;
    }

    /// <summary>The simple names of the missing hint-path assemblies that another project's restore output ships under the same assembly name, which is what <see cref="SourceFamilies.PartitionPlan.RestoreOffersFor" /> offers to a binding.</summary>
    private static IReadOnlySet<string> SiblingOfferedHintNames(string path)
    {
        var missing = PackageUrlResolver.MissingHintPathReferences(path);
        var offered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (missing.Count == 0)
        {
            return offered;
        }

        foreach (var project in NuGetRestoreCache.GetReferenceOffersByProject(path))
        {
            var shipped = project.Paths.Select(offer => Path.GetFileNameWithoutExtension(offer)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var reference in missing.Where(reference => !string.Equals(reference.ProjectDirectory, project.ProjectDirectory, StringComparison.Ordinal) && shipped.Contains(reference.SimpleName)))
            {
                offered.Add(reference.SimpleName);
            }
        }

        return offered;
    }

    private static List<ProjectGuardTarget> ProjectGuardTargets(string path)
    {
        var guards = new List<ProjectGuardTarget>();
        foreach (var project in TargetFrameworkDetection.ProjectsUnder(path, ".csproj").Concat(TargetFrameworkDetection.ProjectsUnder(path, ".fsproj")))
        {
            if (project.ProjectFile is not null && FrameworkPreprocessorDefines.TrySelectRepresentative(project.TargetFrameworks, out var guard))
            {
                guards.Add(new ProjectGuardTarget
                {
                    Project = project.ProjectFile.Replace('\\', '/'),
                    TargetFrameworks = [.. project.TargetFrameworks],
                    GuardTargetFramework = guard
                });
            }
        }

        guards.Sort((x, y) => string.CompareOrdinal(x.Project, y.Project));
        return guards;
    }

    /// <summary>
    ///     Everything the methods slice needs from source analysis and its compilation consumers,
    ///     without the compilations themselves.
    /// </summary>
    private sealed record SourceStage(
        List<Method> SourceMethods,
        List<Dependency> UsingDirectives,
        List<MethodCalls> MethodCalls,
        List<PropertyInfo> Properties,
        List<FieldInfo> Fields,
        List<EventInfo> Events,
        List<ConstructorInfo> Constructors,
        CallGraph CallGraph,
        List<SourceAssemblyMapping> SourceAssemblyMappings,
        bool SourceMode,
        KeptReferences TreeBoundAssemblyNames,
        List<string> Diagnostics,
        Frameworks.FrameworkAnalysisResult FrameworkResult,
        List<ApiEndpoint> LegacyEndpoints,
        List<ApiEndpoint> ApiEndpoints,
        List<Frameworks.SecurityFinding> SecurityFindings);

    /// <summary>
    ///     Source analysis followed by the only phases that read its compilations: framework
    ///     analysis and the security analyzer (neither reads the IL call graph, so running them
    ///     before it loses nothing). The compilations and the framework context - with its
    ///     per-file text cache - live only in this frame, so they are collectable as soon as it
    ///     returns; see <see cref="BuildMethodsSlice" />. Never inlined, which would move them
    ///     back into the caller's frame.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static SourceStage AnalyzeSourcesAndFrameworks(string path, List<Method> assemblyMethods, PackageUrlResolver purlResolver, Frameworks.FrameworkAnalysisOptions? frameworkOptions)
    {
        var (sourceMethods, usings, methodCalls, properties, fields, events, constructors, callGraph, sourceAssemblyMapping, sourceMode, treeBoundAssemblyNames, compilations, sourceDiagnostics) = AnalyzeSourcesWithDebugLogging(path, assemblyMethods, purlResolver);
        CompilationReleaseProbe.Value?.Observe(compilations);
        DebugLog.Count("source methods", sourceMethods.Count);
        DebugLog.Count("call graph (source) nodes", callGraph.Nodes.Count);
        DebugLog.Count("call graph (source) edges", callGraph.Edges.Count);

        Frameworks.FrameworkAnalysisResult frameworkResult;
        List<ApiEndpoint> legacyEndpoints;
        List<ApiEndpoint> apiEndpoints;
        List<Frameworks.SecurityFinding> securityFindings;
        using (DebugLog.Phase("methods.framework-analysis"))
        {
            var frameworkContext = Frameworks.FrameworkContext.FromCompilations(path, compilations, purlResolver);
            frameworkResult = Frameworks.FrameworkRegistry.Analyze(frameworkContext, frameworkOptions);
            DebugLog.Count("framework api endpoints", frameworkResult.ApiEndpoints.Count);
            DebugLog.Count("framework services", frameworkResult.Services.Count);
            DebugLog.Count("framework ai components", frameworkResult.AiComponents.Count);
            DebugLog.Count("framework entry points", frameworkResult.EntryPoints.Count);
            // ApiEndpointAnalyzer covers what no provider owns, the way the data-flow pass
            // words it: providers own every C# endpoint and, since #170, the Visual Basic MVC
            // controllers, and the analyzer keeps the rest (it reads Visual Basic files alone).
            // The analyzer's rows a provider covered are dropped, so entry points are not built
            // twice for the same endpoint (a second, MethodId-less copy of the provider
            // endpoint). Entry points are therefore built from the analyzer's remaining
            // endpoints ALONE.
            legacyEndpoints = DebugLog.Measure("methods.legacy-api-endpoints", () => ApiEndpointAnalyzer.WithoutFrameworkCoverage(ApiEndpointAnalyzer.GetApiEndpoints(path), frameworkResult.ApiEndpoints));
            DebugLog.Count("legacy analyzer api endpoints (VB remainder)", legacyEndpoints.Count);
            apiEndpoints = frameworkResult.ApiEndpoints.Concat(legacyEndpoints).ToList();
            securityFindings = DebugLog.Measure("methods.security-analysis", () => Frameworks.SecurityAnalyzer.Run(frameworkContext, frameworkResult, apiEndpoints));
        }

        return new SourceStage(sourceMethods, usings, methodCalls, properties, fields, events, constructors, callGraph, sourceAssemblyMapping, sourceMode, treeBoundAssemblyNames, sourceDiagnostics,
            frameworkResult, legacyEndpoints, apiEndpoints, securityFindings);
    }

    /// <summary>
    ///     <see cref="GetSourceMethods" /> wrapped in its debug phase. The pipeline's tuple stays
    ///     inside this helper instead of forcing GetMethodsSlice to pre-declare every element
    ///     just to scope a phase around the call.
    /// </summary>
    private static (List<Method> SourceMethods, List<Dependency> UsingDirectives, List<MethodCalls> MethodCalls, List<PropertyInfo> Properties, List<FieldInfo> Fields, List<EventInfo> Events, List<ConstructorInfo> Constructors, CallGraph CallGraph, List<SourceAssemblyMapping> SourceAssemblyMappings, bool SourceMode, KeptReferences TreeBoundAssemblyNames, Frameworks.SourceCompilations Compilations, List<string> Diagnostics) AnalyzeSourcesWithDebugLogging(string path, List<Method> assemblyMethods, PackageUrlResolver purlResolver)
    {
        using var phase = DebugLog.Phase("methods.source-analysis");
        return GetSourceMethods(path, assemblyMethods, purlResolver);
    }

    /// <summary>
    ///     Entry points contributed by framework providers keep their stable ids so services can
    ///     reference them. Analyzer-derived entry points are given content-derived ids rather than
    ///     positional <c>epN</c> ones, so that ids stay byte-identical across runs and across machines
    ///     (file discovery order must not change a bom-ref), and any that describe an endpoint a
    ///     provider already claimed are dropped instead of duplicated.
    /// </summary>
    internal static List<EntryPoint> MergeEntryPoints(List<EntryPoint> analyzerEntryPoints, List<EntryPoint> frameworkEntryPoints)
    {
        var merged = new List<EntryPoint>(frameworkEntryPoints);
        var seen = frameworkEntryPoints.Select(EntryPointSignature).ToHashSet(StringComparer.Ordinal);
        foreach (var entryPoint in analyzerEntryPoints)
        {
            var signature = EntryPointSignature(entryPoint);
            if (!seen.Add(signature))
            {
                continue;
            }

            entryPoint.Id = $"ep:{signature}";
            merged.Add(entryPoint);
        }

        return merged;
    }

    /// <summary>
    ///     Identity of an entry point independent of who discovered it: kind, verb, route and the
    ///     method it dispatches to. Deliberately excludes line numbers so the signature, and
    ///     therefore the derived id, is reproducible. A Cli signature names the row's file
    ///     (root-relative, so it survives a tree moved elsewhere): two applications spell the
    ///     dotnet new console entry point alike (global-namespace Program.&lt;Main&gt;$), and each
    ///     keeps its own id and reachability walk (issue #166).
    /// </summary>
    private static string EntryPointSignature(EntryPoint entryPoint)
    {
        var target = entryPoint.MethodId
                     ?? $"{entryPoint.Namespace}.{entryPoint.ClassName}.{entryPoint.MethodName}";
        if (entryPoint.Kind != "Cli")
        {
            return $"{entryPoint.Kind}#{entryPoint.HttpMethod}:{entryPoint.Route}:{target}";
        }

        return $"{entryPoint.Kind}#{entryPoint.HttpMethod}:{entryPoint.Route}:{target}@{entryPoint.Path ?? entryPoint.FileName ?? string.Empty}";
    }

    /// <summary>
    /// Build the methods slice for <paramref name="path"/> and stream it as JSON directly to
    /// <paramref name="outputFile"/>, returning the slice so the caller can reuse it (e.g. for graph export)
    /// without round-tripping through the serialized string. Streaming keeps the JSON out of a single
    /// contiguous string, which bounds peak memory on large assembly trees.
    /// <para>
    /// With <paramref name="sections" /> the file holds only the selected sections while the
    /// returned slice stays complete: <c>--callgraph-format</c> reads the call graph from it
    /// whatever the selection, and the analysis below is identical to an unfiltered run.
    /// </para>
    /// </summary>
    public static MethodsSlice WriteMethods(string path, string outputFile, Frameworks.FrameworkAnalysisOptions? frameworkOptions = null, BuildPreparationMode buildPreparation = BuildPreparationMode.None, MethodsSections? sections = null)
        => StreamSlice(GetMethodsSlice(path, frameworkOptions, buildPreparation), outputFile, sections);

    private static MethodsSlice StreamSlice(MethodsSlice slice, string outputFile, MethodsSections? sections)
    {
        using var phase = DebugLog.Phase("methods.serialization");
        using var stream = new FileStream(outputFile, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536);
        (sections ?? MethodsSections.All).Write(slice, Options, options => ParallelJsonWriter.Serialize(stream, slice, options));
        if (DebugLog.Enabled)
        {
            DebugLog.Log($"methods output: wrote {DebugLog.FormatBytes(stream.Length)} to '{outputFile}'");
        }
        return slice;
    }

    /// <summary>
    /// Gets methods, dependencies, and call graph information from a .nupkg file.
    /// </summary>
    /// <param name="nupkgPath">Path to the .nupkg file</param>
    /// <returns>JSON string containing the results</returns>
    public static string GetMethodsFromNupkg(string nupkgPath)
        => JsonSerializer.Serialize(GetMethodsSliceFromNupkg(nupkgPath), Options);

    /// <summary>
    /// Build the methods slice for a .nupkg and stream it as JSON to <paramref name="outputFile"/>. See
    /// <see cref="WriteMethods"/> for why the result is streamed rather than materialised as a string, and for
    /// how <paramref name="sections" /> shapes the file without changing the returned slice.
    /// </summary>
    public static MethodsSlice WriteMethodsFromNupkg(string nupkgPath, string outputFile, MethodsSections? sections = null)
        => StreamSlice(GetMethodsSliceFromNupkg(nupkgPath), outputFile, sections);

    private static MethodsSlice GetMethodsSliceFromNupkg(string nupkgPath)
    {
        string? tempExtractionDir = null;
        try
        {
            tempExtractionDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(tempExtractionDir);
            Console.WriteLine($"Extracting NuGet package: {nupkgPath} to {tempExtractionDir}");
            using var extractionPhase = DebugLog.Phase("methods.nupkg-extraction");
            // The nupkg is the scan target, so the same confined open guards it.
            using var archive = new System.IO.Compression.ZipArchive(SafeFileRead.OpenRead(nupkgPath), System.IO.Compression.ZipArchiveMode.Read);
            // Entry names come from an untrusted archive: SafeZipExtraction refuses any name
            // whose resolved destination would leave the extraction root, and each refused
            // entry is reported once in the slice diagnostics instead of aborting the analysis.
            var skippedEntries = new List<string>();
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.EndsWith("/", StringComparison.OrdinalIgnoreCase) ||
                    entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase) ||
                    entry.FullName.StartsWith("package/", StringComparison.OrdinalIgnoreCase) ||
                    entry.FullName.StartsWith("_rels/", StringComparison.OrdinalIgnoreCase) ||
                    entry.FullName.StartsWith("[Content_Types].xml", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var entryExtension = Path.GetExtension(entry.FullName).ToLowerInvariant();
                if (!IsDotNetExtension(entryExtension)) continue;
                var outcome = SafeZipExtraction.ExtractEntry(entry, tempExtractionDir);
                if (outcome.WasSkipped)
                {
                    skippedEntries.Add(string.Create(CultureInfo.InvariantCulture, $"NuGet package entry '{entry.FullName}' was not extracted: {outcome.SkipReason}."));
                }
            }
            var slice = GetMethodsSlice(tempExtractionDir);
            slice.Diagnostics?.AddRange(skippedEntries);
            return slice;

        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error processing NuGet package {nupkgPath}: {ex.Message}");
            throw; 
        }
        finally
        {
            if (tempExtractionDir is not null && Directory.Exists(tempExtractionDir))
            {
                try
                {
                    Directory.Delete(tempExtractionDir, recursive: true);
                }
                catch (Exception cleanupEx)
                {
                    Console.WriteLine($"Warning: Could not delete temporary directory {tempExtractionDir}: {cleanupEx.Message}");
                }
            }
        }
    }

    private static bool IsDotNetExtension(string extension)
    {
        var relevantExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Constants.AssemblyExtension, Constants.ExeExtension,
            Constants.CSharpSourceExtension, Constants.VBSourceExtension, Constants.FSharpSourceExtension,
            Constants.FSharpSignatureExtension, Constants.FSharpScriptExtension,
            Constants.RSourceExtension, ".rmd", ".qmd",
            Constants.CSourceExtension, Constants.CppSourceExtension, ".cc", ".cxx", Constants.CppHeaderExtension, ".hpp", ".hh"
        };
        return relevantExtensions.Contains(extension);
    }

    /// <summary>
    ///     Package URLs for every method, call, member, node and edge. Each item's purl depends only
    ///     on that item and the resolver's read-only tables, so the lists are resolved in chunks on
    ///     the worker team; millions of independent lookups were one thread's work. Every item that
    ///     has a file resolves in that file's project, so two projects restoring two versions of a
    ///     package each keep their own (issue #72). Records the tree declares never take a package
    ///     PURL by name: the resolver matches qualified names against the package tables by name
    ///     alone, so application code declaring a package-shaped namespace (extension methods in
    ///     Microsoft.Extensions.DependencyInjection, say) was credited with the package and the
    ///     package was reported as reached by code that never touches it.
    /// </summary>
    private static void EnrichPackageUrls(
        PackageUrlResolver resolver,
        string root,
        List<Method> methods,
        List<Dependency> dependencies,
        List<MethodCalls> methodCalls,
        List<PropertyInfo> properties,
        List<FieldInfo> fields,
        List<EventInfo> events,
        List<ConstructorInfo> constructors,
        CallGraph callGraph,
        List<AssemblyInformation> assemblyInformation,
        List<SourceAssemblyMapping> sourceAssemblyMappings,
        KeptReferences treeBoundAssemblyNames)
    {
        // Registered before the workers start: a framework-bound record with no version of its
        // own is judged against the framework reference the compilations kept for its name.
        resolver.RegisterKeptReferences(treeBoundAssemblyNames);
        // The tree's own names: source methods carry a source signature, the assemblies built
        // from source (and the sibling projects' assemblies a build output copies in) carry an
        // application assembly name, and a call whose target is the application's own code is
        // internal. A type the tree declares in source also gates the syntax-recovered namespace of
        // unresolved targets, which is otherwise the one fact that still maps them to a
        // package: the application declares that type, so it is the application's own code
        // the package would be credited to. The sets are built before the workers start
        // and read-only inside them.
        var treeAssemblyNames = TreeFrameworks.ApplicationAssemblyNames(root);
        var declaredTypes = new HashSet<string>(StringComparer.Ordinal);
        var declaredNamespaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (var method in methods)
        {
            if (method.SourceSignature is not null)
            {
                if (!string.IsNullOrWhiteSpace(method.Namespace))
                {
                    declaredNamespaces.Add(method.Namespace);
                }
                AddDeclaredType(method.Namespace, method.ClassName);
                AddDeclaredTypeName(DeclaringTypeOf(method));
            }
        }
        foreach (var property in properties)
        {
            AddDeclaredType(property.Namespace, property.ClassName);
        }
        foreach (var field in fields)
        {
            AddDeclaredType(field.Namespace, field.ClassName);
        }
        foreach (var @event in events)
        {
            AddDeclaredType(@event.Namespace, @event.ClassName);
        }
        foreach (var constructor in constructors)
        {
            AddDeclaredType(constructor.Namespace, constructor.ClassName);
        }

        // Issue #148: a source record whose bound assembly or module names an assembly the
        // compilation did NOT keep from the tree bound a framework reference, and no package the
        // tree names may be credited with its call. IL records describe code in a tree file, so
        // the check applies to the source evidence kinds only; dependency rows are
        // declarations, not bindings, and keep the package tables.
        bool BoundToTreeOutput(string? assembly, string? module, string? location) => resolver.IsFrameworkBound(assembly, module, location);

        static bool IsSourceEvidence(AnalysisEvidenceKind kind) => kind
            is AnalysisEvidenceKind.SourceRoslynDirect
            or AnalysisEvidenceKind.SourceRoslynSummary
            or AnalysisEvidenceKind.SourceRoslynVirtualCandidate
            or AnalysisEvidenceKind.SourceRoslynDelegateTarget
            or AnalysisEvidenceKind.SourceUnresolved
            or AnalysisEvidenceKind.SourceCandidate;

        ForEachItem(methods, method =>
        {
            method.Purl = IsTreeDeclared(method.Assembly, method.Module, treeAssemblyNames) || method.SourceSignature is not null
                ? null
                : resolver.Resolve(method.Assembly, method.Module, method.SourceSignature ?? method.AssemblySignature, method.Namespace, method.ClassName, method.Path);
        });
        ForEachItem(dependencies, dependency => dependency.Purl = dependency.DeclaredPurl ?? resolver.Resolve(dependency.Assembly, dependency.Module, dependency.Name, dependency.Namespace, null, dependency.Path));
        ForEachItem(methodCalls, call =>
        {
            // A candidate row without a member target (candidates in several assemblies, or a
            // dynamic receiver) credits no package: choosing one would invent reachability.
            if (call.EvidenceKind == AnalysisEvidenceKind.SourceCandidate && IsCandidateWithoutTarget(call.TargetId))
            {
                call.Purl = null;
                return;
            }

            // Unresolved call sites carry no assembly identity, so the first Resolve pass sees
            // only the bare call name. The namespace recovered from syntax (a qualified
            // receiver) is the one fact that still maps to a package, for a namespace the
            // application does not itself declare.
            var treeDeclared = call.IsInternal
                || (call.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved && IsDeclaredType(call.Namespace, call.ClassName));
            var frameworkBound = !treeDeclared && IsSourceEvidence(call.EvidenceKind) && BoundToTreeOutput(call.Assembly, call.Module, call.Path);
            call.Purl = treeDeclared
                ? null
                : resolver.Resolve(call.Assembly, call.Module, call.TargetId ?? call.CalledMethod, call.Namespace, call.ClassName, call.Path, boundToTreeAssembly: frameworkBound);
            if (call.Purl is null && !treeDeclared && !frameworkBound && call.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved && !string.IsNullOrWhiteSpace(call.Namespace))
            {
                call.Purl = resolver.Resolve(namespaceName: call.Namespace, location: call.Path);
            }
            if (!treeDeclared && call.EvidenceKind == AnalysisEvidenceKind.SourceUnresolved)
            {
                call.Purl = WithoutNamespaceGuess(call.Purl, call.Namespace);
            }
        });
        ForEachItem(properties, property => property.Purl = resolver.Resolve(property.Assembly, property.Module, property.TypeFullName, property.Namespace, property.ClassName, property.Path, boundToTreeAssembly: BoundToTreeOutput(property.Assembly, property.Module, property.Path)));
        ForEachItem(fields, field => field.Purl = resolver.Resolve(field.Assembly, field.Module, field.TypeFullName, field.Namespace, field.ClassName, field.Path, boundToTreeAssembly: BoundToTreeOutput(field.Assembly, field.Module, field.Path)));
        ForEachItem(events, @event => @event.Purl = resolver.Resolve(@event.Assembly, @event.Module, @event.TypeFullName, @event.Namespace, @event.ClassName, @event.Path, boundToTreeAssembly: BoundToTreeOutput(@event.Assembly, @event.Module, @event.Path)));
        ForEachItem(constructors, constructor => constructor.Purl = resolver.Resolve(constructor.Assembly, constructor.Module, constructor.Name, constructor.Namespace, constructor.ClassName, constructor.Path, boundToTreeAssembly: BoundToTreeOutput(constructor.Assembly, constructor.Module, constructor.Path)));
        ForEachItem(assemblyInformation, assembly => assembly.Purl = IsTreeDeclared(assembly.Name, null, treeAssemblyNames)
            ? null
            : resolver.Resolve(assembly.Name, assembly.Name, assembly.Name, assembly.Name, assembly.Name));
        // A node is shared by every project that calls it, so it carries the tree-wide answer.
        ForEachItem(callGraph.Nodes, node => node.Purl = NodePurl(node, location: null));

        // In node order, so a repeated id keeps its last node, as before.
        var nodesById = new Dictionary<string, MethodNode>(callGraph.Nodes.Count, StringComparer.Ordinal);
        foreach (var node in callGraph.Nodes)
        {
            nodesById[node.Id] = node;
        }

        // An edge sits at one call site, so its endpoints resolve in that site's project: the
        // version the call binds to there, where the shared node can only carry one. The
        // target's name fallback only runs when the graph holds no node for the target: a node
        // the tree declares carries no purl, and the fallback must not put one back.
        ForEachItem(callGraph.Edges, edge =>
        {
            var scoped = resolver.IsProjectScoped(edge.Path);
            var source = nodesById.GetValueOrDefault(edge.SourceId);
            var target = nodesById.GetValueOrDefault(edge.TargetId);
            edge.SourcePurl = source is null ? null : scoped ? NodePurl(source, edge.Path) : source.Purl;
            var targetPurl = target is null ? null : scoped ? NodePurl(target, edge.Path) : target.Purl;
            if (targetPurl is null && target is null)
            {
                targetPurl = resolver.Resolve(null, null, edge.TargetId, null, edge.TargetName, edge.Path);
            }
            edge.TargetPurl = targetPurl;
        });
        ScopeNodesToTheirCallers(resolver, callGraph, nodesById);
        ForEachItem(sourceAssemblyMappings, mapping => mapping.Purl = resolver.Resolve(mapping.AssemblyName, mapping.ModuleName, mapping.AssemblyId ?? mapping.SourceId, mapping.Namespace, mapping.ClassName, mapping.SourcePath));

        string? NodePurl(MethodNode node, string? location)
        {
            if (IsTreeDeclaredNode(node) || IsCandidateWithoutTarget(node.Id))
            {
                return null;
            }
            // A node whose assembly names something the compilation did not keep from the tree
            // bound a framework reference; the package tables answer only through the restore
            // output's assembly evidence, never through the name fallback (issue #148). A node
            // shared by projects that disagree on the version keeps the tree-wide answer,
            // because the restore evidence is tree-wide too (issue #81).
            var purl = resolver.Resolve(node.Assembly, node.Module, node.Id, node.Namespace, node.ClassName, location, boundToTreeAssembly: BoundToTreeOutput(node.Assembly, node.Module, location))
            // Unresolved-target nodes carry no assembly identity; the namespace recovered from
            // syntax is the one fact that still maps them to a package (same rule as calls).
            ?? (node.Id.StartsWith("Unresolved:", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(node.Namespace) ? resolver.Resolve(namespaceName: node.Namespace, location: location) : null);
            return node.Id.StartsWith("Unresolved:", StringComparison.Ordinal) ? WithoutNamespaceGuess(purl, node.Namespace) : purl;
        }

        // A namespace the tree declares, named by a call whose type the tree does not declare,
        // can still reach a package that owns that namespace, and then the purl carries the
        // package's version. A purl without a version is the resolver's prefix guess for the
        // framework (System.* maps to System.Runtime and the like), which the tree's own
        // declaration of that namespace puts in doubt, so it is not credited.
        string? WithoutNamespaceGuess(string? purl, string? namespaceName) =>
            purl is not null && !purl.Contains('@', StringComparison.Ordinal) && namespaceName is not null && declaredNamespaces.Contains(namespaceName)
                ? null
                : purl;

        bool IsTreeDeclaredNode(MethodNode node) =>
            !node.IsExternal
            || (node.Id.StartsWith("Unresolved:", StringComparison.Ordinal) && IsDeclaredType(node.Namespace, node.ClassName));

        // The type an unresolved call names is the tree's own only when the tree declares that
        // type: a call into a type the tree declares would normally have bound, while a
        // namespace the tree merely shares with a package says nothing about the package's
        // types (declaring one method in Newtonsoft.Json must not hide JsonConvert).
        bool IsDeclaredType(string? namespaceName, string? className) =>
            !string.IsNullOrWhiteSpace(namespaceName) && !string.IsNullOrWhiteSpace(className)
            && declaredTypes.Contains(string.Concat(namespaceName, ".", className));

        void AddDeclaredType(string? namespaceName, string? className)
        {
            if (!string.IsNullOrWhiteSpace(namespaceName) && !string.IsNullOrWhiteSpace(className))
            {
                declaredTypes.Add(string.Concat(namespaceName, ".", className));
            }
        }

        void AddDeclaredTypeName(string? fullName)
        {
            if (!string.IsNullOrWhiteSpace(fullName))
            {
                declaredTypes.Add(fullName);
            }
        }

        // The full name of the (possibly nested) type that declares a source method, read from
        // its source signature ("Ns.Outer.Inner.Run(System.String):System.Void"): a nested
        // type's ClassName is its own name only, but a call spells the whole chain.
        static string? DeclaringTypeOf(Method method)
        {
            var signature = method.SourceSignature;
            var open = signature?.IndexOf('(', StringComparison.Ordinal) ?? -1;
            if (signature is null || open <= 0 || string.IsNullOrEmpty(method.Name))
            {
                return null;
            }
            var head = signature.AsSpan(0, open);
            var generic = head.IndexOf('[');
            if (generic > 0)
            {
                head = head[..generic];
            }
            // A generic method's id carries the arity marker on its name (`Run`1`): without it
            // the declaring type ends before the method name.
            head = GraphIdNormalizer.WithoutArityMarker(head);
            var suffix = "." + method.Name;
            return head.EndsWith(suffix, StringComparison.Ordinal) ? head[..^suffix.Length].ToString() : null;
        }

        static bool IsTreeDeclared(string? assembly, string? module, IReadOnlySet<string> treeAssemblyNames) =>
            ContainsName(assembly, treeAssemblyNames) || ContainsName(module, treeAssemblyNames);

        // An assembly display name ("App, Version=1.0.0.0, ..."), a module name, or a file name
        // ("App.dll") as the simple assembly name.
        static bool ContainsName(string? value, IReadOnlySet<string> treeAssemblyNames)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }
            var comma = value.IndexOf(',', StringComparison.Ordinal);
            var name = (comma >= 0 ? value.AsSpan(0, comma) : value.AsSpan()).Trim();
            if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^4];
            }
            return !name.IsEmpty && treeAssemblyNames.Contains(name.ToString());
        }

        static void ForEachItem<T>(List<T> items, Action<T> enrich)
        {
            const int chunk = 4096;
            DedicatedStack.ForEach("Dosai package urls", Math.Max(1, MaxSymbolAnalysisWorkers), (items.Count + chunk - 1) / chunk, index =>
            {
                var end = Math.Min(items.Count, (index + 1) * chunk);
                for (var item = index * chunk; item < end; item++)
                {
                    enrich(items[item]);
                }
            });
        }
    }

    /// <summary>
    ///     A node every call site of which sits in a project whose package closure is known
    ///     carries those sites' answer instead of the tree-wide one, when they all agree (issue
    ///     #82). The tree-wide tables hold every project's packages: a framework call in a project
    ///     that restores nothing of that name took another project's old package of the same
    ///     assembly name, and the node put it in <c>PackageReachability</c>. A node with no call
    ///     site, a site outside such a project, or sites that disagree keeps the tree-wide answer.
    /// </summary>
    /// <remarks>
    ///     One sequential pass over the edges after their purls are set, one id lookup per edge and
    ///     a per-location memo lookup; the answers depend on edge content only, never on order
    ///     beyond the first-seen value that every agreeing edge repeats.
    /// </remarks>
    private static void ScopeNodesToTheirCallers(PackageUrlResolver resolver, CallGraph callGraph, Dictionary<string, MethodNode> nodesById)
    {
        if (callGraph.Edges.Count == 0)
        {
            return;
        }

        // Per target node: the agreed call-site purl, or Disagreed once any site cannot decide it.
        var sites = new Dictionary<MethodNode, (string? Purl, bool Disagreed)>(ReferenceEqualityComparer.Instance);
        foreach (var edge in callGraph.Edges)
        {
            if (!nodesById.TryGetValue(edge.TargetId, out var target))
            {
                continue;
            }

            ref var state = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(sites, target, out var seen);
            if (state.Disagreed)
            {
                continue;
            }

            if (!resolver.IsClosedProjectScope(edge.Path))
            {
                state = (null, true);
            }
            else if (!seen)
            {
                state = (edge.TargetPurl, false);
            }
            else if (!string.Equals(state.Purl, edge.TargetPurl, StringComparison.Ordinal))
            {
                state = (null, true);
            }
        }

        foreach (var (node, state) in sites)
        {
            if (!state.Disagreed)
            {
                node.Purl = state.Purl;
            }
        }
    }

    private static void MergeCallGraph(CallGraph target, CallGraph source)
    {
        // First-wins node identity, same as the GroupBy/ToDictionary it replaces, without
        // allocating a grouping per node id.
        var nodesById = new Dictionary<string, MethodNode>(target.Nodes.Count, StringComparer.Ordinal);
        foreach (var node in target.Nodes)
        {
            nodesById.TryAdd(node.Id, node);
        }

        foreach (var node in source.Nodes)
        {
            if (!nodesById.TryGetValue(node.Id, out var existingNode))
            {
                target.Nodes.Add(node);
                nodesById[node.Id] = node;
            }
            else
            {
                MergeNodeEvidence(existingNode, node);
            }
        }

        // Struct keys instead of one concatenated string per edge: the merge runs over every
        // edge of both graphs, and at millions of edges the key strings alone were gigabytes.
        var edgeKeys = new HashSet<GraphAssembly.EdgeSiteKey>(target.Edges.Count, GraphAssembly.EdgeSiteKeyComparer.Instance);
        foreach (var edge in target.Edges)
        {
            edgeKeys.Add(GraphAssembly.EdgeSiteKey.FromEdge(edge));
        }

        foreach (var edge in source.Edges)
        {
            if (edgeKeys.Add(GraphAssembly.EdgeSiteKey.FromEdge(edge)))
            {
                target.Edges.Add(edge);
            }
        }

        GraphAssembly.SortNodesInPlace(target.Nodes);
        GraphAssembly.SortEdgesInPlace(target.Edges);
        GraphAssembly.AssignEdgeIds(target.Edges, "e");
    }

    /// <summary>The ids of call-graph nodes that stand for a call with no member target (issue #144): candidates in several assemblies, or a dynamic receiver.</summary>
    internal static bool IsCandidateWithoutTarget(string? id) => id is not null
        && (id.StartsWith("Candidates:", StringComparison.Ordinal) || id.StartsWith("Dynamic:", StringComparison.Ordinal));

    private static AnalysisEvidenceKind ResolveCallEvidenceKind(MethodCalls call)
    {
        if (call.EvidenceKind != AnalysisEvidenceKind.Unknown)
        {
            return call.EvidenceKind;
        }

        return string.Equals(call.Module, "LanguageFrontend", StringComparison.Ordinal)
               || (string.Equals(call.Assembly, "Source", StringComparison.Ordinal) && call.TargetId?.StartsWith("external.", StringComparison.Ordinal) == true)
            ? AnalysisEvidenceKind.LanguageFrontend
            : AnalysisEvidenceKind.Unknown;
    }

    private static AnalysisEvidence CreateDefaultCallEvidence(MethodCalls call, AnalysisEvidenceKind evidenceKind) => new()
    {
        Kind = evidenceKind,
        Source = evidenceKind switch
        {
            AnalysisEvidenceKind.SourceRoslynDirect => "roslyn-source",
            AnalysisEvidenceKind.SourceUnresolved => "roslyn-source-unresolved",
            AnalysisEvidenceKind.SourceCandidate => "roslyn-source-candidate",
            AnalysisEvidenceKind.LanguageFrontend => "language-frontend",
            _ => "unknown"
        },
        Description = evidenceKind switch
        {
            AnalysisEvidenceKind.SourceRoslynDirect => "Call edge discovered from source semantic operations.",
            AnalysisEvidenceKind.SourceUnresolved => "Call site discovered from syntax; the target assembly was not available to the compilation.",
            AnalysisEvidenceKind.SourceCandidate => "Call site that did not bind cleanly; the target is one of the candidates Roslyn named for it.",
            AnalysisEvidenceKind.LanguageFrontend => "Call edge discovered from language frontend source scanning.",
            _ => "Call edge discovered without producer-specific evidence metadata."
        },
        FileName = call.FileName,
        LineNumber = call.LineNumber,
        ColumnNumber = call.ColumnNumber
    };

    private static void MergeNodeEvidence(MethodNode target, MethodNode source)
    {
        foreach (var evidence in source.Evidence)
        {
            if (!target.Evidence.Any(item => item.Kind == evidence.Kind && item.Source == evidence.Source && item.FileName == evidence.FileName && item.LineNumber == evidence.LineNumber && item.ColumnNumber == evidence.ColumnNumber))
            {
                target.Evidence.Add(evidence);
            }
        }

        if (source.Identity is null)
        {
            return;
        }

        if (target.Identity is null)
        {
            target.Identity = CloneMethodIdentity(source.Identity);
            return;
        }

        MergeMethodIdentity(target.Identity, source.Identity);
    }

    private static MethodIdentity CloneMethodIdentity(MethodIdentity identity) => new()
    {
        Id = identity.Id,
        SourceSignature = identity.SourceSignature,
        AssemblySignature = identity.AssemblySignature,
        Symbol = identity.Symbol,
        AssemblyName = identity.AssemblyName,
        ModuleName = identity.ModuleName,
        Namespace = identity.Namespace,
        ClassName = identity.ClassName,
        MethodName = identity.MethodName,
        MetadataToken = identity.MetadataToken,
        Purl = identity.Purl,
        Evidence = identity.Evidence.Distinct().ToList()
    };

    private static void MergeMethodIdentity(MethodIdentity target, MethodIdentity source)
    {
        target.Id = FirstNonBlank(target.Id, source.Id);
        target.SourceSignature = FirstNonBlank(target.SourceSignature, source.SourceSignature);
        target.AssemblySignature = FirstNonBlank(target.AssemblySignature, source.AssemblySignature);
        target.Symbol = FirstNonBlank(target.Symbol, source.Symbol);
        target.AssemblyName = FirstNonBlank(target.AssemblyName, source.AssemblyName);
        target.ModuleName = FirstNonBlank(target.ModuleName, source.ModuleName);
        target.Namespace = FirstNonBlank(target.Namespace, source.Namespace);
        target.ClassName = FirstNonBlank(target.ClassName, source.ClassName);
        target.MethodName = FirstNonBlank(target.MethodName, source.MethodName);
        if (target.MetadataToken == 0) target.MetadataToken = source.MetadataToken;
        target.Purl = FirstNonBlank(target.Purl, source.Purl);
        foreach (var evidenceKind in source.Evidence.Where(kind => !target.Evidence.Contains(kind)))
        {
            target.Evidence.Add(evidenceKind);
        }
    }

    private static string? FirstNonBlank(string? preferred, string? fallback) => string.IsNullOrWhiteSpace(preferred) ? fallback : preferred;

    /// <summary>
    ///     Moves the endpoints of call sites in <c>.razor</c> and <c>.cshtml</c> templates (issue
    ///     #98) onto the source graph's node for the same member. Those sites come from a build the
    ///     method inventory did not map, so a call from a template into a <c>.cs</c> file named the
    ///     member as IL renders it (<c>get_Total():System.Decimal</c>) beside the source node
    ///     (<c>get_Total():decimal</c>), and the template did not reach it. Matching goes by
    ///     <see cref="GraphIdNormalizer.SignatureKey" />, and a key that names two source nodes maps
    ///     nothing. Only template sites move: every other IL site keeps the ids it had. A node the
    ///     move leaves unnamed is dropped unless the inventory listed it.
    /// </summary>
    internal static void NormalizeTemplateCallsToSourceIds(List<MethodCalls> assemblyMethodCalls, CallGraph assemblyCallGraph, CallGraph sourceCallGraph)
    {
        if (!assemblyMethodCalls.Any(call => RazorBuilds.IsTemplate(call.Path)))
        {
            return;
        }

        var sourceIdByKey = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var node in sourceCallGraph.Nodes)
        {
            var key = GraphIdNormalizer.SignatureKey(node.Id);
            if (!sourceIdByKey.TryAdd(key, node.Id) && !string.Equals(sourceIdByKey[key], node.Id, StringComparison.Ordinal))
            {
                sourceIdByKey[key] = null;
            }
        }

        var moved = new HashSet<string>(StringComparer.Ordinal);
        string Resolve(string id)
        {
            if (sourceIdByKey.TryGetValue(GraphIdNormalizer.SignatureKey(id), out var sourceId) && sourceId is not null && !string.Equals(sourceId, id, StringComparison.Ordinal))
            {
                moved.Add(id);
                return sourceId;
            }

            return id;
        }

        foreach (var call in assemblyMethodCalls.Where(call => RazorBuilds.IsTemplate(call.Path)))
        {
            call.SourceId = call.SourceId is null ? null : Resolve(call.SourceId);
            call.TargetId = call.TargetId is null ? null : Resolve(call.TargetId);
        }

        foreach (var edge in assemblyCallGraph.Edges.Where(edge => RazorBuilds.IsTemplate(edge.Path)))
        {
            edge.SourceId = Resolve(edge.SourceId);
            edge.TargetId = Resolve(edge.TargetId);
        }

        if (moved.Count == 0)
        {
            return;
        }

        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edge in assemblyCallGraph.Edges)
        {
            named.Add(edge.SourceId);
            named.Add(edge.TargetId);
        }

        foreach (var call in assemblyMethodCalls)
        {
            if (call.SourceId is not null) named.Add(call.SourceId);
            if (call.TargetId is not null) named.Add(call.TargetId);
        }

        assemblyCallGraph.Nodes.RemoveAll(node => moved.Contains(node.Id) && !named.Contains(node.Id)
            && !node.Evidence.Any(evidence => evidence.Kind == AnalysisEvidenceKind.AssemblyReflection));
    }

    internal static void NormalizeAssemblyGraphToSourceIds(List<MethodCalls> assemblyMethodCalls, CallGraph assemblyCallGraph, List<SourceAssemblyMapping> sourceAssemblyMappings)
    {
        var sourceIdByAssemblyId = sourceAssemblyMappings
            .Where(mapping => mapping.IsMapped && !string.IsNullOrWhiteSpace(mapping.SourceId) && !string.IsNullOrWhiteSpace(mapping.AssemblyId))
            .GroupBy(mapping => mapping.AssemblyId!, StringComparer.Ordinal)
            .ToDictionary(group => group.First().AssemblyId!, group => group.First().SourceId!, StringComparer.Ordinal);
        if (sourceIdByAssemblyId.Count == 0)
        {
            return;
        }

        // Instantiated-generic assembly ids (Method<args>) never match a source id exactly:
        // the instantiation rewrites parameter types too. Index the mapped methods' identity
        // (declaring type, member name, normalized parameters) so an instantiated IL id
        // normalizes onto the source original-definition node of the member it names, keeping
        // the instantiation as metadata. Identities that several mapped methods share stay
        // unmapped: the fallback must not hand a call to one overload of a name to another
        // (issue #168), so the first mapping no longer wins by TryAdd. A method-spec call binds
        // a member of exactly the arity its member name instantiates (`Run<int>` holds one), and
        // a mapped source id spells that arity on a generic member's name (Run`1), so a mapped
        // member of another arity cannot be the called one and the id stays unmapped.
        var sourceIdByMethodIdentity = new Dictionary<string, string>(StringComparer.Ordinal);
        var ambiguousMethodIdentities = new HashSet<string>(StringComparer.Ordinal);
        // The arguments-keeping twin of the identity key: two overloads the stripping key
        // merges (`Mix(string, List<int>)` and `Mix(string, List<int[]>)` both key to
        // `Mix(string, List)`) separate here, so a call the primary key rightly refuses
        // can still land on the overload its concrete arguments name.
        var sourceIdByExactIdentity = new Dictionary<string, string>(StringComparer.Ordinal);
        var ambiguousExactIdentities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mapping in sourceAssemblyMappings)
        {
            if (!mapping.IsMapped || string.IsNullOrWhiteSpace(mapping.SourceId) || string.IsNullOrWhiteSpace(mapping.AssemblyId))
            {
                continue;
            }

            // Every mapped row claims its identity, rows that share an assembly id included: two
            // rows with one assembly id but different source methods (a source member matched by
            // name onto another member's row) must refuse the identity, which the
            // per-assembly-id dictionary above would hide by keeping only the first row.
            ClaimIdentity(GraphIdNormalizer.MethodIdentityKey(mapping.AssemblyId!), mapping.SourceId!, sourceIdByMethodIdentity, ambiguousMethodIdentities);
            ClaimIdentity(GraphIdNormalizer.MethodIdentityKeyKeepingArguments(mapping.SourceId!), mapping.SourceId!, sourceIdByExactIdentity, ambiguousExactIdentities);
            ClaimIdentity(GraphIdNormalizer.MethodIdentityKeyKeepingArguments(mapping.AssemblyId!), mapping.SourceId!, sourceIdByExactIdentity, ambiguousExactIdentities);
        }

        string? Resolve(string id)
        {
            if (sourceIdByAssemblyId.TryGetValue(id, out var exact))
            {
                return exact;
            }

            if (!GraphIdNormalizer.HasGenericInstantiation(id))
            {
                return null;
            }

            var identity = GraphIdNormalizer.MethodIdentityKey(id);
            if (!ambiguousMethodIdentities.Contains(identity)
                && sourceIdByMethodIdentity.TryGetValue(identity, out var byIdentity)
                && MemberArityMatches(id, byIdentity))
            {
                return byIdentity;
            }

            var exactIdentity = GraphIdNormalizer.MethodIdentityKeyKeepingArguments(id);
            if (!ambiguousExactIdentities.Contains(exactIdentity)
                && sourceIdByExactIdentity.TryGetValue(exactIdentity, out var byExactIdentity)
                && MemberArityMatches(id, byExactIdentity))
            {
                return byExactIdentity;
            }

            return null;
        }

        // A mapped source id spells the arity marker on a generic member's name (Run`1) and spells
        // none on a non-generic one, so an id whose member name instantiates another arity names
        // another member.
        static bool MemberArityMatches(string id, string sourceId) =>
            GraphIdNormalizer.MemberGenericArity(id) is not { } arity || arity == GraphIdNormalizer.MemberNameArity(sourceId);

        static void ClaimIdentity(string identity, string sourceId, Dictionary<string, string> map, HashSet<string> ambiguous)
        {
            if (map.TryGetValue(identity, out var claimed))
            {
                if (!string.Equals(claimed, sourceId, StringComparison.Ordinal))
                {
                    ambiguous.Add(identity);
                }
            }
            else
            {
                map.Add(identity, sourceId);
            }
        }

        foreach (var call in assemblyMethodCalls)
        {
            if (call.SourceId is not null && Resolve(call.SourceId) is { } sourceId)
            {
                call.SourceId = sourceId;
            }
            if (call.TargetId is not null && Resolve(call.TargetId) is { } targetId)
            {
                call.TargetId = targetId;
            }
        }

        foreach (var edge in assemblyCallGraph.Edges)
        {
            if (Resolve(edge.SourceId) is { } edgeSourceId)
            {
                edge.SourceId = edgeSourceId;
            }
            if (Resolve(edge.TargetId) is { } edgeTargetId)
            {
                edge.TargetId = edgeTargetId;
            }
        }

        var normalizedNodes = new Dictionary<string, MethodNode>(StringComparer.Ordinal);
        foreach (var node in assemblyCallGraph.Nodes)
        {
            var originalNodeId = node.Id;
            var mappedSourceId = Resolve(originalNodeId);
            var normalizedId = mappedSourceId ?? originalNodeId;
            if (!normalizedNodes.TryGetValue(normalizedId, out var existing))
            {
                node.Id = normalizedId;
                if (node.Identity is not null)
                {
                    node.Identity.Id = normalizedId;
                    if (mappedSourceId is not null)
                    {
                        node.Identity.SourceSignature ??= normalizedId;
                        node.Identity.Symbol = normalizedId;
                    }
                }

                // The original instantiated id survives as metadata when normalization kept
                // an instantiated-generic IL node id or merged it onto a source definition.
                node.GenericInstantiation = GraphIdNormalizer.HasGenericInstantiation(originalNodeId) ? originalNodeId : null;
                normalizedNodes[normalizedId] = node;
                continue;
            }

            if (existing.GenericInstantiation is null && GraphIdNormalizer.HasGenericInstantiation(originalNodeId))
            {
                existing.GenericInstantiation = originalNodeId;
            }

            foreach (var evidence in node.Evidence)
            {
                if (!existing.Evidence.Any(item => item.Kind == evidence.Kind && item.Source == evidence.Source && item.FileName == evidence.FileName && item.LineNumber == evidence.LineNumber && item.ColumnNumber == evidence.ColumnNumber))
                {
                    existing.Evidence.Add(evidence);
                }
            }
            if (existing.Identity is not null && node.Identity is not null)
            {
                foreach (var evidenceKind in node.Identity.Evidence.Where(kind => !existing.Identity.Evidence.Contains(kind)))
                {
                    existing.Identity.Evidence.Add(evidenceKind);
                }
                existing.Identity.AssemblySignature ??= node.Identity.AssemblySignature;
                existing.Identity.Purl ??= node.Identity.Purl;
            }
        }

        var normalizedNodeList = normalizedNodes.Values.ToList();
        GraphAssembly.SortNodesInPlace(normalizedNodeList);
        assemblyCallGraph.Nodes = normalizedNodeList;
    }

    private static void EnrichMethodIdentities(List<Method> methods, CallGraph callGraph, bool sourceMode)
    {
        var methodIdentityById = new Dictionary<string, MethodIdentity>(StringComparer.Ordinal);
        foreach (var method in methods)
        {
            var evidenceKind = !string.IsNullOrWhiteSpace(method.SourceSignature)
                ? AnalysisEvidenceKind.SourceRoslynDirect
                : AnalysisEvidenceKind.AssemblyReflection;
            if (sourceMode && evidenceKind == AnalysisEvidenceKind.AssemblyReflection)
            {
                continue;
            }
            method.Identity = MethodIdentityFactory.FromMethod(method, evidenceKind);
            method.Identity.Purl = method.Purl;
            method.Evidence.Add(new AnalysisEvidence
            {
                Kind = evidenceKind,
                Source = evidenceKind == AnalysisEvidenceKind.SourceRoslynDirect ? "roslyn-source" : "assembly-metadata",
                Description = evidenceKind == AnalysisEvidenceKind.SourceRoslynDirect ? "Method discovered from source semantics." : "Method discovered from assembly metadata.",
                FileName = method.FileName,
                LineNumber = method.LineNumber,
                ColumnNumber = method.ColumnNumber
            });
            if (!string.IsNullOrWhiteSpace(method.Identity.Id)) methodIdentityById.TryAdd(method.Identity.Id!, method.Identity);
            if (!string.IsNullOrWhiteSpace(method.SourceSignature)) methodIdentityById.TryAdd(method.SourceSignature!, method.Identity);
            if (!string.IsNullOrWhiteSpace(method.AssemblySignature)) methodIdentityById.TryAdd(method.AssemblySignature!, method.Identity);
        }

        foreach (var node in callGraph.Nodes)
        {
            var existingIdentity = node.Identity;
            var existingEvidenceKinds = node.Identity?.Evidence.ToList() ?? [];
            existingEvidenceKinds.AddRange(node.Evidence.Select(evidence => evidence.Kind));
            if (!methodIdentityById.TryGetValue(node.Id, out var identity))
            {
                // Unresolved-target nodes keep the weakest evidence kind; summary evidence
                // would claim binding that never happened and mask the degraded analysis.
                var evidenceKind = node.IsExternal
                    ? node.Id.StartsWith("Unresolved:", StringComparison.Ordinal) ? AnalysisEvidenceKind.SourceUnresolved
                    : IsCandidateWithoutTarget(node.Id) ? AnalysisEvidenceKind.SourceCandidate
                    : AnalysisEvidenceKind.ExternalSummary
                    : AnalysisEvidenceKind.Unknown;
                identity = MethodIdentityFactory.FromParts(node.Id, null, node.Id, node.Id, node.Assembly, node.Module, node.Namespace, node.ClassName, node.Name, 0, node.Purl, evidenceKind);
            }
            var mergedIdentity = CloneMethodIdentity(identity);
            if (existingIdentity is not null)
            {
                MergeMethodIdentity(mergedIdentity, existingIdentity);
            }
            foreach (var evidenceKind in existingEvidenceKinds.Where(kind => !mergedIdentity.Evidence.Contains(kind)))
            {
                mergedIdentity.Evidence.Add(evidenceKind);
            }
            node.Identity = mergedIdentity;
            node.Identity.Purl ??= node.Purl;
            if (node.Evidence.Count == 0)
            {
                node.Evidence.Add(new AnalysisEvidence
                {
                    Kind = identity.Evidence.FirstOrDefault(),
                    Source = identity.Evidence.Contains(AnalysisEvidenceKind.SourceRoslynDirect) ? "roslyn-source" : identity.Evidence.Contains(AnalysisEvidenceKind.AssemblyReflection) ? "assembly-metadata" : "callgraph",
                    Description = "Call graph method node identity evidence.",
                    FileName = node.FileName,
                    LineNumber = node.LineNumber,
                    ColumnNumber = node.ColumnNumber
                });
            }
        }
    }
    
    /// <summary>
    /// Checks if a DLL is a managed .NET assembly by inspecting its PE header.
    /// This avoids trying to load native DLLs, which would throw a BadImageFormatException.
    /// </summary>
    /// <param name="filePath">The path to the DLL file.</param>
    /// <returns>True if the file is a managed assembly, false otherwise.</returns>
    private static bool IsManagedAssembly(string filePath)
    {
        try
        {
            // FileShare.Delete matches the other metadata readers: probing a file must never
            // stop the owning build from replacing or deleting it. The confined open refuses
            // a tree file whose resolved location leaves the tree, and never blocks on a FIFO.
            using var fs = SafeFileRead.OpenRead(filePath);
            using var peReader = new PEReader(fs);
            return peReader is { HasMetadata: true, PEHeaders.CorHeader: not null };
        }
        catch
        {
            return false;
        }
    }
    
    /// <summary>
    ///     Shared-framework directories to probe for an inspected assembly's framework
    ///     references, ordered so the running runtime's own version is tried first and the
    ///     remaining installed versions newest-first.
    /// </summary>
    private static List<string> GetSharedFrameworkProbingPaths(string? path = null)
        => GetSharedFrameworkProbingPaths(
            System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(),
            GetDotnetSharedRuntimePaths(),
            path,
            ReadRuntimeConfigFrameworks);

    /// <summary>
    ///     The framework names and versions a tree's <c>*.runtimeconfig.json</c> files declare,
    ///     for dependency probing of built output (issue #74): a built ASP.NET Core or desktop
    ///     app names Microsoft.AspNetCore.App / Microsoft.WindowsDesktop.App, whose assemblies
    ///     the inspected libraries reference.
    /// </summary>
    private static List<(string Name, string Version)> ReadRuntimeConfigFrameworks(string path)
    {
        var frameworks = new List<(string Name, string Version)>();
        try
        {
            var root = Directory.Exists(path) ? path : Path.GetDirectoryName(path!);
            if (string.IsNullOrEmpty(root))
            {
                return frameworks;
            }

            foreach (var runtimeConfig in SafeFileRead.EnumerateTreeFiles(root, "*.runtimeconfig.json"))
            {
                if (PathSegments.IsUnderNodeModules(root, runtimeConfig) || !SafeFileRead.TryReadAllText(runtimeConfig, out var content))
                {
                    continue;
                }

                using var document = System.Text.Json.JsonDocument.Parse(content);
                if (!document.RootElement.TryGetProperty("runtimeOptions", out var runtimeOptions) || runtimeOptions.ValueKind != System.Text.Json.JsonValueKind.Object)
                {
                    continue;
                }

                if (!runtimeOptions.TryGetProperty("frameworks", out var declared) || declared.ValueKind != System.Text.Json.JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var framework in declared.EnumerateArray())
                {
                    if (framework.ValueKind == System.Text.Json.JsonValueKind.Object
                        && framework.TryGetProperty("name", out var name) && name.ValueKind == System.Text.Json.JsonValueKind.String
                        && framework.TryGetProperty("version", out var version) && version.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        frameworks.Add((name.GetString() ?? string.Empty, version.GetString() ?? string.Empty));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        {
            // Probing falls back to the installed frameworks.
        }

        return frameworks;
    }

    /// <summary>
    ///     Testable core of <see cref="GetSharedFrameworkProbingPaths" />: the runtime
    ///     directory and the shared roots reported by <c>dotnet --list-runtimes</c> are
    ///     supplied by the caller.
    /// </summary>
    /// <remarks>
    ///     Order is correctness, not a preference. These directories all contain a
    ///     `System.Runtime.dll`, one per installed framework version, and probing stops at the
    ///     first hit. Enumerating them in directory order meant the oldest installed framework
    ///     usually won, so types referencing anything newer failed to load and were dropped from
    ///     the inventory with only a warning - a machine with .NET 10 and 11 side by side
    ///     silently lost every C# 15 union type, because unions implement
    ///     `System.Runtime.CompilerServices.IUnion`, which exists only in 11's `System.Runtime`.
    ///     Newest-first resolves references from a superset framework instead, and the running
    ///     runtime leads because it is the one version guaranteed to be loadable in-process.
    /// </remarks>
    internal static List<string> GetSharedFrameworkProbingPaths(string runtimeDir, IEnumerable<string> dotnetSharedRuntimePaths, string? path = null, Func<string, List<(string Name, string Version)>>? readRuntimeConfigFrameworks = null)
    {
        var sharedRoots = new HashSet<string>(StringComparer.Ordinal);
        var runningSharedRoot = Path.GetFullPath(Path.Combine(runtimeDir, "..", ".."));
        if (Directory.Exists(runningSharedRoot))
        {
            sharedRoots.Add(runningSharedRoot);
        }

        foreach (var sharedRoot in dotnetSharedRuntimePaths.Where(Directory.Exists))
        {
            sharedRoots.Add(sharedRoot);
        }

        var versionDirectories = new List<string>();
        foreach (var frameworkRoot in from sharedRoot in sharedRoots
                 from frameworkName in new[] { "Microsoft.NETCore.App", "Microsoft.AspNetCore.App" }
                 select Path.Combine(sharedRoot, frameworkName))
        {
            if (Directory.Exists(frameworkRoot))
            {
                versionDirectories.AddRange(Directory.GetDirectories(frameworkRoot));
            }
        }

        // Frameworks the analyzed tree's runtimeconfig files name (issue #74): the exact named
        // version is probed when installed, otherwise every installed version of that framework
        // joins the candidate list and the ordering pass below picks the newest. These
        // frameworks carry no System.Runtime of their own, so they are not subject to the
        // running-version floor that the base framework's directories are filtered by.
        var runtimeConfigExactDirectories = new HashSet<string>(StringComparer.Ordinal);
        if (path is not null && readRuntimeConfigFrameworks is not null)
        {
            foreach (var (name, version) in readRuntimeConfigFrameworks(path))
            {
                // Both values are tree content (the runtimeconfig sits in the analyzed tree) and
                // join each shared root as one segment: a rooted or traversing name or version
                // would make any directory with the layout a probing directory, and the probing
                // opens whatever file is found there. Skip them; probing falls back to the
                // installed frameworks.
                if (!PathSegments.IsSafeFrameworkName(name) || !PathSegments.IsSafeNuGetVersion(version))
                {
                    continue;
                }

                foreach (var sharedRoot in sharedRoots)
                {
                    var frameworkRoot = Path.Combine(sharedRoot, name);
                    if (!Directory.Exists(frameworkRoot))
                    {
                        continue;
                    }

                    var exact = Path.Combine(frameworkRoot, version);
                    if (Directory.Exists(exact))
                    {
                        runtimeConfigExactDirectories.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(exact)));
                    }
                    else
                    {
                        versionDirectories.AddRange(Directory.GetDirectories(frameworkRoot));
                    }
                }
            }

            foreach (var exact in runtimeConfigExactDirectories)
            {
                versionDirectories.Add(exact);
            }
        }

        // A self-contained deployment has no shared/<framework>/<version> layout: the runtime
        // sits directly in the application directory, and the `dotnet` resolved from PATH may
        // belong to an older machine install whose System.Runtime would then shadow the
        // bundled one (a self-contained .NET 11 dosai on a .NET 10-only machine loses every
        // C# 15 union type this way). When the runtime directory is itself a framework
        // directory, probe it too; for a framework-dependent install this is the running
        // version directory, which the ordering below already ranks first, so the duplicate
        // is harmless.
        if (File.Exists(Path.Combine(runtimeDir, "System.Runtime.dll")))
        {
            versionDirectories.Add(runtimeDir);
        }

        var runningVersionDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runtimeDir));
        var runningVersion = Environment.Version;
        return versionDirectories
            .Select(directory => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)))
            .Distinct(StringComparer.Ordinal)
            // A shared framework older than the running runtime is never a useful probe: its
            // System.Runtime shadows the one hosting this process and drops types the running
            // runtime understands. A single-file self-contained build keeps the bundled runtime
            // inside the executable (no loose System.Runtime.dll anywhere), and skipping the
            // older installs lets probing miss so the loader falls back to the Default context's
            // already-loaded bundled assemblies instead. The running directory itself is exempt:
            // a self-contained app directory is not named after a framework version.
            .Where(directory => string.Equals(directory, runningVersionDirectory, StringComparison.Ordinal)
                                || !IsNetCoreAppDirectory(directory)
                                || ParseFrameworkVersion(Path.GetFileName(directory)).Version >= runningVersion)
            .OrderByDescending(directory => string.Equals(directory, runningVersionDirectory, StringComparison.Ordinal))
            .ThenByDescending(directory => runtimeConfigExactDirectories.Contains(directory))
            .ThenByDescending(directory => ParseFrameworkVersion(Path.GetFileName(directory)))
            .ThenBy(directory => directory, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    ///     Version of a shared-framework directory name such as "11.0.0" or
    ///     "11.0.0-rc.1.26425.128". A prerelease sorts below the matching release, and an
    ///     unparseable name sorts last so it never displaces a known version.
    /// </summary>
    private static (Version Version, bool IsRelease) ParseFrameworkVersion(string directoryName)
    {
        var separatorIndex = directoryName.IndexOf('-', StringComparison.Ordinal);
        var numericPart = separatorIndex < 0 ? directoryName : directoryName[..separatorIndex];
        return Version.TryParse(numericPart, out var version)
            ? (version, separatorIndex < 0)
            : (new Version(0, 0), false);
    }

    /// <summary>True when the directory is a Microsoft.NETCore.App version directory, whose System.Runtime can shadow the running runtime's; other shared frameworks carry none.</summary>
    private static bool IsNetCoreAppDirectory(string directory)
        => directory.Contains($"{Path.DirectorySeparatorChar}Microsoft.NETCore.App{Path.DirectorySeparatorChar}", StringComparison.Ordinal);

    private static readonly Lazy<HashSet<string>> DotnetSharedRuntimeRoots = new(ListDotnetSharedRuntimeRoots, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    ///     The shared roots (<c>.../dotnet/shared</c>) of every installed .NET runtime, from
    ///     <c>dotnet --list-runtimes</c>, run once per process.
    /// </summary>
    internal static IReadOnlyCollection<string> GetDotnetSharedRuntimeRoots() => DotnetSharedRuntimeRoots.Value;

    private static HashSet<string> GetDotnetSharedRuntimePaths() => DotnetSharedRuntimeRoots.Value;

    /// <summary>
    /// Discovers the paths of all installed .NET shared runtimes (like Microsoft.NETCore.App
    /// and Microsoft.AspNetCore.App) by executing 'dotnet --list-runtimes'. The executable is
    /// resolved to an absolute path first (SafeProcess.ResolveDotnet): a bare "dotnet" would
    /// let the scanned tree supply one through a PATH entry. The probe runs once per process
    /// across every tree, so no single scan root applies; instead the resolution refuses every
    /// location a tree can plant an executable in: the current working directory, the root of
    /// the analysis that triggered the probe, and the MCP server's confinement root, each with
    /// its repository root (the nearest ancestor holding .git, .hg or .svn), plus every PATH or
    /// DOTNET_ROOT entry with a node_modules segment (SafeProcess.ProbeExcludedRoots).
    /// Relative PATH entries are still rejected, and the child runs from a neutral directory,
    /// so no working-directory lookup can resolve into a tree being scanned either.
    /// </summary>
    /// <returns>A HashSet of directory paths containing the shared runtime assemblies.</returns>
    private static HashSet<string> ListDotnetSharedRuntimeRoots()
    {
        var runtimePaths = new HashSet<string>();
        try
        {
            var dotnet = SafeProcess.ResolveDotnet(SafeProcess.ProbeExcludedRoots());
            if (dotnet is null)
            {
                DebugLog.Log("'dotnet --list-runtimes' unavailable: no absolute dotnet executable resolved from DOTNET_HOST_PATH, DOTNET_ROOT or PATH; installed shared frameworks are not probed.");
                return runtimePaths;
            }
            using var process = new Process();
            process.StartInfo = new ProcessStartInfo
            {
                FileName = dotnet,
                Arguments = "--list-runtimes",
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                // The temp directory keeps any working-directory lookup away from a scanned
                // tree; an unwritable temp falls back to the current directory as before.
                WorkingDirectory = SafeProcess.NeutralWorkingDirectory() ?? string.Empty,
            };

            process.Start();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();

            // The output format is like: Microsoft.NETCore.App 7.0.14 [/usr/local/share/dotnet/shared/Microsoft.NETCore.App]
            var matches = Regex.Matches(output, @"\[(.*?)\]");
            foreach (Match match in matches)
            {
                if (match.Groups.Count <= 1) continue;
                var runtimeDir = Path.GetDirectoryName(match.Groups[1].Value);
                if (runtimeDir is not null && Directory.Exists(runtimeDir))
                {
                    runtimePaths.Add(runtimeDir);
                }
            }
        }
        catch (Exception ex)
        {
            // Not an error: a self-contained Dosai runs with no `dotnet` on PATH by design and
            // references its bundled runtime (FrameworkReferences). This used to print a red
            // "Error:" line to stdout on every such run, into the same stream a caller may be
            // reading JSON from.
            DebugLog.Log($"'dotnet --list-runtimes' unavailable, installed shared frameworks are not probed: {ex.Message}");
        }
        return runtimePaths;
    }
    
    /// <summary>
    /// Get all assembly information for the given path to assembly or directory of assemblies
    /// </summary>
    /// <param name="path">Filesystem path to assembly file or directory containing assembly files</param>
    /// <returns>List of assembly information</returns>
    private static List<AssemblyInformation> GetAssemblyInformation(string path)
    {
        var assembliesToInspect = AssemblyScope.ScopeApplicationAssemblies(path, GetFilesToInspect(path, Constants.AssemblyExtension, Constants.ExeExtension), message => Console.Error.WriteLine($"Warning: {message}"));
        List<AssemblyInformation> assemblyInformation = [];
        List<string> failedAssemblies = [];

        foreach(var assemblyFilePath in assembliesToInspect)
        {
            try
            {
                var fileName = Path.GetFileNameWithoutExtension(assemblyFilePath);

                if (assemblyInformation.Exists(item => item.Name == fileName))
                {
                    continue;
                }

                var assemblyInfo = new AssemblyInformation
                {
                    Name = fileName,
                    Version = ReadFileVersion(assemblyFilePath)
                };

                assemblyInformation.Add(assemblyInfo);
            }
            catch (Exception e) when (e is FileLoadException || e is FileNotFoundException || e is BadImageFormatException)
            {
                failedAssemblies.Add(assemblyFilePath);
            }
            catch (Exception e)
            {
                Console.WriteLine($"Unable to process {assemblyFilePath} due to: {e.Message}");
            }
        }

        return assemblyInformation;
    }

    /// <summary>The four-part file version of an assembly, or 0.0.0.0 when it has none.</summary>
    private static string ReadFileVersion(string assemblyFilePath)
    {
        // FileVersionInfo has no handle form, so it would open the file by path and
        // block on a special file. While a confinement scope is active the version
        // resource is skipped (the inventory keeps the assembly's metadata version
        // elsewhere); outside confinement the path-based read stays as it was, since
        // the tree walk above already placed the file.
        if (SafeFileRead.CurrentConfinedRoot is not null || !File.Exists(assemblyFilePath))
        {
            return "0.0.0.0";
        }

        var info = FileVersionInfo.GetVersionInfo(assemblyFilePath);

        // Outside Windows .NET reads the file version from AssemblyFileVersionAttribute alone. Without
        // that attribute the compiler writes the assembly version as the file version, and .NET
        // still reports that one as the product version.
        return string.IsNullOrEmpty(info.FileVersion)
            ? $"{info.ProductMajorPart}.{info.ProductMinorPart}.{info.ProductBuildPart}.{info.ProductPrivatePart}"
            : $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
    }

    /// <summary>
    /// Get all assembly methods for the given path to assembly or directory of assemblies
    /// </summary>
    /// <param name="path">Filesystem path to assembly file or directory containing assembly files</param>
    /// <returns>List of assembly methods</returns>
    /// <remarks>
    ///     Runs on a dedicated thread with <see cref="DedicatedStack.AnalysisStackSize" /> of stack.
    ///     The runtime type loader resolves a type's base chain recursively, and when a base
    ///     type fails to load - a build-output assembly whose dependency is not shipped next to
    ///     it - native exception handling amplifies the stack used per level
    ///     (dotnet/runtime#131679). On the default main-thread stack (1 MB on Windows, 8 MB on
    ///     Linux and macOS) a deep enough hierarchy overflows inside <c>Assembly.GetTypes()</c>,
    ///     which terminates the process: a stack overflow cannot be caught. The larger stack
    ///     leaves the loader and its output untouched and moves that limit far beyond the
    ///     hierarchy depth of real libraries.
    /// </remarks>
    private static List<Method> GetAssemblyMethods(string path, ICollection<string> diagnostics)
        => DedicatedStack.Run("Dosai assembly inspection", () => InspectAssemblyMethods(path, diagnostics));

    /// <summary>
    ///     What one copy of an assembly gave the inventory. Filled in place, so a read that fails
    ///     part-way keeps the members already added, as the inspection loop always did.
    /// </summary>
    private sealed class AssemblyRead(string filePath)
    {
        public string FilePath { get; } = filePath;
        public List<Method> Methods { get; } = [];
        public List<string> Warnings { get; } = [];
        public bool Complete { get; set; } = true;

        /// <summary>The identity to mark done: set once the first type is read.</summary>
        public string? Identity { get; set; }

        /// <summary>Whether the assembly loaded but the read added no member.</summary>
        public bool EmptyRead { get; set; }

        /// <summary>Simple names of the referenced assemblies the load could not find.</summary>
        public HashSet<string> MissingReferences { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void NoteMissing(Exception? exception)
        {
            var missing = exception switch
            {
                FileNotFoundException notFound => notFound.FileName,
                FileLoadException notLoaded => notLoaded.FileName,
                _ => null
            };
            if (missing is not null)
            {
                try
                {
                    if (new AssemblyName(missing).Name is { Length: > 0 } name)
                    {
                        MissingReferences.Add(name);
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or FileLoadException)
                {
                }
            }
        }
    }

    private static List<Method> InspectAssemblyMethods(string path, ICollection<string> diagnostics)
    {
        var candidateAssemblies = GetFilesToInspect(path, Constants.AssemblyExtension, Constants.ExeExtension);
        var scope = AssemblyScope.Scope(path, candidateAssemblies, message => Console.Error.WriteLine($"Warning: {message}"));
        var assembliesToInspect = scope.Assemblies;
        if (scope.Diagnostic is { } scopeDiagnostic)
        {
            diagnostics.Add(scopeDiagnostic);
        }

        if (DebugLog.Enabled)
        {
            DebugLog.Log($"assembly scoping: kept {assembliesToInspect.Count}, dropped {scope.Dropped} of {candidateAssemblies.Count} candidates ({scope.Basis(File.Exists(path), candidateAssemblies.Count)})");
        }
        var assemblyMethods = new List<Method>();
        var processedAssemblyIdentities = new HashSet<string>();
        var sharedFrameworkDirs = GetSharedFrameworkProbingPaths(path);
        // The root the inventory paths are relative to (issue #155): the inspected directory,
        // or a file's directory, spelled the way every other record spells a tree file.
        var scanRoot = SourceDocumentPaths.Root(path);
        // The scanned directory itself (a file's own directory): never the parent of the scan
        // path, which for `--path .` or a bare relative name is empty and probed the current
        // directory (issue #111).
        var probeRoot = File.Exists(path) ? Path.GetDirectoryName(Path.GetFullPath(path)) ?? string.Empty : Path.GetFullPath(path);
        // One load context per distinct inspected directory, shared by every file in it
        // (issue #76): a fresh context per assembly reloaded each shared dependency once per
        // inspected assembly, and on Windows every LoadFromStream pays an AmsiScanBuffer
        // call, which owned most of this phase on large build-output folders. Dependencies
        // still probe this directory first, exactly as before, so sharing changes how many
        // times an assembly is loaded, never which file a reference resolves to. A context
        // is released once its directory's last file is behind the loop - native skips and
        // identity-deduped files included, they still mark their directory live - so one
        // bad assembly cannot outlive its neighbours' context.
        var lastFileIndexByDirectory = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var assemblyIndex = 0; assemblyIndex < assembliesToInspect.Count; assemblyIndex++)
        {
            lastFileIndexByDirectory[Path.GetDirectoryName(assembliesToInspect[assemblyIndex]) ?? string.Empty] = assemblyIndex;
        }
        var loadContextsByDirectory = new Dictionary<string, InspectionAssemblyLoadContext>(StringComparer.Ordinal);
        // Reference assemblies the load contexts refused, inspected files and dependencies alike
        // (ReferenceAssemblyImage explains why they never reach the runtime loader). Every load
        // runs on this inspection thread, so the set needs no lock.
        var refusedReferenceAssemblies = new HashSet<string>(StringComparer.Ordinal);
        // The first open of a file is where a cold machine waits: real-time antivirus scans a
        // file on its first access (Windows Defender: ~60 ms per DLL), which left this phase at a
        // fifth of one core in the issue #65 run. The managed-assembly check is
        // that first open and a pure function of the file, so it runs on the worker team up
        // front; the scans overlap, and the loop below reads warm files in its usual order.
        Dictionary<string, List<string>>? filesByIdentity = null;
        var isManaged = new bool[assembliesToInspect.Count];
        DedicatedStack.ForEach("Dosai assembly probe", Math.Max(1, MaxSymbolAnalysisWorkers), isManaged.Length, index => isManaged[index] = IsManagedAssembly(assembliesToInspect[index]));
        // A collectible context stays rooted until Unload: whatever leaves this loop (an
        // exception the per-file handlers do not catch included) must still release every live
        // directory context, or its in-memory assembly copies stay for the process lifetime -
        // the MCP server runs many scans in one process.
        try
        {
            for (var assemblyIndex = 0; assemblyIndex < assembliesToInspect.Count; assemblyIndex++)
            {
                var assemblyFilePath = assembliesToInspect[assemblyIndex];
                var fileName = Path.GetFileName(assemblyFilePath);
                var fileDirectory = Path.GetDirectoryName(assemblyFilePath) ?? string.Empty;
                if (!isManaged[assemblyIndex])
                {
                    Console.WriteLine($"Info: Skipping native library or non-assembly file: {assemblyFilePath}");
                    continue;
                }
                ReleaseDirectoriesDoneWith(assemblyIndex);
                var loadContext = ContextFor(fileDirectory);
                // Per-assembly timing exists only for the debug log; the stopwatch is not created
                // when debug is off, so the inspection loop pays nothing.
                var assemblyWatch = DebugLog.Enabled ? Stopwatch.StartNew() : null;
                var membersBefore = assemblyMethods.Count;
                try
                {
                    var assemblyName = AssemblyName.GetAssemblyName(assemblyFilePath);
                    if (processedAssemblyIdentities.Contains(assemblyName.FullName))
                    {
                        continue;
                    }
                    var attempt = TryReadAssembly(assemblyFilePath, assemblyName, loadContext);
                    if (!attempt.Complete)
                    {
                        attempt = ReadBestOtherCopy(assemblyFilePath, assemblyName, attempt);
                    }

                    foreach (var line in attempt.Warnings)
                    {
                        Console.WriteLine(line);
                    }

                    assemblyMethods.AddRange(attempt.Methods);
                    if (attempt.EmptyRead)
                    {
                        diagnostics.Add(string.Create(CultureInfo.InvariantCulture, $"{DescribeInspectedFile(assemblyFilePath)} loaded as assembly '{assemblyName.Name}' but gave the inventory no members; its types could not be read or it declares none."));
                    }

                    if (attempt.Identity is not null)
                    {
                        processedAssemblyIdentities.Add(attempt.Identity);
                    }
                }
                catch (Exception e) when (e is FileLoadException or FileNotFoundException or BadImageFormatException or TypeLoadException or NotSupportedException)
                {
                    if (DebugLog.Enabled)
                    {
                        DebugLog.Log($"assembly '{fileName}' failed to load: {e.GetType().Name}: {e.Message}");
                    }
                    Console.WriteLine($"Warning: Skipping assembly {assemblyFilePath} as it could not be fully loaded for inspection.");
                    Console.WriteLine($"  - Reason: {e.GetType().Name}: {e.Message}");
                }
                catch (Exception e)
                {
                    if (DebugLog.Enabled)
                    {
                        DebugLog.Log($"assembly '{fileName}' failed to load: {e.GetType().Name}: {e.Message}");
                    }
                    Console.WriteLine($"Error: An unexpected error occurred while processing {fileName}. Details: {e.Message}");
                }
                finally
                {
                    if (assemblyWatch is not null)
                    {
                        assemblyWatch.Stop();
                        // Only assemblies that took over a second get a line; per-assembly output is
                        // otherwise noise on large trees.
                        if (assemblyWatch.Elapsed.TotalSeconds >= 1)
                        {
                            DebugLog.Log(string.Create(CultureInfo.InvariantCulture, $"assembly '{fileName}': {assemblyMethods.Count - membersBefore} members in {assemblyWatch.Elapsed.TotalSeconds:F3}s"));
                        }
                    }
                }
            }
        }
        finally
        {
            foreach (var loadContext in loadContextsByDirectory.Values)
            {
                loadContext.Unload();
            }

            loadContextsByDirectory.Clear();
        }

        if (refusedReferenceAssemblies.Count > 0)
        {
            var refusedRoot = File.Exists(path) ? Path.GetDirectoryName(path) ?? string.Empty : path;
            var example = refusedReferenceAssemblies.Min(StringComparer.Ordinal)!;
            diagnostics.Add(string.Create(CultureInfo.InvariantCulture,
                $"{refusedReferenceAssemblies.Count} reference assemblies (ReferenceAssemblyAttribute, such as {SourceDocumentPaths.RelativePath(refusedRoot, example)}) were not loaded for inspection: they carry no implementation and the runtime refuses to load them, so their members are not in the assembly inventory."));
        }

        return assemblyMethods;

        // One copy's types and members, read without touching any shared state, so a copy that
        // cannot load completely can be set aside for another one (issue #111). The warnings are
        // kept with the read and printed only for the copy the inventory uses.
        AssemblyRead TryReadAssembly(string assemblyFilePath, AssemblyName assemblyName, InspectionAssemblyLoadContext loadContext)
        {
            var read = new AssemblyRead(assemblyFilePath);
            try
            {
                FillAssemblyRead(read, assemblyName, loadContext);
            }
            catch (Exception e) when (e is FileLoadException or FileNotFoundException or BadImageFormatException or TypeLoadException or NotSupportedException)
            {
                read.Complete = false;
                read.NoteMissing(e);
                if (DebugLog.Enabled)
                {
                    DebugLog.Log($"assembly '{Path.GetFileName(assemblyFilePath)}' failed to load: {e.GetType().Name}: {e.Message}");
                }

                read.Warnings.Add($"Warning: Skipping assembly {assemblyFilePath} as it could not be fully loaded for inspection.");
                read.Warnings.Add($"  - Reason: {e.GetType().Name}: {e.Message}");
            }
            catch (Exception e)
            {
                read.Complete = false;
                if (DebugLog.Enabled)
                {
                    DebugLog.Log($"assembly '{Path.GetFileName(assemblyFilePath)}' failed to load: {e.GetType().Name}: {e.Message}");
                }

                read.Warnings.Add($"Error: An unexpected error occurred while processing {Path.GetFileName(assemblyFilePath)}. Details: {e.Message}");
            }

            return read;
        }

        void FillAssemblyRead(AssemblyRead read, AssemblyName assemblyName, InspectionAssemblyLoadContext loadContext)
        {
            var assemblyFilePath = read.FilePath;
            var fileName = Path.GetFileName(assemblyFilePath);
            var assembly = LoadInspectedAssembly(assemblyFilePath, Path.GetDirectoryName(assemblyFilePath) ?? string.Empty, assemblyName, loadContext);
            var methods = read.Methods;
            var warnings = read.Warnings;
            // A member is inventoried when the loaded assembly declared it, not when its
            // assembly name happens to match the file name (issue #155): a dll renamed after
            // its build, or one whose name differs only in case, gave no members under the
            // name comparison. Inherited members declared in another assembly still drop,
            // which is what the comparison is for.
            bool DeclaredInInspected(Module? module) => ReferenceEquals(module?.Assembly, assembly);
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                read.Complete = false;
                warnings.Add($"Warning: Could not load all types from {fileName}. Some types will be skipped.");
                if (ex.LoaderExceptions is not null)
                {
                    foreach (var loaderException in ex.LoaderExceptions)
                    {
                        read.NoteMissing(loaderException);
                    }

                    var uniqueLoaderErrors = ex.LoaderExceptions
                        .Where(e => e is not null)
                        .Select(e => e?.Message)
                        .Distinct();

                    foreach (var errorMessage in uniqueLoaderErrors)
                    {
                        warnings.Add($"  - {errorMessage}");
                        if (errorMessage is null ||
                            !errorMessage.Contains("The system cannot find the file specified")) continue;
                        warnings.Add("    Suggestion: This error often means a .NET Shared Framework is missing. Ensure the machine running this analysis has the necessary .NET SDKs and Runtimes (e.g., ASP.NET Core Runtime) installed. Some projects might require Windows for building.");
                    }
                }
                types = ex.Types.Where(t => t is not null).ToArray()!;
            }

            foreach (var type in types)
            {
                foreach (var method in type.GetMethods())
                {
                    if (!DeclaredInInspected(method.Module)) continue;

                    methods.Add(MethodRowFor(method));
                }
                read.Identity ??= assembly.FullName;
                methods.AddRange(from ctor in type.GetConstructors() where DeclaredInInspected(ctor.Module) let ctorParams = ctor.GetParameters().Select(p => new Parameter { Name = p.Name, Type = p.ParameterType.FullName }).ToList() let assemblySignature = $"{ctor.DeclaringType?.Name}" select CreateMethodObjectFromMember(ctor, assemblyFilePath, fileName, ctor.Attributes.ToString(), ".ctor", "Void", ctorParams, ctor.MetadataToken, assemblySignature));
                methods.AddRange(from prop in type.GetProperties() where DeclaredInInspected(prop.Module) select CreateMethodObjectFromMember(prop, assemblyFilePath, fileName, "Property", prop.Name, prop.PropertyType.Name, []));
                methods.AddRange(from field in type.GetFields() where DeclaredInInspected(field.Module) select CreateMethodObjectFromMember(field, assemblyFilePath, fileName, field.Attributes.ToString(), field.Name, field.FieldType.Name, []));
                methods.AddRange(from evt in type.GetEvents() where DeclaredInInspected(evt.Module) select CreateMethodObjectFromMember(evt, assemblyFilePath, fileName, evt.Attributes.ToString(), evt.Name, evt.EventHandlerType?.Name ?? string.Empty, []));
            }

            // The CLI entry point the assembly itself declares (issue #166): the entry method may
            // be private (a declared Main, or the compiler-generated <Main>$ of top-level
            // statements), so the public-member inventory does not hold it, and public members
            // that merely share the name are not the entry point. The marked row is the only
            // member of this assembly the entry points report, and its signature is the id the
            // call graph reads the method by (known methods are matched by token), so
            // reachability runs from the real entry point. A member the inventory already holds
            // (a public Main) keeps its row and gains the mark instead of a second row.
            try
            {
                if (assembly.EntryPoint is { } entryPoint)
                {
                    var entryRow = methods.FirstOrDefault(row => row.MetadataToken == entryPoint.MetadataToken);
                    if (entryRow is null)
                    {
                        entryRow = MethodRowFor(entryPoint);
                        methods.Add(entryRow);
                    }

                    entryRow.IsAssemblyEntryPoint = true;
                }
            }
            catch (Exception e)
            {
                if (DebugLog.Enabled)
                {
                    DebugLog.Log($"entry point of '{Path.GetFileName(assemblyFilePath)}' could not be read: {e.GetType().Name}: {e.Message}");
                }
            }

            if (methods.Count == 0)
            {
                read.EmptyRead = true;
            }

            return;

            // One row of the public-member inventory, built the same way for every member, so the
            // entry-point row added for a private method carries the signature and parameters the
            // inventory gives a public one.
            Method MethodRowFor(MethodInfo method)
            {
                var parameters = method.GetParameters().Select(p => p.ParameterType.FullName ?? p.ParameterType.Name).ToList();
                var paramString = string.Join(",", parameters);
                var returnType = method.ReturnType.FullName ?? method.ReturnType.Name;
                var className = method.DeclaringType?.Name ?? "UnknownType";
                var ns = method.DeclaringType?.Namespace ?? "";
                // A generic method's name carries its arity marker, as the source rendering
                // does (issue #164): reflection's Name spells none, so `Arity()`,
                // `Arity<T>()` and `Arity<T, U>()` of one class shared one assembly id and
                // one call-graph node on an assembly-only scan.
                var methodName = method.IsGenericMethod
                    ? string.Create(CultureInfo.InvariantCulture, $"{method.Name}`{method.GetGenericArguments().Length}")
                    : method.Name;
                var assemblySignature = $"{ns}.{className}.{methodName}({paramString}):{returnType}";
                if (method.Name is ".ctor" or ".cctor")
                {
                    assemblySignature = $"{ns}.{className}.{methodName}({paramString})";
                }

                var methodParams = method.GetParameters().Select(p => new Parameter
                {
                    Name = p.Name,
                    Type = p.ParameterType.FullName ?? p.ParameterType.Name,
                    TypeFullName = p.ParameterType.FullName ?? p.ParameterType.Name,
                    IsGenericParameter = p.ParameterType.IsGenericParameter
                }).ToList();

                var genericParameters = method.IsGenericMethodDefinition
                    ? method.GetGenericArguments().Select(t => t.Name).ToList()
                    : [];

                return CreateMethodObjectFromMember(
                    method, assemblyFilePath, fileName, method.Attributes.ToString(), method.Name, returnType,
                    methodParams, method.MetadataToken, assemblySignature,
                    method.IsGenericMethod, method.IsGenericMethodDefinition, genericParameters
                );
            }
        }

        /// <summary>
        ///     Loads the inspected file. The by-name load stays when it names this file: it is
        ///     the load the shared context answers from its cache when a neighbour already
        ///     pulled the assembly in as a dependency (issue #76), and a second by-value copy
        ///     of every dependency doubled the inspection's heap on large trees. A file
        ///     renamed after its build, or one whose name differs from its assembly's only in
        ///     case on a case-sensitive file system, is missed by the probe, so the inspected
        ///     file itself is loaded instead (issue #155).
        /// </summary>
        Assembly LoadInspectedAssembly(string assemblyFilePath, string fileDirectory, AssemblyName assemblyName, InspectionAssemblyLoadContext loadContext)
        {
            if (ProbesThisFile(fileDirectory, assemblyFilePath, assemblyName) || ProbesThisFile(probeRoot, assemblyFilePath, assemblyName))
            {
                return loadContext.LoadFromAssemblyName(assemblyName);
            }

            return loadContext.LoadWithoutLockingFile(assemblyFilePath);
        }

        /// <summary>Whether the by-name probe's first hit in <paramref name="directory" /> is the inspected file itself.</summary>
        bool ProbesThisFile(string directory, string assemblyFilePath, AssemblyName assemblyName)
        {
            var candidate = Path.Combine(directory, assemblyName.Name + Constants.AssemblyExtension);
            return SafeFileRead.PathComparer.Equals(candidate, assemblyFilePath);
        }

        InspectionAssemblyLoadContext ContextFor(string directory)
        {
            if (!loadContextsByDirectory.TryGetValue(directory, out var context))
            {
                context = new InspectionAssemblyLoadContext([directory, probeRoot], sharedFrameworkDirs, refused => refusedReferenceAssemblies.Add(refused));
                loadContextsByDirectory[directory] = context;
            }

            return context;
        }

        // A diagnostic names an inspected file the way the records do, relative to the scan root.
        string DescribeInspectedFile(string file)
        {
            if (scanRoot is null)
            {
                return file;
            }

            try
            {
                return SourceDocumentPaths.RelativePath(scanRoot, Path.GetFullPath(file));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return file;
            }
        }

        // The runtime type loader reads one copy of an assembly, and a class library's own bin
        // lacks the packages the application's output carries, so the types that need one cannot
        // load there (issue #111). Which copy came first was an accident of directory names. Every
        // copy is ranked as AssemblyCopies ranks them; a copy that loads completely wins, the
        // earliest in rank, and otherwise the one that reads the most members, the earlier in
        // rank on a tie. Only copies whose directory holds a reference the first load missed are
        // read (they are the ones that can do better), so a missing shared framework, which no
        // directory holds, costs no second read.
        AssemblyRead ReadBestOtherCopy(string assemblyFilePath, AssemblyName assemblyName, AssemblyRead first)
        {
            AssemblyRead? best = null;
            foreach (var candidate in CopiesInRankOrder(assemblyName).DefaultIfEmpty(assemblyFilePath))
            {
                AssemblyRead read;
                if (SafeFileRead.PathComparer.Equals(candidate, assemblyFilePath))
                {
                    read = first;
                }
                else if (CanResolveMore(candidate, first))
                {
                    read = TryReadAssembly(candidate, assemblyName, ContextFor(Path.GetDirectoryName(candidate) ?? string.Empty));
                }
                else
                {
                    continue;
                }

                if (best is null || (read.Complete && !best.Complete) || (!best.Complete && !read.Complete && read.Methods.Count > best.Methods.Count))
                {
                    best = read;
                }

                if (best.Complete)
                {
                    break;
                }
            }

            best ??= first;
            if (!ReferenceEquals(best, first))
            {
                var describe = (string file) => SourceDocumentPaths.RelativePath(File.Exists(path) ? (Path.GetDirectoryName(path) ?? string.Empty) : path, file);
                diagnostics.Add(best.Complete
                    ? $"{Path.GetFileName(first.FilePath)} did not load completely from {describe(first.FilePath)}; its types were read from the complete copy in {describe(best.FilePath)}."
                    : $"{Path.GetFileName(first.FilePath)} did not load completely from {describe(first.FilePath)}; the copy in {describe(best.FilePath)} read more of its members and was used.");
            }

            return best;
        }

        // A copy can load more only when its directory holds a reference the first load missed.
        // When the failure named no file, every copy is worth a try.
        static bool CanResolveMore(string candidate, AssemblyRead first)
        {
            if (first.MissingReferences.Count == 0)
            {
                return true;
            }

            var directory = Path.GetDirectoryName(candidate) ?? string.Empty;
            return first.MissingReferences.Any(name =>
                File.Exists(Path.Combine(directory, name + Constants.AssemblyExtension)) || File.Exists(Path.Combine(directory, name + Constants.ExeExtension)));
        }

        // Every file of the same assembly identity, byte-identical copies together, in the order
        // the IL passes rank them (a PDB beside it, a project's own output, IL-only over
        // ReadyToRun, then tree order), then files of the same identity with other bytes.
        IEnumerable<string> CopiesInRankOrder(AssemblyName assemblyName)
        {
            // Every managed file's identity is read once, on the first partial load, and only
            // when one happens: a tree where every assembly loads completely never pays for it.
            filesByIdentity ??= IndexFilesByIdentity();
            if (!filesByIdentity.TryGetValue(assemblyName.FullName, out var sameIdentity) || sameIdentity.Count < 2)
            {
                return [];
            }

            var collapsed = AssemblyCopies.Collapse(probeRoot, sameIdentity);
            var groupsByAnalyzed = collapsed.Groups.ToDictionary(group => group.Analyzed, SafeFileRead.PathComparer);
            return collapsed.Distinct
                .SelectMany(file => groupsByAnalyzed.TryGetValue(file, out var group) ? new[] { file }.Concat(group.Copies) : [file]);
        }

        Dictionary<string, List<string>> IndexFilesByIdentity()
        {
            var index = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            for (var position = 0; position < assembliesToInspect.Count; position++)
            {
                if (!isManaged[position])
                {
                    continue;
                }

                try
                {
                    var identity = AssemblyName.GetAssemblyName(assembliesToInspect[position]).FullName;
                    if (!index.TryGetValue(identity, out var files))
                    {
                        index[identity] = files = [];
                    }

                    files.Add(assembliesToInspect[position]);
                }
                catch (Exception e) when (e is FileLoadException or FileNotFoundException or BadImageFormatException or IOException)
                {
                }
            }

            return index;
        }

        // Unloads every directory context whose files are all behind the loop; called at the
        // top of each iteration so skipped files (native, identity-deduped) still retire
        // their directory's context through the next iteration or the post-loop release.
        void ReleaseDirectoriesDoneWith(int nextFileIndex)
        {
            if (loadContextsByDirectory.Count == 0)
            {
                return;
            }

            List<KeyValuePair<string, InspectionAssemblyLoadContext>>? finished = null;
            foreach (var entry in loadContextsByDirectory)
            {
                if (lastFileIndexByDirectory[entry.Key] < nextFileIndex)
                {
                    (finished ??= []).Add(entry);
                }
            }

            if (finished is null)
            {
                return;
            }

            foreach (var entry in finished)
            {
                loadContextsByDirectory.Remove(entry.Key);
                entry.Value.Unload();
            }
        }

        Method CreateMethodObjectFromMember(
            MemberInfo member, string filePath, string file, string attributes, string name, string returnType,
            List<Parameter> parameters, int metadataToken = 0, string? assemblySignature = null,
            bool isGeneric = false, bool isGenericDef = false, List<string>? genericParams = null)
        {
            var typ = member.DeclaringType;
            var baseType = typ?.BaseType?.Name;
            var implementedInterfaces = typ?.GetInterfaces().Select(i => i.Name).ToList() ?? [];

            // A row read from an assembly names the file the way every other record names a tree
            // file: relative to the scan root with forward slashes (issue #155). The full path
            // travels beside it, out of the JSON, for the readers that match rows back to the
            // inspected file. A file outside the root (none the enumeration produces) keeps the
            // path it was found under.
            var fullPath = filePath;
            if (scanRoot is not null)
            {
                try
                {
                    fullPath = Path.GetFullPath(filePath);
                    var relative = SourceDocumentPaths.RelativePath(scanRoot, fullPath);
                    if (relative.Length > 0 && !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
                    {
                        filePath = relative;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    fullPath = filePath;
                }
            }

            return new Method
            {
                Path = filePath,
                FullPath = fullPath,
                FileName = file,
                Module = typ?.Module.ToString(),
                Namespace = typ?.Namespace,
                ClassName = typ?.Name ?? string.Empty,
                Attributes = attributes,
                Name = name,
                ReturnType = returnType,
                Parameters = parameters,
                CustomAttributes = ExtractCustomAttributes(member, diagnostics),
                BaseType = baseType,
                ImplementedInterfaces = implementedInterfaces,
                MetadataToken = metadataToken,
                AssemblySignature = assemblySignature,
                TypeParameterCounts = ((typ?.GetGenericArguments().Length ?? 0) - (typ?.DeclaringType?.GetGenericArguments().Length ?? 0), genericParams?.Count ?? 0),
                IsGenericMethod = isGeneric,
                IsGenericMethodDefinition = isGenericDef,
                GenericParameters = genericParams ?? []
            };
        }
    }

    private static string GetContainingTypeNameVb(Microsoft.CodeAnalysis.VisualBasic.Syntax.FieldDeclarationSyntax member)
    {
        var parent = member.Parent;
        while (parent is not null)
        {
            if (parent is ClassBlockSyntax classBlock)
                return classBlock.ClassStatement.Identifier.Text;
            if (parent is StructureBlockSyntax structBlock)
                return structBlock.StructureStatement.Identifier.Text;
            parent = parent.Parent;
        }
        return "";
    }
    
    /// <summary>
    /// Get all F# methods for the given path to F# source or directory of F# source
    /// </summary>
    /// <param name="path">Filesystem path to F# source file or directory containing F# source files</param>
    /// <returns>Tuple with List of F# methods, dependencies, and method calls</returns>
    private static (List<Method>, List<Dependency>, List<MethodCalls>) GetFSharpMethods(string path)
    {
        var sourcesToInspect = GetFilesToInspect(path, Constants.FSharpSourceExtension);
        var fsharpMethods = new List<Method>();
        var fsharpDependencies = new List<Dependency>();
        var fsharpMethodCalls = new List<MethodCalls>();

        foreach (var sourceFilePath in sourcesToInspect)
        {
            try
            {
                var fileName = Path.GetFileName(sourceFilePath);
                var fileContent = SafeFileRead.TryReadAllText(sourceFilePath, out var readContent) ? readContent : string.Empty;
                var lines = fileContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                
                string currentModule = "Global";
                string currentType = "";
                
                for (int i = 0; i < lines.Length; i++)
                {
                    var line = lines[i].Trim();
                    var lineNumber = i + 1;
                    
                    // Extract module declarations
                    var moduleMatch = FSharpRegex.Module().Match(line);
                    if (moduleMatch.Success)
                    {
                        currentModule = moduleMatch.Groups[1].Value;
                    }
                    
                    // Extract type declarations
                    var typeMatch = FSharpRegex.Type().Match(line);
                    if (typeMatch.Success)
                    {
                        currentType = typeMatch.Groups[1].Value;
                    }
                    
                    // Extract function declarations: "let functionName" or "let rec functionName"
                    var functionMatch = FSharpRegex.Function().Match(line);
                    if (functionMatch.Success)
                    {
                        var functionName = functionMatch.Groups[2].Value;
                        // Skip common F# keywords that might match the pattern
                        if (functionName is "rec" or "in" or "and") 
                            continue;
                        // Determine the containing context
                        var containingContext = !string.IsNullOrEmpty(currentType) ? currentType : currentModule;
                        
                        fsharpMethods.Add(new Method
                        {
                            Path = SourceDocumentPaths.RelativePath(path, sourceFilePath),
                            FileName = fileName,
                            Name = functionName,
                            ClassName = containingContext,
                            Namespace = "Unknown",
                            Assembly = "Unknown",
                            Module = "Unknown",
                            Attributes = "Public",
                            ReturnType = "Unknown",
                            LineNumber = lineNumber,
                            ColumnNumber = line.IndexOf(functionName, StringComparison.Ordinal) + 1,
                            Parameters = [],
                            CustomAttributes = []
                        });
                    }
                    // Extract member declarations: "member this.MemberName" or "member _.MemberName"
                    var memberMatch = FSharpRegex.Member().Match(line);
                    if (memberMatch.Success)
                    {
                        var memberName = memberMatch.Groups[2].Value;
                        string containingType = !string.IsNullOrEmpty(currentType) ? currentType : "Unknown";
                        
                        fsharpMethods.Add(new Method
                        {
                            Path = SourceDocumentPaths.RelativePath(path, sourceFilePath),
                            FileName = fileName,
                            Name = memberName,
                            ClassName = containingType,
                            Namespace = "Unknown",
                            Assembly = "Unknown",
                            Module = "Unknown",
                            Attributes = "Public",
                            ReturnType = "Unknown",
                            LineNumber = lineNumber,
                            ColumnNumber = line.IndexOf(memberName, StringComparison.Ordinal) + 1,
                            Parameters = [],
                            CustomAttributes = []
                        });
                    }
                    // Extract constructor declarations: "new(args) ="
                    var constructorMatch = FSharpRegex.Constructor().Match(line);
                    if (constructorMatch.Success)
                    {
                        string containingType = !string.IsNullOrEmpty(currentType) ? currentType : "Unknown";
                        
                        fsharpMethods.Add(new Method
                        {
                            Path = SourceDocumentPaths.RelativePath(path, sourceFilePath),
                            FileName = fileName,
                            Name = ".ctor",
                            ClassName = containingType,
                            Namespace = "Unknown",
                            Assembly = "Unknown",
                            Module = "Unknown",
                            Attributes = "Public",
                            ReturnType = "Void",
                            LineNumber = lineNumber,
                            ColumnNumber = line.IndexOf("new", StringComparison.Ordinal) + 1,
                            Parameters = [],
                            CustomAttributes = []
                        });
                    }
                }
                // Extract dependencies (open statements)
                var openMatches = FSharpRegex.Open().Matches(fileContent);
                foreach (Match match in openMatches)
                {
                    var namespaceName = match.Groups[1].Value;
                    var lineIndex = fileContent.Substring(0, match.Index).Split('\n').Length;
                    
                    fsharpDependencies.Add(new Dependency
                    {
                        Path = SourceDocumentPaths.RelativePath(path, sourceFilePath),
                        FileName = fileName,
                        Name = namespaceName,
                        Namespace = namespaceName,
                        Assembly = "Unknown",
                        Module = "Unknown",
                        LineNumber = lineIndex,
                        ColumnNumber = match.Index - fileContent.LastIndexOf('\n', match.Index) + 1,
                        NamespaceMembers = []
                    });
                }
                // Extract method calls (function calls with parentheses)
                var callMatches = FSharpRegex.MethodCall().Matches(fileContent);
                foreach (Match match in callMatches)
                {
                    var methodName = match.Groups[1].Value;
                    // Skip common keywords
                    if (IsFSharpKeyword(methodName))
                        continue;
                    
                    var lineIndex = fileContent.Substring(0, match.Index).Split('\n').Length;
                    
                    fsharpMethodCalls.Add(new MethodCalls
                    {
                        Path = SourceDocumentPaths.RelativePath(path, sourceFilePath),
                        FileName = fileName,
                        CalledMethod = methodName,
                        ClassName = "Unknown",
                        Namespace = "Unknown",
                        Assembly = "Unknown",
                        Module = "Unknown",
                        LineNumber = lineIndex,
                        ColumnNumber = match.Index - fileContent.LastIndexOf('\n', match.Index) + 1,
                        Arguments = []
                    });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error processing F# file {sourceFilePath}: {ex.Message}");
            }
        }

        return (fsharpMethods, fsharpDependencies, fsharpMethodCalls);
    }

    private static bool IsFSharpKeyword(string word)
    {
        var keywords = new HashSet<string>
        {
            "if", "then", "else", "elif", "for", "while", "do", "match", "with", "try", 
            "catch", "finally", "let", "rec", "and", "fun", "function", "in", "open",
            "module", "type", "exception", "namespace", "assembly", "begin", "end",
            "abstract", "default", "delegate", "enum", "extern", "fixed", "interface",
            "internal", "lazy", "mutable", "new", "null", "override", "private", 
            "protected", "public", "return", "static", "to", "true", "upcast", "use",
            "virtual", "void", "when", "yield"
        };
        
        return keywords.Contains(word);
    }

    /// <summary>
    ///     Title-cases modifiers and parameter type names through the invariant culture so the
    ///     JSON is identical on every machine: <c>CultureInfo.CurrentCulture.TextInfo</c> applies
    ///     the running locale's casing rules, and a Turkish locale turned "internal" into
    ///     "İnternal" and "int" into "İnt" (issue #63).
    /// </summary>
    private static string TitleCase(string value) => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(value);

    /// <summary>
    ///     Upper bound on the parallel symbol-analysis workers (issue #65): the per-file loop and
    ///     the dispatch index's object-creation scan. Defaults to one worker per processor;
    ///     <c>DOSAI_SYMBOL_ANALYSIS_WORKERS</c> overrides it for memory-constrained hosts, since
    ///     each worker holds one file's semantic model at a time. Each worker reserves a large
    ///     analysis stack, so the bound also bounds reserved address space. Internal and mutable
    ///     so tests can pin the count and compare a parallel run against a sequential one.
    /// </summary>
    internal static int MaxSymbolAnalysisWorkers { get; set; } = ResolveDefaultSymbolAnalysisWorkers();

    private static int ResolveDefaultSymbolAnalysisWorkers()
    {
        var raw = Environment.GetEnvironmentVariable("DOSAI_SYMBOL_ANALYSIS_WORKERS");
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : Environment.ProcessorCount;
    }

    /// <summary>
    ///     Per-file symbol-analysis output. The per-file body of
    ///     <see cref="GetSourceMethods" /> fills one collector per file on whichever worker owns
    ///     it, and the collectors merge in file order afterwards, keeping the aggregated output
    ///     byte-identical to a sequential run (issue #65).
    /// </summary>
    /// <summary>
    ///     Under --debug, the compilation's declaration errors (issue #69): the total, how many
    ///     files carry one, and the full histogram by diagnostic id - a tree whose names mostly
    ///     fail to resolve is otherwise indistinguishable from a healthy one. One
    ///     compilation-wide pass after the symbol loop: a per-tree request completes the whole
    ///     assembly under a location filter each time, which is quadratic in the file count.
    ///     Only under --debug, because even the single pass is costly on a large unbuilt tree and
    ///     --debug never changes the JSON. Roslyn's declaration completion can itself throw on
    ///     hostile input (an InvalidCastException on the dotnet/runtime tree); that is logged,
    ///     never fatal.
    /// </summary>
    private static void LogDeclarationErrors(Compilation compilation, bool hasTrees, Func<SyntaxTree, bool>? counts = null)
    {
        if (!hasTrees)
        {
            return;
        }

        var language = compilation.Language;
        using var phase = DebugLog.Phase($"methods.declaration-diagnostics ({language})");
        var errors = new Dictionary<string, int>(StringComparer.Ordinal);
        var files = new HashSet<SyntaxTree>();
        try
        {
            // Roslyn fans declaration completion out to ThreadPool threads only when the
            // compilation allows concurrent build: SourceNamespaceSymbol.ForceComplete runs
            // its members through RoslynParallel.For and ClsComplianceChecker schedules
            // VisitNamespaceMembersAsTasks, both gated on Options.ConcurrentBuild (read in
            // the Roslyn source of the referenced Microsoft.CodeAnalysis packages). On pool
            // threads the recursion that follows nesting runs on the process default stack,
            // which overflows far above the nesting the dedicated stack absorbs, and the
            // overflow is uncatchable: it ends the process. The pass is debug-only, so it
            // reads a non-concurrent copy of the compilation: every completion runs inline on
            // this thread, inside DedicatedStack.Run.
            var serial = compilation.WithOptions(compilation.Options.WithConcurrentBuild(false));
            foreach (var diagnostic in serial.GetDeclarationDiagnostics())
            {
                if (diagnostic.Severity == DiagnosticSeverity.Error && (counts is null || diagnostic.Location.SourceTree is not { } errorTree || counts(errorTree)))
                {
                    errors[diagnostic.Id] = errors.GetValueOrDefault(diagnostic.Id) + 1;
                    if (diagnostic.Location.SourceTree is { } tree)
                    {
                        files.Add(tree);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Roslyn 5.9 throws InvalidCastException from
            // SourceNamedTypeSymbol.GetCorrespondingBaseListLocation when top-level statements
            // and a `partial class Program : ISomething` that leaves a member unimplemented meet
            // in one compilation: the synthesized Program's declaration is a compilation unit.
            var inner = ex is AggregateException aggregate ? aggregate.Flatten().InnerExceptions.FirstOrDefault() ?? ex : ex;
            var frame = inner.StackTrace?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            DebugLog.Log($"{language} declaration diagnostics failed inside the compiler, no histogram: {inner.GetType().Name}: {inner.Message} {frame}");
            return;
        }

        DebugLog.Count($"{language} source declaration errors", errors.Values.Sum());
        DebugLog.Count($"{language} source files with declaration errors", files.Count);
        DebugLog.Count($"{language} compiled syntax trees", compilation.SyntaxTrees.Count());
        if (errors.Count > 0)
        {
            DebugLog.Log($"{language} source declaration errors by id: " + string.Join(", ", errors
                .OrderByDescending(entry => entry.Value)
                .ThenBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => string.Create(CultureInfo.InvariantCulture, $"{entry.Key} {entry.Value}"))));
        }
    }

    // Bound for hostile trees: a generated file full of broken call sites must not turn into
    // an unbounded unresolved-edge list; real unbuilt projects stay far below this. The cap
    // counts distinct call sites (line, column, cleaned name), so every caller of a counted
    // site still gets its row, and a file of member initializers under several constructors
    // cannot exhaust it with (site, caller) keys. A site past the cap is kept when its
    // namespace qualification resolves to a package the slice's resolver knows: hiding a
    // package call is what a padding attack is for, and one site per resolved purl keeps the
    // output linear in file size.
    private const int MaxUnresolvedCallsPerFileSize = 512;

    /// <summary>A callee spelling above this length spans a call chain; such a site is recorded by its member name instead of the rendered chain.</summary>
    private const int MaxUnresolvedCalleeTextLength = 256;

    /// <summary>
    ///     The most segments the past-cap name walk collects: a hostile file of ever-longer
    ///     qualified names cannot grow the walk past this, and a name deeper than any real
    ///     namespace stands.
    /// </summary>
    private const int MaxUnresolvedCalleeSegments = 64;

    /// <summary>
    ///     Issue #144's accounting: call sites that did not bind cleanly but named their
    ///     candidates and were kept as <c>SourceCandidate</c> rows, and those that still give no
    ///     row, each broken down by reason in ordinal order. Null when there were none.
    /// </summary>
    internal static string? UnboundCallDiagnostic(IReadOnlyDictionary<string, int> kept, IReadOnlyDictionary<string, int> dropped)
    {
        static string Breakdown(IReadOnlyDictionary<string, int> counts) => string.Join(", ", counts.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => string.Create(CultureInfo.InvariantCulture, $"{entry.Key} {entry.Value}")));
        var keptTotal = kept.Values.Sum();
        var droppedTotal = dropped.Values.Sum();
        if (keptTotal == 0 && droppedTotal == 0)
        {
            return null;
        }

        var parts = new List<string>(3);
        if (keptTotal > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{keptTotal} call site(s) did not bind cleanly but Roslyn named their candidate targets; they are kept as SourceCandidate rows ({Breakdown(kept)})."));
        }

        if (droppedTotal > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{droppedTotal} call site(s) that did not bind give no row ({Breakdown(dropped)}); an OnFailedInnerCall site is a call on the result of a call that did not bind, and that inner call carries the row."));
        }

        parts.Add("Methods named as candidates of such sites are left out of DeadCode.");
        return string.Join(" ", parts);
    }

    private sealed class SourceFileSymbols
    {
        public List<Method> Methods { get; } = [];
        public List<Dependency> UsingDirectives { get; } = [];
        public List<MethodCalls> MethodCalls { get; } = [];
        public List<PropertyInfo> Properties { get; } = [];
        public List<FieldInfo> Fields { get; } = [];
        public List<EventInfo> Events { get; } = [];
        public List<ConstructorInfo> Constructors { get; } = [];
        public List<string> Diagnostics { get; } = [];
        public int AbandonedDispatchSites { get; set; }
        public string? FirstAbandonedDispatch { get; set; }
        public int DroppedInitializerCalls { get; set; }
        public string? RelativePath { get; set; }
        public int DroppedUnresolvedSites { get; set; }
        public string? FirstKeptPackagePurl { get; set; }
        public int KeptPackageSites { get; set; }
        public IReadOnlyDictionary<string, int>? KeptCandidateSites { get; set; }
        public IReadOnlyDictionary<string, int>? DroppedUnboundSites { get; set; }
        public IReadOnlyCollection<string>? CandidateMethodIds { get; set; }
    }

    private static Method CreateMethodFromSymbol(
        IMethodSymbol methodSymbol,
        SemanticModel model,
        string relativePath,
        string fileName,
        int lineNumber,
        int columnNumber,
        List<string> diagnostics,
        SourceRenderCache renderCache)
    {
        if (lineNumber == 0 || columnNumber == 0)
        {
            var location = methodSymbol.Locations.FirstOrDefault();
            var lineSpan = location?.GetLineSpan();
            lineNumber = lineSpan?.StartLinePosition.Line + 1 ?? lineNumber;
            columnNumber = lineSpan?.Span.Start.Character + 1 ?? columnNumber;
        }

        var containingType = methodSymbol.ContainingType;
        var containingNamespace = methodSymbol.ContainingNamespace;
        var assembly = methodSymbol.ContainingAssembly;
        var module = methodSymbol.ContainingModule;

        var modifiers = new List<string>();
        if (methodSymbol.DeclaredAccessibility.HasFlag(Accessibility.Public)) modifiers.Add("Public");
        if (methodSymbol.DeclaredAccessibility.HasFlag(Accessibility.Private)) modifiers.Add("Private");
        if (methodSymbol.DeclaredAccessibility.HasFlag(Accessibility.Protected)) modifiers.Add("Protected");
        if (methodSymbol.DeclaredAccessibility.HasFlag(Accessibility.Internal)) modifiers.Add("Internal");
        if (methodSymbol.IsStatic) modifiers.Add("Static");
        if (methodSymbol.IsVirtual) modifiers.Add("Virtual");
        if (methodSymbol.IsOverride) modifiers.Add("Override");

        var isGenericMethod = methodSymbol.IsGenericMethod;
        var genericParameters = methodSymbol.TypeParameters.Select(tp => tp.Name).ToList();

        var metadataToken = 0;
        if (assembly is not null && SymbolEqualityComparer.Default.Equals(assembly, model.Compilation.Assembly))
        {
            metadataToken = methodSymbol.MetadataToken;
        }

        string sourceSignature = renderCache.Signature(methodSymbol);
        string assemblySignature = renderCache.Display(methodSymbol);

        var baseType = containingType?.BaseType?.Name ?? "Object";
        var implementedInterfaces = renderCache.InterfaceNames(containingType) ?? [];

        return new Method
        {
            Path = relativePath,
            FileName = fileName,
            Assembly = assembly is null ? "" : renderCache.Display(assembly),
            Module = module is null ? "" : renderCache.Display(module),
            Namespace = containingNamespace is null ? "" : renderCache.Display(containingNamespace),
            ClassName = GetNamedContainingTypeName(methodSymbol),
            Attributes = TitleCase(string.Join(", ", modifiers)),
            Name = methodSymbol.Name,
            ReturnType = methodSymbol.ReturnType.ToDisplayString(),
            LineNumber = lineNumber,
            ColumnNumber = columnNumber,
            Parameters = methodSymbol.Parameters.Select(p => new Parameter
            {
                Name = p.Name,
                Type = p.Type.ToDisplayString(),
                TypeFullName = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                IsGenericParameter = p.Type is ITypeParameterSymbol
            }).ToList(),
            CustomAttributes = ExtractCustomAttributes(methodSymbol, diagnostics),
            BaseType = baseType,
            ImplementedInterfaces = implementedInterfaces,
            MetadataToken = metadataToken,
            SourceSignature = sourceSignature,
            AssemblySignature = assemblySignature,
            TypeParameterCounts = TypeParameterCountsOf(methodSymbol),
            IsGenericMethod = isGenericMethod,
            GenericParameters = genericParameters,
        };
    }
    
    /// <summary>
    /// Get all source methods for the given path to C# source or directory of C# source
    /// </summary>
    /// <param name="path">Filesystem path to C# source file or directory containing C# source files</param>
    /// <param name="assemblyMethods">List of assembly methods</param>
    /// <returns>Tuple of List of source methods and using directives</returns>
    private static (List<Method> SourceMethods, List<Dependency> UsingDirectives, List<MethodCalls> MethodCalls, List<PropertyInfo> Properties, List<FieldInfo> Fields, List<EventInfo> Events, List<ConstructorInfo> Constructors, CallGraph CallGraph, List<SourceAssemblyMapping> SourceAssemblyMappings, bool SourceMode, KeptReferences TreeBoundAssemblyNames, Frameworks.SourceCompilations Compilations, List<string> Diagnostics) GetSourceMethods(string path, List<Method> assemblyMethods, PackageUrlResolver purlResolver)
    {
        var assembliesToInspect = GetFilesToInspect(path, Constants.AssemblyExtension, Constants.ExeExtension);
        var sourcesToInspect = GetFilesToInspect(path, Constants.CSharpSourceExtension);
        sourcesToInspect.AddRange(GetFilesToInspect(path, Constants.VBSourceExtension));
        sourcesToInspect.AddRange(GetFilesToInspect(path, Constants.FSharpSourceExtension));
        var sourceMode = sourcesToInspect.Count > 0;
        // Aggregated across all files (and all parallel workers) after the per-file loop; the
        // per-file locals inside AnalyzeSourceFile keep their historical names.
        var mergedMethods = new List<Method>();
        var mergedUsings = new List<Dependency>();
        var mergedMethodCalls = new List<MethodCalls>();
        var mergedProperties = new List<PropertyInfo>();
        var mergedFields = new List<FieldInfo>();
        var mergedEvents = new List<EventInfo>();
        var mergedConstructors = new List<ConstructorInfo>();
        var sourceAssemblyMappings = new List<SourceAssemblyMapping>();
        // Per-symbol attribute-extraction failures (issue #56 containment) collect here and
        // surface in MethodsSlice.Diagnostics instead of aborting the scan.
        var mergedDiagnostics = new List<string>();
        // Notes on the language-version decisions of the tree's projects (issue #149); the
        // per-plan note on projects that build lower than their plan comes with the partition.
        mergedDiagnostics.AddRange(LanguageVersionDetection.ForRoot(path).Notes);
        // The per-family partition (issue #146): a mixed tree compiles one compilation per
        // reference-pack family, so a net48 project's calls bind the .NET Framework reference
        // assemblies while the net8.0 project's bind the modern packs. A single-family tree
        // builds exactly the one compilation it always did.
        var familyPartition = SourceFamilies.PartitionSources(path, sourcesToInspect
            .Where(source =>
            {
                var extension = Path.GetExtension(source);
                return extension.Equals(Constants.CSharpSourceExtension, StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase);
            })
            .ToArray());
        mergedDiagnostics.AddRange(familyPartition.Diagnostics);
        var dispatchIndexes = new Dictionary<Compilation, DispatchResolver.SourceIndex>();
        // Framework references: the tree's reference packs (AspNetCore/WindowsDesktop for a web
        // or desktop tree, a target-matched base pack) on top of the process-wide set - the
        // host's trusted platform assemblies, a self-contained bundle's own runtime, or the
        // newest installed shared framework (issues #67 and #74). The tree's own assemblies and
        // restore output join them one reference per assembly name, highest version first: a
        // package's newer copy of a framework assembly in bin/ beside the pack's made every call
        // into it ambiguous (issue #81). A mixed tree resolves one base per family (issue #146)
        // and replays the same tree offers into each family's set, so the per-name unification
        // picks the same copy it picked when the tree compiled as one.
        var builtFromSourceSkipped = 0;
        var buildOutputOffers = new List<string>();
        foreach (var externalAssembly in assembliesToInspect.Where(IsManagedAssembly))
        {
            if (TreeFrameworks.IsBuiltFromSource(path, externalAssembly))
            {
                builtFromSourceSkipped++;
                continue;
            }

            buildOutputOffers.Add(externalAssembly);
        }

        // Restored-but-unbuilt trees: packageFolders plus the per-target compile entries in
        // project.assets.json name the package DLLs inside the NuGet cache, so semantic
        // binding no longer depends on bin/ output. Cache references load from bytes so the
        // shared packages folder is never locked for the process lifetime.
        var restoreCacheOffers = new List<string>();
        foreach (var cacheAssembly in NuGetRestoreCache.GetReferencePaths(path))
        {
            if (TreeFrameworks.IsBuiltFromSource(path, cacheAssembly))
            {
                builtFromSourceSkipped++;
                continue;
            }

            restoreCacheOffers.Add(cacheAssembly);
        }

        List<(SourceFamilies.FamilyPlan Plan, FrameworkReferenceSet Base, CompilationReferenceSet Set)> familyReferenceSets;
        if (familyPartition.IsSingleFamily)
        {
            var frameworkReferences = FrameworkReferences.ForTree(path);
            DebugLog.Count($"framework metadata references ({frameworkReferences.Source})", frameworkReferences.References.Count);
            familyReferenceSets =
            [
                (new SourceFamilies.FamilyPlan(SourceFamilies.FamilyKind.None, null, [], [], [], []),
                    frameworkReferences,
                    OfferTreeReferences(new CompilationReferenceSet(frameworkReferences.References, path) { RestoreOffers = NuGetRestoreCache.GetReferencePaths(path) }, null, familyPartition.OffersShared))
            ];
        }
        else
        {
            familyReferenceSets = [];
            foreach (var plan in familyPartition.Families)
            {
                var familyBase = FrameworkReferences.ForFamily(path, plan.Moniker);
                DebugLog.Count($"framework metadata references ({familyBase.Source}, family {plan.Moniker})", familyBase.References.Count);
                familyReferenceSets.Add((plan, familyBase, OfferTreeReferences(new CompilationReferenceSet(familyBase.References, path) { RestoreOffers = NuGetRestoreCache.GetReferencePaths(path) }, plan, familyPartition.OffersShared)));
            }

            purlResolver.RegisterFamilyHomes(familyPartition.HomeByFile.Select(home => KeyValuePair.Create(home.Key, home.Value.Moniker)));
        }

        CompilationReferenceSet OfferTreeReferences(CompilationReferenceSet set, SourceFamilies.FamilyPlan? family, Func<string, bool> takesBuildOutput)
        {
            // A metadata copy of an assembly the tree builds from source (its own bin/ output, a
            // NuGet package of the same name) duplicates the source's types: extension calls into
            // it became ambiguous and bound to either copy depending on evaluation timing, so the
            // call graph changed between runs (issue #65). The source is the copy analyzed.
            // On a mixed tree a family is offered the output of its own projects only (and the
            // assemblies that sit under no project): the net8.0 build of a package that a modern
            // project restores must not stand in for the netstandard2.0 build of a library.
            foreach (var offer in buildOutputOffers)
            {
                // A DLL under the directory of a project with extern aliases (its lib/ folder,
                // its build output) belongs to that project's own compilation (issue #157).
                if (family is not null && !familyPartition.Offers(family, offer) || !takesBuildOutput(offer))
                {
                    continue;
                }

                set.AddBuildOutput(offer);
            }

            if (family is null)
            {
                foreach (var offer in restoreCacheOffers)
                {
                    set.AddRestoreCache(offer, NuGetRestoreCache.TryCreateUnpinnedReference);
                }
            }
            else
            {
                foreach (var offer in familyPartition.RestoreOffersFor(family, path, set).Where(offer => !TreeFrameworks.IsBuiltFromSource(path, offer)))
                {
                    set.AddRestoreCache(offer, NuGetRestoreCache.TryCreateUnpinnedReference);
                }
            }

            return set;
        }

        if (builtFromSourceSkipped > 0)
        {
            mergedDiagnostics.Add(string.Create(CultureInfo.InvariantCulture, $"{builtFromSourceSkipped} assembly reference(s) were left out of the source compilation because the tree builds an assembly of the same name from source; calls into those assemblies bind to the source."));
        }

        foreach (var familyDiagnostic in familyReferenceSets.SelectMany(family => family.Set.Diagnostics()).Distinct(StringComparer.Ordinal))
        {
            mergedDiagnostics.Add(familyDiagnostic);
        }

        if (familyPartition.IsSingleFamily)
        {
            if (purlResolver.UnionBindingDiagnostic(familyReferenceSets[0].Set.TreeBindings()) is { } unionBinding)
            {
                mergedDiagnostics.Add(unionBinding);
            }
        }
        else
        {
            // Each family's set answers for its own projects: another family's copy is not its
            // choice, and a clause two families share is reported once.
            foreach (var (plan, _, set) in familyReferenceSets)
            {
                if (purlResolver.UnionBindingDiagnostic(set.TreeBindings(), directory => familyPartition.OffersProject(plan, directory)) is { } unionBinding
                    && !mergedDiagnostics.Contains(unionBinding, StringComparer.Ordinal))
                {
                    mergedDiagnostics.Add(unionBinding);
                }
            }
        }

        var referenceList = familyReferenceSets[0].Set.References();
        DebugLog.Count("roslyn metadata references", familyReferenceSets.Sum(family => family.Set.References().Count));
        // Parsing dominates wall time on large trees and is embarrassingly parallel - one
        // tree per file, no shared state - so the read+parse pair runs on the same worker
        // team the symbol loop uses. Results land by index, so tree order (and therefore
        // every downstream order) stays the file order a sequential parse produced.
        var csharpSources = sourcesToInspect
            .Where(source => Path.GetExtension(source).Equals(Constants.CSharpSourceExtension, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var parsedCsharpTrees = new CSharpSyntaxTree?[csharpSources.Length];
        var parsedClassifications = new ReferenceSources.Classification?[csharpSources.Length];
        using (DebugLog.Phase("methods.parse-csharp"))
        {
            DedicatedStack.ForEach("Dosai parse csharp", Math.Max(1, MaxSymbolAnalysisWorkers), csharpSources.Length, index =>
            {
                if (SafeFileRead.TryReadAllText(csharpSources[index], out var content))
                {
                    var tree = CSharpSourceParser.Parse(content, csharpSources[index], path, familyPartition.ParseVersion(csharpSources[index]));
                    parsedCsharpTrees[index] = tree;
                    parsedClassifications[index] = ReferenceSources.Classify(tree);
                }
            });
        }

        // API-surface stubs compiled beside their implementation declare every member twice
        // and make binding nondeterministic (issue #69); they stay out of the compilation.
        var partition = ReferenceSources.Partition(
            parsedCsharpTrees.OfType<CSharpSyntaxTree>().ToList(),
            parsedClassifications.OfType<ReferenceSources.Classification>().ToList());
        var csharpTrees = partition.Kept;
        DebugLog.Count("reference-assembly sources skipped", partition.Skipped.Count);
        DebugLog.Count("reference-assembly sources trimmed", partition.Trimmed.Count);
        mergedDiagnostics.AddRange(ReferenceSources.Diagnostics(partition, TargetFrameworkDetection.ProjectContextRoot(Path.GetFullPath(path))));
        // Implicit-usings projects rely on global usings their compiler injects; without the
        // synthetic tree every BCL call in them fails to bind and vanishes from the graph.
        var globalUsings = GlobalUsings.Resolve(path);
        mergedDiagnostics.AddRange(globalUsings.Diagnostics);
        // The compilations: one per family on a mixed tree (issue #146), each family's trees in
        // file order with the shared implicit-usings tree first and the netstandard bridge trees
        // appended (compiled for call binding, never analyzed). A single-family tree builds the
        // one compilation it always did, from the same tree list in the same order.
        List<CSharpCompilation> csharpCompilations;
        Dictionary<string, CSharpCompilation> csharpHomeByPath;
        if (familyPartition.IsSingleFamily)
        {
            if (globalUsings.Tree is { } implicitUsingsTree)
            {
                csharpTrees.Insert(0, familyPartition.SingleVersion is { } singleVersion ? CSharpSourceParser.AtLanguageVersion(implicitUsingsTree, singleVersion.Version) : implicitUsingsTree);
            }

            var csharpCompilation = CSharpCompilation.Create(
                "Dosai.SourceAnalysis.CSharp",
                syntaxTrees: csharpTrees,
                references: referenceList,
                options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            csharpCompilations = [csharpCompilation];
            csharpHomeByPath = new Dictionary<string, CSharpCompilation>(SafeFileRead.PathComparer);
            foreach (var tree in csharpTrees)
            {
                csharpHomeByPath.TryAdd(tree.FilePath, csharpCompilation);
            }
        }
        else
        {
            var keptByPath = new Dictionary<string, CSharpSyntaxTree>(SafeFileRead.PathComparer);
            foreach (var tree in csharpTrees)
            {
                keptByPath.TryAdd(tree.FilePath, tree);
            }

            csharpCompilations = [];
            csharpHomeByPath = new Dictionary<string, CSharpCompilation>(SafeFileRead.PathComparer);
            // One compilation per plan, every tree of it at the plan's language version (issue
            // #149): a bridged tree whose home version differs is parsed again at the receiving
            // plan's, so a path can name several tree instances, one per compilation, and only
            // the home compilation's is analyzed.
            var compilationTrees = new SourceFamilies.CompilationTrees(keptByPath, globalUsings.Tree);
            foreach (var (plan, _, set) in familyReferenceSets)
            {
                var trees = compilationTrees.For(plan);
                if (trees.Count == 0)
                {
                    continue;
                }

                var compilation = CSharpCompilation.Create(
                    "Dosai.SourceAnalysis.CSharp",
                    syntaxTrees: trees,
                    references: set.References(),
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

        // A project whose references carry an extern alias compiles on its own (issue #157),
        // named as the project builds so an InternalsVisibleTo naming it keeps granting access,
        // against its family's base, the family's offers with its own directory's assemblies
        // instead of other aliased projects', its aliases applied by assembly name, and the rest
        // of the family as a compilation reference. A tree without aliases has no such plan.
        var aliasReferenceSets = new List<(string? Family, CompilationReferenceSet Set)>();
        AliasCompilations.Add(familyPartition, path, csharpCompilations, csharpHomeByPath, globalUsings.Tree?.FilePath, plan =>
        {
            var family = familyPartition.IsSingleFamily ? null : plan.Family;
            var familyBase = family is null ? FrameworkReferences.ForTree(path) : FrameworkReferences.ForFamily(path, family.Moniker);
            var set = OfferTreeReferences(new CompilationReferenceSet(familyBase.References, path) { RestoreOffers = NuGetRestoreCache.GetReferencePaths(path) }, family, offer => familyPartition.OffersAliasPlan(plan, offer));
            aliasReferenceSets.Add((family?.Moniker, set));
            foreach (var setDiagnostic in set.Diagnostics().Where(setDiagnostic => !mergedDiagnostics.Contains(setDiagnostic, StringComparer.Ordinal)))
            {
                mergedDiagnostics.Add(setDiagnostic);
            }

            return set.References(plan.Project.ByAssemblyName);
        }, mergedDiagnostics.Add);

        DebugLog.Count("csharp syntax trees", csharpCompilations.Sum(compilation => compilation.SyntaxTrees.Count()));
        var vbSources = sourcesToInspect
            .Where(source => Path.GetExtension(source).Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var parsedVbTrees = new VisualBasicSyntaxTree?[vbSources.Length];
        using (DebugLog.Phase("methods.parse-visualbasic"))
        {
            DedicatedStack.ForEach("Dosai parse visualbasic", Math.Max(1, MaxSymbolAnalysisWorkers), vbSources.Length,
                index => parsedVbTrees[index] = SafeFileRead.TryReadAllText(vbSources[index], out var content)
                    ? (VisualBasicSyntaxTree)VisualBasicSyntaxTree.ParseText(content, path: vbSources[index])
                    : null);
        }

        var vbTrees = parsedVbTrees.OfType<VisualBasicSyntaxTree>().ToList();
        List<VisualBasicCompilation> vbCompilations;
        Dictionary<string, VisualBasicCompilation> vbHomeByPath;
        if (familyPartition.IsSingleFamily)
        {
            var vbCompilation = VisualBasicCompilation.Create(
                "Dosai.SourceAnalysis.VisualBasic",
                syntaxTrees: vbTrees,
                references: referenceList,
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
            foreach (var (plan, _, set) in familyReferenceSets)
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
                    "Dosai.SourceAnalysis.VisualBasic",
                    syntaxTrees: trees,
                    references: set.References(),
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

        DebugLog.Count("visualbasic syntax trees", vbCompilations.Sum(compilation => compilation.SyntaxTrees.Count()));
        if (csharpCompilations.Sum(compilation => compilation.SyntaxTrees.Count()) > 0 || vbTrees.Count > 0)
        {
            foreach (var frameworkDiagnostic in familyReferenceSets.Select(family => family.Base.Diagnostic).OfType<string>().Distinct(StringComparer.Ordinal))
            {
                mergedDiagnostics.Add(frameworkDiagnostic);
            }
        }

        // Keyed lookups: a linear search per file was quadratic in the file count.
        var csharpTreesByPath = new Dictionary<string, CSharpSyntaxTree>(StringComparer.Ordinal);
        foreach (var compilation in csharpCompilations)
        {
            foreach (var tree in compilation.SyntaxTrees.OfType<CSharpSyntaxTree>())
            {
                // The tree a file is analyzed from is its home compilation's own instance: a
                // bridged copy in another compilation (another language version, or family) is
                // bound against, never read here.
                if (!csharpHomeByPath.TryGetValue(tree.FilePath, out var treeHome) || ReferenceEquals(treeHome, compilation))
                {
                    csharpTreesByPath.TryAdd(tree.FilePath, tree);
                }
            }
        }
        // An extern alias no reference carries is the build's CS0430 (issue #157): the calls
        // through it cannot bind, and the note names the alias and its project.
        if (ExternAliases.UnappliedDiagnostic(path, csharpTreesByPath.Values
                .Where(tree => csharpHomeByPath.ContainsKey(tree.FilePath))
                .Select(tree => ((SyntaxTree)tree, (Compilation)csharpHomeByPath[tree.FilePath]))) is { } unappliedAliases)
        {
            mergedDiagnostics.Add(unappliedAliases);
        }

        var vbTreesByPath = new Dictionary<string, VisualBasicSyntaxTree>(StringComparer.Ordinal);
        foreach (var tree in vbCompilations.SelectMany(compilation => compilation.SyntaxTrees).OfType<VisualBasicSyntaxTree>())
        {
            vbTreesByPath.TryAdd(tree.FilePath, tree);
        }

        // Dispatch indexes are built once, up front: they are shared read-only state for the
        // per-file workers below. Their instantiation evidence binds every member holding an
        // object creation, so the scan runs on the same worker team and gets its own phase
        // instead of hiding in the first file's slice of the symbol-analysis clock.
        var workerCount = Math.Max(1, MaxSymbolAnalysisWorkers);
        DebugLog.Count("symbol analysis workers", Math.Min(workerCount, Math.Max(1, sourcesToInspect.Count)));
        // Shared per-run memo for every string rendered from a symbol (signatures, display
        // strings, interface-name lists). One render and one retained string instance per
        // distinct symbol, no matter how many members or call sites mention it - the per-call
        // renders it replaces were both the walker's biggest cost and a per-mention duplicate
        // in every downstream MethodCalls/edge/node record (issue #65 memory scaling).
        var renderCache = new SourceRenderCache();
        using (DebugLog.Phase("methods.dispatch-index"))
        {
            foreach (var compilation in csharpCompilations)
            {
                dispatchIndexes[compilation] = DispatchResolver.SourceIndex.Create(compilation, workerCount);
            }

            foreach (var compilation in vbCompilations)
            {
                dispatchIndexes[compilation] = DispatchResolver.SourceIndex.Create(compilation, workerCount);
            }
        }

        // Call sites in a tree that other families compile too (a library referenced from
        // several families, issue #146) also look for implementers in those families: each
        // family's dispatch index knows only its own types.
        var dispatchSiblingsByPath = new Dictionary<string, DispatchResolver.SourceIndex[]>(SafeFileRead.PathComparer);
        if (!familyPartition.IsSingleFamily || familyPartition.AliasPlans.Count > 0)
        {
            var siblingLists = new Dictionary<string, List<DispatchResolver.SourceIndex>>(SafeFileRead.PathComparer);
            foreach (var compilation in csharpCompilations)
            {
                foreach (var tree in compilation.SyntaxTrees)
                {
                    if (csharpHomeByPath.TryGetValue(tree.FilePath, out var treeHome) && !ReferenceEquals(treeHome, compilation))
                    {
                        if (!siblingLists.TryGetValue(tree.FilePath, out var list))
                        {
                            siblingLists[tree.FilePath] = list = [];
                        }

                        list.Add(dispatchIndexes[compilation]);
                    }
                }
            }

            foreach (var compilation in vbCompilations)
            {
                foreach (var tree in compilation.SyntaxTrees)
                {
                    if (vbHomeByPath.TryGetValue(tree.FilePath, out var treeHome) && !ReferenceEquals(treeHome, compilation))
                    {
                        if (!siblingLists.TryGetValue(tree.FilePath, out var list))
                        {
                            siblingLists[tree.FilePath] = list = [];
                        }

                        list.Add(dispatchIndexes[compilation]);
                    }
                }
            }

            foreach (var (file, list) in siblingLists)
            {
                dispatchSiblingsByPath[file] = [.. list];
            }
        }

        using var symbolAnalysisPhase = DebugLog.Phase("methods.symbol-analysis");

        // The per-file body below is pure with respect to its file: everything it produces goes
        // into the per-file collector, and everything it reads (compilations, tree lookups,
        // dispatch indexes, the base path) is immutable by the time the first file starts. That
        // is what lets the same body run on one thread or on the worker team (issue #65).
        SourceFileSymbols AnalyzeSourceFile(string sourceFilePath)
        {
            var symbols = new SourceFileSymbols();
            var sourceMethods = symbols.Methods;
            var allUsingDirectives = symbols.UsingDirectives;
            var allMethodCalls = symbols.MethodCalls;
            var properties = symbols.Properties;
            var fields = symbols.Fields;
            var events = symbols.Events;
            var constructors = symbols.Constructors;
            var sourceDiagnostics = symbols.Diagnostics;
            var fileName = Path.GetFileName(sourceFilePath);
            // Computed once per file: it was rendered per member and per call site, a pure
            // function of (path, file) that left an identical string behind in every record.
            // Forward slashes on every OS: consumers match records against source paths.
            var relativePath = SourceDocumentPaths.RelativePath(path, sourceFilePath);
            var extn = Path.GetExtension(sourceFilePath);
            SemanticModel? model;
            CompilationUnitSyntax? csRoot = null;
            Microsoft.CodeAnalysis.VisualBasic.Syntax.CompilationUnitSyntax? vbRoot = null;

            if (extn.Equals(Constants.CSharpSourceExtension, StringComparison.OrdinalIgnoreCase))
            {
                if (!csharpTreesByPath.TryGetValue(sourceFilePath, out var tree))
                {
                    // The loop's `continue` over an unparseable file is an empty result here.
                    return symbols;
                }
                if (!csharpHomeByPath.TryGetValue(sourceFilePath, out var home))
                {
                    // A bridge tree never analyzes outside its home family.
                    return symbols;
                }
                csRoot = tree.GetCompilationUnitRoot();
                model = home.GetSemanticModel(tree);
            }
            else if (extn.Equals(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase))
            {
                if (!vbTreesByPath.TryGetValue(sourceFilePath, out var tree))
                {
                    return symbols;
                }
                if (!vbHomeByPath.TryGetValue(sourceFilePath, out var home))
                {
                    return symbols;
                }
                vbRoot = tree.GetCompilationUnitRoot();
                model = home.GetSemanticModel(tree);
            }
            else
            {
                return symbols;
            }

            if (OperationDepthGuard.Describe(model.SyntaxTree) is { } depthDiagnostic)
            {
                sourceDiagnostics.Add(depthDiagnostic);
            }


            var csMethodDeclarations = csRoot?.DescendantNodes().OfType<MethodDeclarationSyntax>();
            var vbMethodDeclarations = vbRoot?.DescendantNodes().OfType<MethodStatementSyntax>();

            // The file's own directives: the ones the parser wrote in for its project's global
            // usings (issue #110) are not declared by the file.
            var insertedUsings = csRoot is null ? null : GlobalUsings.InsertedSpan(csRoot.SyntaxTree);
            var csUsingDirectives = csRoot?.DescendantNodes().OfType<UsingDirectiveSyntax>()
                .Where(directive => insertedUsings is not { } inserted || !inserted.Contains(directive.Span));
            var vbImportsDirectives = vbRoot?.DescendantNodes().OfType<SimpleImportsClauseSyntax>();

            var csPropertyDeclarations = csRoot?.DescendantNodes().OfType<PropertyDeclarationSyntax>();
            var vbPropertyDeclarations = vbRoot?.DescendantNodes().OfType<PropertyStatementSyntax>();

            var csFieldDeclarations = csRoot?.DescendantNodes().OfType<FieldDeclarationSyntax>();
            var vbFieldDeclarations = vbRoot?.DescendantNodes().OfType<Microsoft.CodeAnalysis.VisualBasic.Syntax.FieldDeclarationSyntax>();

            var csEventDeclarations = csRoot?.DescendantNodes().OfType<EventDeclarationSyntax>();
            var csEventFieldDeclarations = csRoot?.DescendantNodes().OfType<EventFieldDeclarationSyntax>();
            var vbEventDeclarations = vbRoot?.DescendantNodes().OfType<EventStatementSyntax>();
            
            var csConstructorDeclarations = csRoot?.DescendantNodes().OfType<ConstructorDeclarationSyntax>();
            var vbConstructorDeclarations = vbRoot?.DescendantNodes().OfType<ConstructorBlockSyntax>();

            // C# method declarations
            if (csMethodDeclarations is not null)
            {
                foreach(var methodDeclaration in csMethodDeclarations)
                {
                    var modifiers = methodDeclaration.Modifiers;
                    var methodSymbol = model.GetDeclaredSymbol(methodDeclaration);
                    var codeSpan = methodDeclaration.SyntaxTree.GetLineSpan(methodDeclaration.Span);
                    var lineNumber = codeSpan.StartLinePosition.Line + 1;
                    var columnNumber = codeSpan.Span.Start.Character + 1;

                    if (methodSymbol is not null)
                    {
                        // Get the containing type for inheritance information
                        var containingType = methodSymbol.ContainingType;
                        var baseType = containingType?.BaseType?.Name;
                        var implementedInterfaces = renderCache.InterfaceNames(containingType);
                        var metadataToken = 0;
                        if (SymbolEqualityComparer.Default.Equals(methodSymbol.ContainingAssembly, model.Compilation.Assembly))
                        {
                            metadataToken = methodSymbol.MetadataToken;
                        }
                        var isGenericMethod = methodSymbol.IsGenericMethod;
                        List<string> genericParameters = methodSymbol.TypeParameters.Select(tp => tp.Name).ToList();
                        sourceMethods.Add(new Method
                        {
                            Path = relativePath,
                            FileName = fileName,
                            Assembly = renderCache.Display(methodSymbol.ContainingAssembly),
                            Module = renderCache.Display(methodSymbol.ContainingModule),
                            Namespace = renderCache.Display(methodSymbol.ContainingNamespace),
                            ClassName = GetNamedContainingTypeName(methodSymbol),
                            Attributes = TitleCase(string.Join(", ", modifiers)),
                            Name = methodSymbol.Name,
                            ReturnType = methodSymbol.ReturnType.ToDisplayString(),
                            LineNumber = lineNumber,
                            ColumnNumber = columnNumber,
                            Parameters = methodSymbol.Parameters.Select(p => new Parameter
                            {
                                Name = p.Name,
                                Type = TitleCase(p.Type.ToString()!),
                                TypeFullName = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                                IsGenericParameter = p.Type is ITypeParameterSymbol
                            }).ToList(),
                            CustomAttributes = ExtractCustomAttributes(methodSymbol, sourceDiagnostics),
                            BaseType = baseType,
                            ImplementedInterfaces = implementedInterfaces,
                            MetadataToken = metadataToken,
                            SourceSignature = renderCache.Signature(methodSymbol),
                            TypeParameterCounts = TypeParameterCountsOf(methodSymbol),
                            IsGenericMethod = isGenericMethod,
                            GenericParameters = genericParameters,
                        });
                    }
                }
            }

            // Top-level statements (the default `dotnet new console` template) have no
            // MethodDeclarationSyntax, so the compiler-synthesized `<Main>$` never reached the
            // method inventory, a modern CLI was invisible to methods, entry points, and every
            // consumer of the reachability index. Resolve the synthesized symbol from the first
            // global statement and emit it like a declared method; its SourceSignature matches the
            // call-graph node id the operation walkers already produce for global statements.
            var globalStatements = csRoot?.Members.OfType<GlobalStatementSyntax>().ToList();
            if (globalStatements is { Count: > 0 } && model.GetEnclosingSymbol(globalStatements[0].Statement.SpanStart) is IMethodSymbol { Name: "<Main>$" } topLevelMain)
            {
                var mainSpan = globalStatements[0].Statement.SyntaxTree.GetLineSpan(globalStatements[0].Statement.Span);
                sourceMethods.Add(new Method
                {
                    Path = relativePath,
                    FileName = fileName,
                    Assembly = renderCache.Display(topLevelMain.ContainingAssembly),
                    Module = renderCache.Display(topLevelMain.ContainingModule),
                    Namespace = renderCache.Display(topLevelMain.ContainingNamespace),
                    ClassName = topLevelMain.ContainingType.Name,
                    Attributes = "Static",
                    Name = topLevelMain.Name,
                    ReturnType = topLevelMain.ReturnType.ToDisplayString(),
                    LineNumber = mainSpan.StartLinePosition.Line + 1,
                    ColumnNumber = mainSpan.StartLinePosition.Character + 1,
                    Parameters = topLevelMain.Parameters.Select(p => new Parameter
                    {
                        Name = p.Name,
                        Type = TitleCase(p.Type.ToString()!),
                        TypeFullName = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                        IsGenericParameter = p.Type is ITypeParameterSymbol
                    }).ToList(),
                    CustomAttributes = [],
                    BaseType = null,
                    ImplementedInterfaces = [],
                    SourceSignature = renderCache.Signature(topLevelMain),
                    TypeParameterCounts = TypeParameterCountsOf(topLevelMain)
                });
            }

            // VB method declarations
            if (vbMethodDeclarations is not null)
            {
                foreach(var methodDeclaration in vbMethodDeclarations)
                {
                    var modifiers = methodDeclaration.Modifiers;
                    var method = model.GetDeclaredSymbol(methodDeclaration);
                    var codeSpan = methodDeclaration.SyntaxTree.GetLineSpan(methodDeclaration.Span);
                    var lineNumber = codeSpan.StartLinePosition.Line + 1;
                    var columnNumber = codeSpan.Span.Start.Character + 1;

                    if (method is not null)
                    {
                        // Get inheritance information
                        var containingType = method.ContainingType;
                        var baseType = containingType?.BaseType?.Name;
                        var implementedInterfaces = renderCache.InterfaceNames(containingType);
                        var metadataToken = 0;
                        if (SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, model.Compilation.Assembly))
                        {
                            metadataToken = method.MetadataToken;
                        }
                        sourceMethods.Add(new Method
                        {
                            Path = relativePath,
                            FileName = fileName,
                            Assembly = renderCache.Display(method.ContainingAssembly),
                            Module = renderCache.Display(method.ContainingModule),
                            Namespace = renderCache.Display(method.ContainingNamespace),
                            ClassName = method.ContainingType.Name,
                            Attributes = TitleCase(string.Join(", ", modifiers)),
                            Name = method.Name,
                            ReturnType = method.ReturnType.Name,
                            LineNumber = lineNumber,
                            ColumnNumber = columnNumber,
                            Parameters = method.Parameters.Select(p => new Parameter {
                                Name = p.Name,
                                Type = TitleCase(p.Type.ToString()!),
                                TypeFullName = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                            }).ToList(),
                            CustomAttributes = ExtractCustomAttributes(method, sourceDiagnostics),
                            BaseType = baseType,
                            ImplementedInterfaces = implementedInterfaces,
                            MetadataToken = metadataToken,
                            SourceSignature = renderCache.Signature(method),
                            TypeParameterCounts = TypeParameterCountsOf(method)
                        });
                    }
                }
            }

            // C# property declarations
            if (csPropertyDeclarations is not null)
            {
                foreach(var propertyDeclaration in csPropertyDeclarations)
                {
                    var modifiers = propertyDeclaration.Modifiers;
                    var propertySymbol = model.GetDeclaredSymbol(propertyDeclaration);
                    var codeSpan = propertyDeclaration.SyntaxTree.GetLineSpan(propertyDeclaration.Span);
                    var lineNumber = codeSpan.StartLinePosition.Line + 1;
                    var columnNumber = codeSpan.Span.Start.Character + 1;

                    if (propertySymbol is not null)
                    {
                        // Get inheritance information
                        var containingType = propertySymbol.ContainingType;
                        var baseType = containingType?.BaseType?.Name;
                        var implementedInterfaces = renderCache.InterfaceNames(containingType);
                        var metadataToken = 0;
                        if (SymbolEqualityComparer.Default.Equals(propertySymbol.ContainingAssembly, model.Compilation.Assembly))
                        {
                            metadataToken = propertySymbol.MetadataToken;
                        }
                        properties.Add(new PropertyInfo
                        {
                            Path = relativePath,
                            FileName = fileName,
                            Assembly = renderCache.Display(propertySymbol.ContainingAssembly),
                            Module = renderCache.Display(propertySymbol.ContainingModule),
                            Namespace = renderCache.Display(propertySymbol.ContainingNamespace),
                            ClassName = GetNamedContainingTypeName(propertySymbol),
                            Attributes = TitleCase(string.Join(", ", modifiers)),
                            Name = propertySymbol.Name,
                            Type = propertySymbol.Type.Name,
                            TypeFullName = propertySymbol.Type.ToDisplayString(),
                            LineNumber = lineNumber,
                            ColumnNumber = columnNumber,
                            CustomAttributes = ExtractCustomAttributes(propertySymbol, sourceDiagnostics),
                            HasGetter = propertySymbol.GetMethod is not null,
                            HasSetter = propertySymbol.SetMethod is not null,
                            Implements = propertySymbol.ExplicitInterfaceImplementations.Select(i => i.ToDisplayString()).ToList(),
                            BaseType = baseType,
                            ImplementedInterfaces = implementedInterfaces,
                            MetadataToken = metadataToken
                        });
                        if (propertySymbol.GetMethod is not null)
                        {
                            var getterMethod = CreateMethodFromSymbol(propertySymbol.GetMethod, model, relativePath, fileName, lineNumber, columnNumber, sourceDiagnostics, renderCache);
                            sourceMethods.Add(getterMethod);    
                        }
                        if (propertySymbol.SetMethod is not null)
                        {
                            var setterMethod = CreateMethodFromSymbol(propertySymbol.SetMethod, model, relativePath, fileName, lineNumber, columnNumber, sourceDiagnostics, renderCache);
                            sourceMethods.Add(setterMethod);
                        }
                    }
                }
            }

            // VB property declarations
            if (vbPropertyDeclarations is not null)
            {
                foreach(var propertyDeclaration in vbPropertyDeclarations)
                {
                    var modifiers = propertyDeclaration.Modifiers;
                    var propertySymbol = model.GetDeclaredSymbol(propertyDeclaration);
                    var codeSpan = propertyDeclaration.SyntaxTree.GetLineSpan(propertyDeclaration.Span);
                    var lineNumber = codeSpan.StartLinePosition.Line + 1;
                    var columnNumber = codeSpan.Span.Start.Character + 1;

                    if (propertySymbol is not null)
                    {
                        // Get inheritance information
                        var containingType = propertySymbol.ContainingType;
                        var baseType = containingType?.BaseType?.Name;
                        var implementedInterfaces = renderCache.InterfaceNames(containingType);
                        var metadataToken = 0;
                        if (SymbolEqualityComparer.Default.Equals(propertySymbol.ContainingAssembly, model.Compilation.Assembly))
                        {
                            metadataToken = propertySymbol.MetadataToken;
                        }
                        properties.Add(new PropertyInfo
                        {
                            Path = relativePath,
                            FileName = fileName,
                            Assembly = renderCache.Display(propertySymbol.ContainingAssembly),
                            Module = renderCache.Display(propertySymbol.ContainingModule),
                            Namespace = renderCache.Display(propertySymbol.ContainingNamespace),
                            ClassName = GetNamedContainingTypeName(propertySymbol),
                            Attributes = TitleCase(string.Join(", ", modifiers)),
                            Name = propertySymbol.Name,
                            Type = propertySymbol.Type.Name,
                            TypeFullName = propertySymbol.Type.ToDisplayString(),
                            LineNumber = lineNumber,
                            ColumnNumber = columnNumber,
                            CustomAttributes = ExtractCustomAttributes(propertySymbol, sourceDiagnostics),
                            HasGetter = propertySymbol.GetMethod is not null,
                            HasSetter = propertySymbol.SetMethod is not null,
                            Implements = propertySymbol.ExplicitInterfaceImplementations.Select(i => i.ToDisplayString()).ToList(),
                            BaseType = baseType,
                            ImplementedInterfaces = implementedInterfaces,
                            MetadataToken = metadataToken
                        });
                        if (propertySymbol.GetMethod is not null)
                        {
                            var getterMethod = CreateMethodFromSymbol(propertySymbol.GetMethod, model, relativePath, fileName, lineNumber, columnNumber, sourceDiagnostics, renderCache);
                            sourceMethods.Add(getterMethod);
                        }

                        if (propertySymbol.SetMethod is not null)
                        {
                            var setterMethod = CreateMethodFromSymbol(propertySymbol.SetMethod, model, relativePath, fileName, lineNumber, columnNumber, sourceDiagnostics, renderCache);
                            sourceMethods.Add(setterMethod);
                        }
                    }
                }
            }

            // C# field declarations
            if (csFieldDeclarations is not null)
            {
                foreach(var fieldDeclaration in csFieldDeclarations)
                {
                    var modifiers = fieldDeclaration.Modifiers;
                    var variables = fieldDeclaration.Declaration.Variables;
                    var type = fieldDeclaration.Declaration.Type;
                    var typeSymbol = model.GetSymbolInfo(type).Symbol as ITypeSymbol;
                    // Get inheritance information for the containing type
                    INamedTypeSymbol? containingTypeSymbol = null;
                    if (fieldDeclaration.Parent is not null)
                    {
                        containingTypeSymbol = model.GetDeclaredSymbol(fieldDeclaration.Parent) as INamedTypeSymbol;
                    }
                    var baseType = containingTypeSymbol?.BaseType?.ToDisplayString();
                    var implementedInterfaces = containingTypeSymbol?.AllInterfaces.Select(i => i.ToDisplayString()).ToList();
                    
                    foreach(var variable in variables)
                    {
                        var codeSpan = variable.SyntaxTree.GetLineSpan(variable.Span);
                        var lineNumber = codeSpan.StartLinePosition.Line + 1;
                        var columnNumber = codeSpan.Span.Start.Character + 1;
                        var metadataToken = 0;
                        fields.Add(new FieldInfo
                        {
                            Path = relativePath,
                            FileName = fileName,
                            Assembly = SourceAssemblyDisplays.AssemblyDisplay(model.Compilation.Assembly),
                            Module = SourceAssemblyDisplays.ModuleDisplay(model.Compilation.Assembly.Modules.FirstOrDefault()),
                            Namespace = containingTypeSymbol?.ContainingNamespace?.ToDisplayString() ?? SourceAssemblyDisplays.Name(model.Compilation.Assembly),
                            ClassName = GetContainingTypeName(fieldDeclaration),
                            Attributes = TitleCase(string.Join(", ", modifiers)),
                            Name = variable.Identifier.Text,
                            Type = typeSymbol?.Name ?? type.ToString(),
                            TypeFullName = typeSymbol?.ToDisplayString() ?? type.ToString(),
                            LineNumber = lineNumber,
                            ColumnNumber = columnNumber,
                            CustomAttributes = fieldDeclaration.AttributeLists.SelectMany(al => 
                                al.Attributes.Select(attr => {
                                    var attrSymbol = model.GetSymbolInfo(attr).Symbol;
                                    return new CustomAttributeInfo {
                                        Name = attrSymbol?.ContainingType.Name,
                                        FullName = attrSymbol?.ContainingType.ToDisplayString(),
                                        ConstructorArguments = attr.ArgumentList?.Arguments.Select(arg => new CustomAttributeArgumentInfo { Value = arg.Expression.ToString() }).ToList() ??
                                                               [],
                                        NamedArguments = []
                                    };
                                })).ToList(),
                            BaseType = baseType,
                            ImplementedInterfaces = implementedInterfaces,
                            MetadataToken = metadataToken
                        });
                    }
                }
            }

            // VB field declarations
            if (vbFieldDeclarations is not null)
            {
                foreach(var fieldDeclaration in vbFieldDeclarations)
                {
                    var modifiers = fieldDeclaration.Modifiers;
                    var variables = fieldDeclaration.Declarators;
                    var firstVariable = variables.FirstOrDefault();
                    var asClause = firstVariable?.AsClause as SimpleAsClauseSyntax;
                    var type = asClause?.Type;
                    var typeSymbol = type is not null ? model.GetSymbolInfo(type).Symbol as ITypeSymbol : null;
                    // Get inheritance information for the containing type
                    INamedTypeSymbol? containingTypeSymbol = null;
                    if (fieldDeclaration.Parent is not null)
                    {
                        if (model is not null)
                            containingTypeSymbol = model.GetDeclaredSymbol(fieldDeclaration.Parent) as INamedTypeSymbol;
                    }
                    var baseType = containingTypeSymbol?.BaseType?.Name;
                    var implementedInterfaces = containingTypeSymbol?.AllInterfaces.Select(i => i.Name).ToList();
                    if (model is not null)
                    {
                        foreach(var variable in variables)
                        {
                            var codeSpan = variable.SyntaxTree.GetLineSpan(variable.Span);
                            var lineNumber = codeSpan.StartLinePosition.Line + 1;
                            var columnNumber = codeSpan.Span.Start.Character + 1;
                            var metadataToken = 0;
                            fields.Add(new FieldInfo
                            {
                                Path = relativePath,
                                FileName = fileName,
                                Assembly = SourceAssemblyDisplays.AssemblyDisplay(model?.Compilation.Assembly),
                                Module = SourceAssemblyDisplays.ModuleDisplay(model?.Compilation.Assembly.Modules.FirstOrDefault()),
                                Namespace = containingTypeSymbol?.ContainingNamespace?.ToDisplayString() ?? SourceAssemblyDisplays.Name(model?.Compilation.Assembly),
                                ClassName = GetContainingTypeNameVb(fieldDeclaration), // Use VB-specific method
                                Attributes = TitleCase(string.Join(", ", modifiers)),
                                Name = variable.Names.FirstOrDefault()?.Identifier.Text ?? "",
                                Type = typeSymbol?.Name ?? type?.ToString() ?? "Unknown",
                                TypeFullName = typeSymbol?.ToDisplayString() ?? type?.ToString(),
                                LineNumber = lineNumber,
                                ColumnNumber = columnNumber,
                                CustomAttributes = fieldDeclaration.AttributeLists.SelectMany(al => 
                                    al.Attributes.Select(attr => {
                                        var attrSymbol = model.GetSymbolInfo(attr).Symbol;
                                        return new CustomAttributeInfo {
                                            Name = attrSymbol?.ContainingType.Name,
                                            FullName = attrSymbol?.ContainingType.ToDisplayString(),
                                            ConstructorArguments = attr.ArgumentList?.Arguments.Select(arg => new CustomAttributeArgumentInfo { Value = arg.GetExpression().ToString() }).ToList() ??
                                                                   [],
                                            NamedArguments = []
                                        };
                                    })).ToList(),
                                BaseType = baseType,
                                ImplementedInterfaces = implementedInterfaces,
                                MetadataToken = metadataToken
                            });
                        }
                    }
                }
            }

            // C# event declarations
            if (csEventDeclarations is not null)
            {
                foreach(var eventDeclaration in csEventDeclarations)
                {
                    var modifiers = eventDeclaration.Modifiers;
                    var eventSymbol = model.GetDeclaredSymbol(eventDeclaration);
                    var codeSpan = eventDeclaration.SyntaxTree.GetLineSpan(eventDeclaration.Span);
                    var lineNumber = codeSpan.StartLinePosition.Line + 1;
                    var columnNumber = codeSpan.Span.Start.Character + 1;

                    if (eventSymbol is not null)
                    {
                        // Get inheritance information
                        var containingType = eventSymbol.ContainingType;
                        var baseType = containingType?.BaseType?.Name;
                        var implementedInterfaces = renderCache.InterfaceNames(containingType);
                        var metadataToken = 0;
                        if (SymbolEqualityComparer.Default.Equals(eventSymbol.ContainingAssembly, model?.Compilation.Assembly))
                        {
                            metadataToken = eventSymbol.MetadataToken;
                        }
                        events.Add(new EventInfo
                        {
                            Path = relativePath,
                            FileName = fileName,
                            Assembly = renderCache.Display(eventSymbol.ContainingAssembly),
                            Module = renderCache.Display(eventSymbol.ContainingModule),
                            Namespace = renderCache.Display(eventSymbol.ContainingNamespace),
                            ClassName = GetNamedContainingTypeName(eventSymbol),
                            Attributes = TitleCase(string.Join(", ", modifiers)),
                            Name = eventSymbol.Name,
                            Type = eventSymbol.Type.Name,
                            TypeFullName = eventSymbol.Type.ToDisplayString(),
                            LineNumber = lineNumber,
                            ColumnNumber = columnNumber,
                            CustomAttributes = ExtractCustomAttributes(eventSymbol, sourceDiagnostics),
                            BaseType = baseType,
                            ImplementedInterfaces = implementedInterfaces,
                            MetadataToken = metadataToken
                        });
                    }
                }
            }

            // C# event field declarations
            if (csEventFieldDeclarations is not null)
            {
                foreach(var eventFieldDeclaration in csEventFieldDeclarations)
                {
                    var modifiers = eventFieldDeclaration.Modifiers;
                    var variables = eventFieldDeclaration.Declaration.Variables;
                    var type = eventFieldDeclaration.Declaration.Type;
                    var typeSymbol = model.GetSymbolInfo(type).Symbol as ITypeSymbol;
                    
                    foreach(var variable in variables)
                    {
                        // A field-like event's declarator declares the event itself: Roslyn hands
                        // back an IEventSymbol there, never an IFieldSymbol. Casting to the field
                        // symbol left it null for every such event, so each one reported the
                        // compilation's name as its namespace, no interfaces and no token.
                        var eventSymbol = model.GetDeclaredSymbol(variable) as IEventSymbol;
                        var codeSpan = variable.SyntaxTree.GetLineSpan(variable.Span);
                        var lineNumber = codeSpan.StartLinePosition.Line + 1;
                        var columnNumber = codeSpan.Span.Start.Character + 1;
                        // Get inheritance information
                        var containingType = eventSymbol?.ContainingType;
                        var baseType = containingType?.BaseType?.Name;
                        var implementedInterfaces = renderCache.InterfaceNames(containingType);
                        var metadataToken = 0;
                        if (eventSymbol is not null && SymbolEqualityComparer.Default.Equals(eventSymbol.ContainingAssembly, model?.Compilation.Assembly))
                        {
                            metadataToken = eventSymbol.MetadataToken;
                        }
                        var eventType = eventSymbol?.Type ?? typeSymbol;
                        events.Add(new EventInfo
                        {
                            Path = relativePath,
                            FileName = fileName,
                            Assembly = eventSymbol is not null ? renderCache.Display(eventSymbol.ContainingAssembly) : SourceAssemblyDisplays.AssemblyDisplay(model?.Compilation.Assembly),
                            Module = eventSymbol is not null ? renderCache.Display(eventSymbol.ContainingModule) : SourceAssemblyDisplays.ModuleDisplay(model?.Compilation.Assembly.Modules.FirstOrDefault()),
                            Namespace = eventSymbol is not null ? renderCache.Display(eventSymbol.ContainingNamespace) : SourceAssemblyDisplays.Name(model?.Compilation.Assembly),
                            ClassName = eventSymbol is null ? GetContainingTypeName(eventFieldDeclaration) : GetNamedContainingTypeName(eventSymbol),
                            Attributes = TitleCase(string.Join(", ", modifiers)),
                            Name = variable.Identifier.Text,
                            Type = eventType?.Name ?? type.ToString(),
                            TypeFullName = eventType?.ToDisplayString() ?? type.ToString(),
                            LineNumber = lineNumber,
                            ColumnNumber = columnNumber,
                            CustomAttributes = eventFieldDeclaration.AttributeLists.SelectMany(al => 
                                al.Attributes.Select(attr => {
                                    var attrSymbol = model.GetSymbolInfo(attr).Symbol;
                                    return new CustomAttributeInfo {
                                        Name = attrSymbol?.ContainingType.Name,
                                        FullName = attrSymbol?.ContainingType.ToDisplayString(),
                                        ConstructorArguments = attr.ArgumentList?.Arguments.Select(arg => new CustomAttributeArgumentInfo { Value = arg.Expression.ToString() }).ToList() ??
                                                               [],
                                        NamedArguments = []
                                    };
                                })).ToList(),
                            BaseType = baseType,
                            ImplementedInterfaces = implementedInterfaces,
                            MetadataToken = metadataToken
                        });
                    }
                }
            }

            // VB event declarations
            if (vbEventDeclarations is not null)
            {
                foreach(var eventDeclaration in vbEventDeclarations)
                {
                    var modifiers = eventDeclaration.Modifiers;
                    var eventSymbol = model.GetDeclaredSymbol(eventDeclaration);
                    var codeSpan = eventDeclaration.SyntaxTree.GetLineSpan(eventDeclaration.Span);
                    var lineNumber = codeSpan.StartLinePosition.Line + 1;
                    var columnNumber = codeSpan.Span.Start.Character + 1;

                    if (eventSymbol is not null)
                    {
                        // Get inheritance information
                        var containingType = eventSymbol.ContainingType;
                        var baseType = containingType?.BaseType?.Name;
                        var implementedInterfaces = renderCache.InterfaceNames(containingType);
                        var metadataToken = 0;
                        if (SymbolEqualityComparer.Default.Equals(eventSymbol.ContainingAssembly, model?.Compilation.Assembly))
                        {
                            metadataToken = eventSymbol.MetadataToken;
                        }
                        events.Add(new EventInfo
                        {
                            Path = relativePath,
                            FileName = fileName,
                            Assembly = renderCache.Display(eventSymbol.ContainingAssembly),
                            Module = renderCache.Display(eventSymbol.ContainingModule),
                            Namespace = renderCache.Display(eventSymbol.ContainingNamespace),
                            ClassName = GetNamedContainingTypeName(eventSymbol),
                            Attributes = TitleCase(string.Join(", ", modifiers)),
                            Name = eventSymbol.Name,
                            Type = eventSymbol.Type.Name,
                            TypeFullName = eventSymbol.Type.ToDisplayString(),
                            LineNumber = lineNumber,
                            ColumnNumber = columnNumber,
                            CustomAttributes = ExtractCustomAttributes(eventSymbol, sourceDiagnostics),
                            BaseType = baseType,
                            ImplementedInterfaces = implementedInterfaces,
                            MetadataToken = metadataToken
                        });
                    }
                }
            }

            // C# constructor declarations
            if (csConstructorDeclarations is not null)
            {
                foreach(var constructorDeclaration in csConstructorDeclarations)
                {
                    var modifiers = constructorDeclaration.Modifiers;
                    var constructorSymbol = model.GetDeclaredSymbol(constructorDeclaration);
                    var codeSpan = constructorDeclaration.SyntaxTree.GetLineSpan(constructorDeclaration.Span);
                    var lineNumber = codeSpan.StartLinePosition.Line + 1;
                    var columnNumber = codeSpan.Span.Start.Character + 1;
                    var metadataToken = 0;
                    if (constructorSymbol is not null)
                    {
                        // Get inheritance information
                        var containingType = constructorSymbol.ContainingType;
                        var baseType = containingType?.BaseType?.Name;
                        var implementedInterfaces = renderCache.InterfaceNames(containingType);
                        if (SymbolEqualityComparer.Default.Equals(constructorSymbol.ContainingAssembly, model?.Compilation.Assembly))
                        {
                            metadataToken = constructorSymbol.MetadataToken;
                        }
                        var isGenericMethod = constructorSymbol.IsGenericMethod;
                        List<string> genericParameters = [];
                        if (constructorSymbol.ContainingType?.IsGenericType ?? false)
                        {
                            genericParameters = constructorSymbol.ContainingType.TypeParameters.Select(tp => tp.Name).ToList();
                        }
                        constructors.Add(new ConstructorInfo
                        {
                            Path = relativePath,
                            FileName = fileName,
                            Assembly = renderCache.Display(constructorSymbol.ContainingAssembly),
                            Module = renderCache.Display(constructorSymbol.ContainingModule),
                            Namespace = renderCache.Display(constructorSymbol.ContainingNamespace),
                            ClassName = containingType?.Name,
                            Attributes = TitleCase(string.Join(", ", modifiers)),
                            Name = containingType?.Name,
                            ReturnType = "Void",
                            LineNumber = lineNumber,
                            ColumnNumber = columnNumber,
                            IsGenericMethod = isGenericMethod,
                            GenericParameters = genericParameters,
                            Parameters = constructorSymbol.Parameters.Select(p => new Parameter
                            {
                                Name = p.Name,
                                Type = TitleCase(p.Type.ToString()!),
                                TypeFullName = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                                IsGenericParameter = p.Type is ITypeParameterSymbol
                            }).ToList(),
                            CustomAttributes = ExtractCustomAttributes(constructorSymbol, sourceDiagnostics),
                            IsStatic = constructorSymbol.IsStatic,
                            BaseType = baseType,
                            ImplementedInterfaces = implementedInterfaces,
                            MetadataToken = metadataToken
                        });
                    }
                }
            }

            // VB constructor declarations
            if (vbConstructorDeclarations is not null)
            {
                foreach(var constructorDeclaration in vbConstructorDeclarations)
                {
                    var ctorStmt = constructorDeclaration.SubNewStatement;
                    if (ctorStmt is not null)
                    {
                        var modifiers = ctorStmt.Modifiers;
                        var constructorSymbol = model.GetDeclaredSymbol(ctorStmt);
                        var codeSpan = ctorStmt.SyntaxTree.GetLineSpan(ctorStmt.Span);
                        var lineNumber = codeSpan.StartLinePosition.Line + 1;
                        var columnNumber = codeSpan.Span.Start.Character + 1;

                        if (constructorSymbol is not null)
                        {
                            // Get inheritance information
                            var containingType = constructorSymbol.ContainingType;
                            var baseType = containingType?.BaseType?.Name;
                            var implementedInterfaces = renderCache.InterfaceNames(containingType);
                            var metadataToken = 0;
                            if (SymbolEqualityComparer.Default.Equals(constructorSymbol.ContainingAssembly, model?.Compilation.Assembly))
                            {
                                metadataToken = constructorSymbol.MetadataToken;
                            }
                            constructors.Add(new ConstructorInfo
                            {
                                Path = relativePath,
                                FileName = fileName,
                                Assembly = renderCache.Display(constructorSymbol.ContainingAssembly),
                                Module = renderCache.Display(constructorSymbol.ContainingModule),
                                Namespace = renderCache.Display(constructorSymbol.ContainingNamespace),
                                ClassName = GetNamedContainingTypeName(constructorSymbol),
                                Attributes = TitleCase(string.Join(", ", modifiers)),
                                Name = constructorSymbol.ContainingType.Name,
                                ReturnType = "Void",
                                LineNumber = lineNumber,
                                ColumnNumber = columnNumber,
                                Parameters = constructorSymbol.Parameters.Select(p => new Parameter {
                                    Name = p.Name,
                                    Type = TitleCase(p.Type.ToString()!),
                                    // The constructor's node id is built from this, as its call rows' ids are.
                                    TypeFullName = p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                                }).ToList(),
                                CustomAttributes = ExtractCustomAttributes(constructorSymbol, sourceDiagnostics),
                                IsStatic = constructorSymbol.IsStatic,
                                BaseType = baseType,
                                ImplementedInterfaces = implementedInterfaces,
                                MetadataToken = metadataToken
                            });
                        }
                    }
                }
            }

            // using declarations
            if (csUsingDirectives is not null)
            {
                foreach(var usingDirective in csUsingDirectives)
                {
                    var name = usingDirective.Name?.ToFullString();
                    var namespaceType = usingDirective.NamespaceOrType.ToFullString();
                    var location = usingDirective.GetLocation().GetLineSpan().StartLinePosition;
                    var lineNumber = location.Line + 1;
                    var columnNumber = location.Character + 1;
                    var namespaceMembers = new List<string>();
                    var assembly = string.Empty;
                    var module = string.Empty;

                    if (usingDirective.Name is not null)
                    {
                        var nsSymbol = ResolveNamespaceSymbol(model.GetSymbolInfo(usingDirective.Name));

                        if (nsSymbol is not null)
                        {
                            var nsMembers = nsSymbol.GetNamespaceMembers();
                            // Ordinal order: the symbol table's order differs between the runtimes a base
                            // can come from (macOS and Linux disagreed).
                            namespaceMembers.AddRange(nsMembers.Select(m => m.Name).Order(StringComparer.Ordinal));
                            assembly = nsSymbol.ContainingAssembly?.ToDisplayString();
                            module = nsSymbol.ContainingModule?.ToDisplayString();
                            namespaceType = nsSymbol.ContainingNamespace?.ToDisplayString();
                        }
                    }

                    allUsingDirectives.Add(new Dependency
                    {
                        Path = relativePath,
                        FileName = fileName,
                        Assembly = assembly,
                        Module = module,
                        Namespace = namespaceType,
                        Name = name,
                        LineNumber = lineNumber,
                        ColumnNumber = columnNumber,
                        NamespaceMembers = namespaceMembers
                    });
                }
            }

            // File-based app packages: `#:package Id@Version` (or `#:sdk`-scoped variants) are the
            // only place a `dotnet run app.cs` app declares its NuGet references, so they surface
            // as dependencies the way `#r "nuget: ..."` does for F# scripts. The directives parse
            // as IgnoredDirectiveTrivia under the FileBasedProgram feature; the other `#:`
            // kinds (property, sdk, include, project) carry no package identity.
            if (csRoot is not null)
            {
                foreach (var directive in csRoot.DescendantTrivia(descendIntoTrivia: true))
                {
                    if (!directive.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.IgnoredDirectiveTrivia))
                    {
                        continue;
                    }

                    var directiveText = directive.ToString().Trim();
                    if (!directiveText.StartsWith("#:", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    // `#:package Id@Version`, optionally followed by RC2's `Name=Value` item metadata.
                    var packageMatch = PackageDirectiveRegex().Match(directiveText);
                    if (!packageMatch.Success)
                    {
                        continue;
                    }

                    var directiveSpan = directive.GetLocation().GetLineSpan().StartLinePosition;
                    allUsingDirectives.Add(new Dependency
                    {
                        Path = relativePath,
                        FileName = fileName,
                        Assembly = string.Empty,
                        Module = "FileBasedApp",
                        Namespace = "nuget",
                        Name = packageMatch.Groups[1].Value,
                        LineNumber = directiveSpan.Line + 1,
                        ColumnNumber = directiveSpan.Character + 1,
                        NamespaceMembers = [],
                        DeclaredPurl = PackageUrlResolver.DeclaredNuGetPurl(packageMatch.Groups[1].Value, packageMatch.Groups[2].Value)
                    });
                }
            }

            // import declarations
            if (vbImportsDirectives is not null)
            {
                foreach(var importDirective in vbImportsDirectives)
                {
                    var name = importDirective.Name?.ToFullString().Trim();
                    var namespaceType = importDirective.Alias?.ToFullString();
                    var location = importDirective.GetLocation().GetLineSpan().StartLinePosition;
                    var lineNumber = location.Line + 1;
                    var columnNumber = location.Character + 1;
                    var namespaceMembers = new List<string>();
                    var assembly = "";
                    var module = "";

                    if (importDirective.Name is not null)
                    {
                        var nsSymbol = ResolveNamespaceSymbol(model.GetSymbolInfo(importDirective.Name));
                        if (nsSymbol is not null)
                        {
                            var nsMembers = nsSymbol.GetNamespaceMembers();
                            // Ordinal order: the symbol table's order differs between the runtimes a base
                            // can come from (macOS and Linux disagreed).
                            namespaceMembers.AddRange(nsMembers.Select(m => m.Name).Order(StringComparer.Ordinal));
                            assembly = nsSymbol.ContainingAssembly?.ToDisplayString();
                            module = nsSymbol.ContainingModule?.ToDisplayString();
                            namespaceType = nsSymbol.ContainingNamespace?.ToDisplayString();
                        }
                    }

                    allUsingDirectives.Add(new Dependency
                    {
                        Path = relativePath,
                        FileName = fileName,
                        Assembly = assembly,
                        Module = module,
                        Namespace = namespaceType,
                        Name = name,
                        LineNumber = lineNumber,
                        ColumnNumber = columnNumber,
                        NamespaceMembers = namespaceMembers
                    });
                }
            }

            // method calls / object creation / property access / event assignment
            if (model is not null)
            {
                bool IsBridgedInto(SyntaxTree tree, Compilation compilation)
                    => (csharpHomeByPath.TryGetValue(tree.FilePath, out var csharpHome) && !ReferenceEquals(csharpHome, compilation))
                       || (vbHomeByPath.TryGetValue(tree.FilePath, out var vbHome) && !ReferenceEquals(vbHome, compilation));

                var walker = new MethodCallOperationWalker(model, dispatchIndexes[model.Compilation], dispatchSiblingsByPath.TryGetValue(sourceFilePath, out var dispatchSiblings) ? dispatchSiblings : [], familyPartition.IsSingleFamily ? null : tree => IsBridgedInto(tree, model.Compilation), allMethodCalls, sourceFilePath, fileName, relativePath, renderCache, purlResolver, path);
                var operationNodes = csRoot is not null
                    // A primary constructor's base-type arguments (`class D(int x) : B(x)`) are its
                    // constructor initializer.
                    ? csRoot.DescendantNodes().Where(node => node is Microsoft.CodeAnalysis.CSharp.Syntax.BlockSyntax or ArrowExpressionClauseSyntax or EqualsValueClauseSyntax or ConstructorInitializerSyntax or PrimaryConstructorBaseTypeSyntax or GlobalStatementSyntax)
                    : vbRoot?.DescendantNodes().Where(node => node is Microsoft.CodeAnalysis.VisualBasic.Syntax.StatementSyntax or Microsoft.CodeAnalysis.VisualBasic.Syntax.EqualsValueSyntax or Microsoft.CodeAnalysis.VisualBasic.Syntax.AsNewClauseSyntax { Parent: Microsoft.CodeAnalysis.VisualBasic.Syntax.VariableDeclaratorSyntax { Parent: Microsoft.CodeAnalysis.VisualBasic.Syntax.FieldDeclarationSyntax } or Microsoft.CodeAnalysis.VisualBasic.Syntax.PropertyStatementSyntax }) ?? [];
                foreach (var operationNode in operationNodes)
                {
                    var operation = operationNode is GlobalStatementSyntax globalStatement
                        ? OperationDepthGuard.GetOperation(model, globalStatement.Statement)
                        : OperationDepthGuard.GetOperation(model, operationNode);
                    if (operation is not null)
                    {
                        walker.VisitRootOperation(operationNode, operation);
                    }
                }

                if ((csRoot ?? (SyntaxNode?)vbRoot) is { } declarationRoot)
                {
                    walker.AddImplicitBaseCalls(declarationRoot);
                }

                if (walker.DepthBudgetExceeded)
                {
                    sourceDiagnostics.Add($"{sourceFilePath}: operations nested past the call-graph walker's depth budget were skipped; calls inside them are missing from MethodCalls and the call graph.");
                }

                symbols.AbandonedDispatchSites = walker.AbandonedDispatchSites;
                symbols.DroppedInitializerCalls = walker.DroppedInitializerCalls;
                symbols.FirstAbandonedDispatch = walker.FirstAbandonedDispatch;
                symbols.RelativePath = relativePath;
                symbols.DroppedUnresolvedSites = walker.DroppedUnresolvedSites;
                symbols.FirstKeptPackagePurl = walker.FirstKeptPackagePurl;
                symbols.KeptPackageSites = walker.KeptPackageSites;
                symbols.KeptCandidateSites = walker.KeptCandidateSites;
                symbols.DroppedUnboundSites = walker.DroppedUnboundSites;
                symbols.CandidateMethodIds = walker.CandidateMethodIds;
            }

            return symbols;
        }

        // Workers claim files as they free up and each file fills its own collector; collectors
        // merge in file order afterwards, so the output is byte-identical to a sequential run
        // regardless of the worker count or scheduling (issue #65).
        var fileSymbols = new SourceFileSymbols?[sourcesToInspect.Count];
        DedicatedStack.ForEach("Dosai symbol analysis", workerCount, fileSymbols.Length,
            index => fileSymbols[index] = AnalyzeSourceFile(sourcesToInspect[index]));

        var abandonedDispatchSites = 0;
        var droppedInitializerCalls = 0;
        var droppedUnresolvedSites = 0;
        var filesAtUnresolvedCallCap = 0;
        var firstFilesAtUnresolvedCallCap = new List<string>();
        var keptPackageSites = 0;
        string? firstAbandonedDispatch = null;
        string? firstKeptPackagePurl = null;
        var keptCandidateSites = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var droppedUnboundSites = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var unboundCallCandidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fileResult in fileSymbols)
        {
            if (fileResult is null)
            {
                continue;
            }

            mergedMethods.AddRange(fileResult.Methods);
            mergedUsings.AddRange(fileResult.UsingDirectives);
            mergedMethodCalls.AddRange(fileResult.MethodCalls);
            mergedProperties.AddRange(fileResult.Properties);
            mergedFields.AddRange(fileResult.Fields);
            mergedEvents.AddRange(fileResult.Events);
            mergedConstructors.AddRange(fileResult.Constructors);
            mergedDiagnostics.AddRange(fileResult.Diagnostics);
            abandonedDispatchSites += fileResult.AbandonedDispatchSites;
            firstAbandonedDispatch ??= fileResult.FirstAbandonedDispatch;
            droppedInitializerCalls += fileResult.DroppedInitializerCalls;
            firstKeptPackagePurl ??= fileResult.FirstKeptPackagePurl;
            keptPackageSites += fileResult.KeptPackageSites;
            foreach (var (reason, count) in fileResult.KeptCandidateSites ?? new Dictionary<string, int>())
            {
                keptCandidateSites[reason] = keptCandidateSites.GetValueOrDefault(reason) + count;
            }

            foreach (var (reason, count) in fileResult.DroppedUnboundSites ?? new Dictionary<string, int>())
            {
                droppedUnboundSites[reason] = droppedUnboundSites.GetValueOrDefault(reason) + count;
            }

            unboundCallCandidates.UnionWith(fileResult.CandidateMethodIds ?? []);
            if (fileResult.DroppedUnresolvedSites > 0)
            {
                filesAtUnresolvedCallCap++;
                droppedUnresolvedSites += fileResult.DroppedUnresolvedSites;
                if (firstFilesAtUnresolvedCallCap.Count < 3 && fileResult.RelativePath is { } capFile)
                {
                    firstFilesAtUnresolvedCallCap.Add(capFile);
                }
            }
        }

        if (UnboundCallDiagnostic(keptCandidateSites, droppedUnboundSites) is { } unboundDiagnostic)
        {
            mergedDiagnostics.Add(unboundDiagnostic);
        }

        if (droppedInitializerCalls > 0)
        {
            mergedDiagnostics.Add(string.Create(CultureInfo.InvariantCulture,
                $"{droppedInitializerCalls} call site(s) in Visual Basic field and property initializers (As New clauses included) were not recorded: initializer-call attribution covers C# only (shared and per-constructor initializers are a follow-up)."));
        }

        if (filesAtUnresolvedCallCap > 0 && keptPackageSites > 0)
        {
            mergedDiagnostics.Add(string.Create(CultureInfo.InvariantCulture,
                $"{droppedUnresolvedSites} call site(s) that did not bind (a missing target, or candidates Roslyn named) past the per-file cap of {MaxUnresolvedCallsPerFileSize} were not recorded in {filesAtUnresolvedCallCap} file(s) (first: {string.Join(", ", firstFilesAtUnresolvedCallCap)}); {keptPackageSites} call site(s) past the cap whose namespace qualification resolves to a known package were kept as rows (first purl: {firstKeptPackagePurl}), so package reachability rests on those rows."));
        }
        else if (filesAtUnresolvedCallCap > 0)
        {
            mergedDiagnostics.Add(string.Create(CultureInfo.InvariantCulture,
                $"{droppedUnresolvedSites} call site(s) that did not bind (a missing target, or candidates Roslyn named) past the per-file cap of {MaxUnresolvedCallsPerFileSize} were not recorded in {filesAtUnresolvedCallCap} file(s) (first: {string.Join(", ", firstFilesAtUnresolvedCallCap)}); no call site past the cap resolved to a known package, so none was kept and no package reachability rests on the padding."));
        }

        // The collectors and the dispatch indexes have served their purpose; dropping the
        // references here lets the per-file list backing arrays (a near-copy of every record
        // collected) and the index's type buckets be collected while the graph is assembled
        // instead of surviving next to it until the method returns.
        fileSymbols = null;
        dispatchIndexes.Clear();

        // Issue #64 containment: each counted call site keeps its direct edge but lost at least
        // one synthesized dispatch-candidate edge to a Roslyn failure. Counted per call site in
        // file order, so the number is the same for every worker count, and reported without
        // --debug, because a quietly thinner call graph is exactly what consumers cannot diagnose.
        DebugLog.Count("call sites with a failed dispatch resolution", abandonedDispatchSites);
        if (abandonedDispatchSites > 0)
        {
            mergedDiagnostics.Add($"Dispatch resolution failed at {abandonedDispatchSites} call site(s), first {firstAbandonedDispatch}; Roslyn threw while resolving an implementing member, so those virtual dispatch candidate edges are missing from the call graph (direct call edges are kept).");
        }

        if (DebugLog.Enabled)
        {
            foreach (var compilation in csharpCompilations)
            {
                // A tree another compilation analyzes (an aliased project's, issue #157) is
                // counted there: in the family's compilation its aliases are not applied.
                LogDeclarationErrors(compilation, compilation.SyntaxTrees.Count() > 0,
                    tree => !csharpHomeByPath.TryGetValue(tree.FilePath, out var treeHome) || ReferenceEquals(treeHome, compilation));
            }

            foreach (var compilation in vbCompilations)
            {
                LogDeclarationErrors(compilation, compilation.SyntaxTrees.Count() > 0);
            }
        }

        // The per-file symbol-analysis phase ends with the merge; the frontends run on their own
        // clock because they cover F#, R, and C/C++ files the Roslyn loop never visits.
        symbolAnalysisPhase.Dispose();


        // Process non-Roslyn language frontends.
        List<Method> frontendMethods;
        List<Dependency> frontendDependencies;
        List<MethodCalls> frontendMethodCalls;
        using (DebugLog.Phase("methods.language-frontends"))
        {
            (frontendMethods, frontendDependencies, frontendMethodCalls) = LanguageFrontendAnalyzer.GetMethods(path, includeFSharp: true);
        }
        DebugLog.Count("language-frontend methods (F#, R, C/C++)", frontendMethods.Count);
        mergedMethods.AddRange(frontendMethods);
        mergedUsings.AddRange(frontendDependencies);
        mergedMethodCalls.AddRange(frontendMethodCalls);
        var methodNodeLookup = new Dictionary<string, MethodNode>(StringComparer.Ordinal);
        foreach (var method in mergedMethods.Where(m => !string.IsNullOrWhiteSpace(m.Name)))
        {
            var id = !string.IsNullOrWhiteSpace(method.SourceSignature)
                ? method.SourceSignature!
                : CreateMemberId(method.Namespace, method.ClassName, method.Name, method.Parameters, method.ReturnType);
            AddNode(id, method.Name!, method.ClassName, method.Namespace, method.FileName, method.Assembly, method.Module, "Method", method.LineNumber, method.ColumnNumber, false);
        }

        foreach (var constructor in mergedConstructors.Where(c => !string.IsNullOrWhiteSpace(c.ClassName)))
        {
            var constructorClassName = constructor.GenericParameters is { Count: > 0 } && constructor.ClassName?.Contains('<', StringComparison.Ordinal) != true
                ? $"{constructor.ClassName}<{string.Join(',', constructor.GenericParameters)}>"
                : constructor.ClassName;
            // The inventory namespace display for global-namespace types is the literal
            // "<global namespace>", which never matches the edge id format
            // (GenerateMethodSignature omits it). Keeping the node id in edge format prevents a
            // duplicate unreachable node per global-namespace constructor, the exact false
            // positive the dead-code report surfaces.
            var constructorNamespace = constructor.Namespace is "<global namespace>" ? null : constructor.Namespace;
            // A declared static constructor is `.cctor` (its ConstructorInfo knows IsStatic):
            // minting it as `.ctor` put a phantom `Ns.T..ctor()` beside the `Ns.T..cctor()` node
            // its own body's rows mint (issue #130).
            var constructorName = constructor.IsStatic ? ".cctor" : ".ctor";
            var id = CreateMemberId(constructorNamespace, constructorClassName, constructorName, constructor.Parameters);
            AddNode(id, constructorName, constructorClassName, constructorNamespace, constructor.FileName, constructor.Assembly, constructor.Module, "Constructor", constructor.LineNumber, constructor.ColumnNumber, false);
        }

        foreach (var call in mergedMethodCalls.Where(c => !string.IsNullOrWhiteSpace(c.SourceId) && !string.IsNullOrWhiteSpace(c.TargetId)))
        {
            if (!methodNodeLookup.ContainsKey(call.SourceId!))
            {
                // A call attributed to the constructor a member initializer compiles into
                // (issue #130) names a constructor node, like the inventory's.
                AddNode(call.SourceId!, call.CallerMethod ?? call.SourceId!, call.CallerClass, call.CallerNamespace, call.FileName, null, null, call.CallerMethod is ".ctor" or ".cctor" ? "Constructor" : "Method", call.LineNumber, call.ColumnNumber, false);
            }

            if (!methodNodeLookup.ContainsKey(call.TargetId!))
            {
                AddNode(call.TargetId!, call.CalledMethod ?? call.TargetId!, call.ClassName, call.Namespace, string.Empty, call.Assembly, call.Module, call.CallType == CallType.ConstructorCall ? "Constructor" : "Method", 0, 0, !call.IsInternal);
            }
        }

        var methodNodes = methodNodeLookup.Values.ToList();
        GraphAssembly.SortNodesInPlace(methodNodes);
        // Same-site collapse with the same first-wins semantics the GroupBy had (the first
        // call in merged order defines the edge), but deduping the call BEFORE the edge is
        // built: duplicate sites never allocate their edge object, and the key is a struct
        // instead of a ~200-byte concatenated string per call site - at millions of sites
        // that string churn was gigabytes of garbage allocated in exactly this tail (issue
        // #65's heap climb after symbol analysis finished).
        var seenCallSites = new HashSet<GraphAssembly.EdgeSiteKey>(mergedMethodCalls.Count, GraphAssembly.EdgeSiteKeyComparer.Instance);
        var callEdges = new List<MethodCallEdge>(mergedMethodCalls.Count);
        foreach (var call in mergedMethodCalls)
        {
            if (GraphAssembly.IsBlank(call.SourceId) || GraphAssembly.IsBlank(call.TargetId))
            {
                continue;
            }

            var evidenceKind = ResolveCallEvidenceKind(call);
            if (!seenCallSites.Add(GraphAssembly.EdgeSiteKey.FromCall(call, evidenceKind)))
            {
                continue;
            }

            callEdges.Add(new MethodCallEdge
            {
                SourceId = call.SourceId!,
                TargetId = call.TargetId!,
                CallLocation = new CallLocation { FileName = call.FileName, LineNumber = call.LineNumber, ColumnNumber = call.ColumnNumber },
                Path = call.Path,
                FileName = call.FileName,
                IsInternal = call.IsInternal,
                CalledMethodName = call.CalledMethod,
                SourceName = call.CallerMethod,
                TargetName = call.CalledMethod,
                Arguments = call.Arguments ?? [],
                ArgumentExpressions = call.ArgumentExpressions ?? [],
                CallType = call.CallType,
                EvidenceKind = evidenceKind,
                DispatchConfidence = call.DispatchConfidence,
                Evidence = call.Evidence.Count > 0 ? call.Evidence : [CreateDefaultCallEvidence(call, evidenceKind)]
            });
        }

        GraphAssembly.SortEdgesInPlace(callEdges);
        GraphAssembly.AssignEdgeIds(callEdges, "e");
        var callGraph = new CallGraph
        {
            Edges = callEdges,
            Nodes = methodNodes
        };
        callGraph.UnboundCallCandidates.UnionWith(unboundCallCandidates);
        // Source-to-Assembly Mapping Logic
        var assemblyMemberLookup = new Dictionary<string, object>();
        var assemblyNameLookup = new Dictionary<string, List<Method>>(StringComparer.Ordinal);
        foreach (var asmMethod in assemblyMethods)
        {
            var asmSignature = asmMethod.AssemblySignature;
            if (asmSignature is not null)
            {
                assemblyMemberLookup.TryAdd(asmSignature, asmMethod);
            }
            var nameKey = MemberNameLookupKey(asmMethod.Namespace, asmMethod.ClassName, asmMethod.Name);
            if (!assemblyNameLookup.TryGetValue(nameKey, out var candidates))
            {
                candidates = [];
                assemblyNameLookup[nameKey] = candidates;
            }
            candidates.Add(asmMethod);
        }

        foreach (var method in mergedMethods)
        {
            AddMapping(method, "Method");
        }
        return (mergedMethods, mergedUsings, mergedMethodCalls, mergedProperties, mergedFields, mergedEvents, mergedConstructors, callGraph, sourceAssemblyMappings, sourceMode, TreeBoundAssemblyNames(familyReferenceSets.Select(family => (family.Plan.Moniker, family.Set)).Concat(aliasReferenceSets)), new Frameworks.SourceCompilations
        {
            CSharp = csharpCompilations.FirstOrDefault(),
            CSharpAll = csharpCompilations,
            VisualBasic = vbCompilations.FirstOrDefault(),
            VisualBasicAll = vbCompilations,
            CSharpHomeByPath = familyPartition.IsSingleFamily && familyPartition.AliasPlans.Count == 0 ? null : csharpHomeByPath
        }, mergedDiagnostics);

        // What the source compilations kept (issue #148), by name and version: a record whose
        // bound assembly is not one the tree supplied binds a framework reference, and must not
        // credit a package the tree merely names. The tree's copies are keyed by version, not
        // unioned by name across families, so one family's package copy of System.Memory does
        // not make another family's call into the framework's System.Memory look tree-bound.
        static KeptReferences TreeBoundAssemblyNames(IEnumerable<(string? Family, CompilationReferenceSet Set)> sets) => KeptReferences.From(sets);

        void AddNode(string id, string name, string? className, string? namespaceName, string? file, string? assembly, string? module, string kind, int lineNumber, int columnNumber, bool isExternal)
        {
            methodNodeLookup.TryAdd(id, new MethodNode
            {
                Id = id,
                Name = name,
                Label = string.IsNullOrWhiteSpace(className) ? name : $"{className}.{name}",
                ClassName = className ?? string.Empty,
                Namespace = namespaceName ?? string.Empty,
                Assembly = assembly,
                Module = module,
                FileName = file ?? string.Empty,
                Kind = kind,
                LineNumber = lineNumber,
                ColumnNumber = columnNumber,
                IsExternal = isExternal
            });
        }

        void AddMapping<T>(T sourceMember, string memberType) where T : class
        {
            switch (sourceMember)
            {
                case Method sourceMethod:
                {
                    var sourceId = sourceMethod.SourceSignature ?? CreateMemberId(sourceMethod.Namespace, sourceMethod.ClassName, sourceMethod.Name, sourceMethod.Parameters, sourceMethod.ReturnType);
                    object? asmMemberObj = null;
                    var isMapped = !string.IsNullOrWhiteSpace(sourceMethod.SourceSignature) && assemblyMemberLookup.TryGetValue(sourceMethod.SourceSignature, out asmMemberObj);
                    if (!isMapped)
                    {
                        var nameKey = MemberNameLookupKey(sourceMethod.Namespace, sourceMethod.ClassName, sourceMethod.Name);
                        if (assemblyNameLookup.TryGetValue(nameKey, out var candidates) && TryFindAssemblyMethodMatch(sourceMethod, candidates, out var asmMember))
                        {
                            asmMemberObj = asmMember;
                            isMapped = true;
                        }
                    }
                    if (!isMapped)
                    {
                        break;
                    }
                    string? asmId = null;
                    var asmMethod = asmMemberObj as Method;
                    if (isMapped && asmMethod is not null)
                    {
                        asmId = asmMethod.AssemblySignature;
                    }
                    sourceAssemblyMappings.Add(new SourceAssemblyMapping
                    {
                        SourceId = sourceId,
                        SourcePath = sourceMethod.Path,
                        SourceLineNumber = sourceMethod.LineNumber,
                        SourceColumnNumber = sourceMethod.ColumnNumber,
                        SourceSignature = sourceMethod.SourceSignature,
                        SourceMetadataToken = sourceMethod.MetadataToken,
                        AssemblyMetadataToken = isMapped ? (asmMemberObj is Method m ? m.MetadataToken : 0) : 0,
                        AssemblyName = GetMappedAssemblyName(asmMethod, sourceMethod.Assembly),
                        ModuleName = GetMappedModuleName(asmMethod, sourceMethod.Module),
                        AssemblyId = asmId,
                        AssemblySignature = asmId,
                        MemberType = memberType,
                        MemberName = sourceMethod.Name,
                        ClassName = sourceMethod.ClassName,
                        Namespace = sourceMethod.Namespace,
                        IsMapped = isMapped
                    });
                    break;
                }
            }
        }

        static string MemberNameLookupKey(string? namespaceName, string? className, string? memberName) => string.Join('.', new[] { namespaceName is "<global namespace>" ? null : namespaceName, CanonicalClassKey(className), memberName }.Where(part => !string.IsNullOrWhiteSpace(part)));

        // The declaring-type segment of a lookup key with the spellings made alike: source
        // `Box<T>`, metadata `Box`1`, instantiated `Box`1<string>` are one class, so a
        // generic type's members find their assembly candidates at all (issue #168's review:
        // `Box<T>.Put` got no mapping row and its IL edge kept a node of its own).
        static string? CanonicalClassKey(string? className)
        {
            if (string.IsNullOrWhiteSpace(className))
            {
                return className;
            }

            var builder = new System.Text.StringBuilder();
            var depth = 0;
            foreach (var c in className.Replace('+', '.'))
            {
                if (c == '<')
                {
                    depth++;
                }
                else if (c == '>' && depth > 0)
                {
                    depth--;
                }
                else if (depth == 0)
                {
                    builder.Append(c);
                }
            }

            return string.Join('.', builder.ToString().Split('.').Select(GraphIdNormalizer.WithoutArityMarker));
        }

        static string? GetMappedAssemblyName(Method? assemblyMethod, string? fallback) =>
            !string.IsNullOrWhiteSpace(assemblyMethod?.Assembly)
                ? assemblyMethod.Assembly
                : !string.IsNullOrWhiteSpace(assemblyMethod?.Path)
                    ? Path.GetFileNameWithoutExtension(assemblyMethod.Path)
                    : !string.IsNullOrWhiteSpace(assemblyMethod?.FileName)
                        ? Path.GetFileNameWithoutExtension(assemblyMethod.FileName)
                        : fallback;

        static string? GetMappedModuleName(Method? assemblyMethod, string? fallback) =>
            !string.IsNullOrWhiteSpace(assemblyMethod?.Module)
                ? assemblyMethod.Module
                : !string.IsNullOrWhiteSpace(assemblyMethod?.FileName)
                    ? assemblyMethod.FileName
                    : !string.IsNullOrWhiteSpace(assemblyMethod?.Path)
                        ? Path.GetFileName(assemblyMethod.Path)
                        : fallback;

        static bool TryFindAssemblyMethodMatch(Method sourceMethod, IReadOnlyList<Method> candidates, out Method? match)
        {
            match = null;
            if (candidates.Count == 0)
            {
                return false;
            }

            var sourceParameters = sourceMethod.Parameters ?? [];
            var parameterCountMatches = candidates
                .Where(candidate => sourceMethod.TypeParameterCounts is null || candidate.TypeParameterCounts == sourceMethod.TypeParameterCounts)
                .Where(candidate => candidate.Parameters is null || candidate.Parameters.Count == sourceParameters.Count)
                .ToList();
            var typedMatches = parameterCountMatches
                .Where(candidate => ParametersMatch(sourceMethod.Parameters, candidate.Parameters))
                .ToList();
            var returnMatches = typedMatches
                .Where(candidate => ReturnTypesMatch(sourceMethod.ReturnType, candidate.ReturnType, sourceMethod.Name))
                .ToList();

            var candidateSets = new List<List<Method>> { returnMatches };
            if (returnMatches.Count == typedMatches.Count)
            {
                candidateSets.Add(typedMatches);
            }
            if (typedMatches.Count == parameterCountMatches.Count)
            {
                candidateSets.Add(parameterCountMatches);
            }

            foreach (var candidateSet in candidateSets)
            {
                if (candidateSet.Count == 1)
                {
                    match = candidateSet[0];
                    return true;
                }
            }

            return false;
        }

        static bool ParametersMatch(IReadOnlyList<Parameter>? sourceParameters, IReadOnlyList<Parameter>? assemblyParameters)
        {
            if (sourceParameters is null || assemblyParameters is null)
            {
                return true;
            }

            if (sourceParameters.Count != assemblyParameters.Count)
            {
                return false;
            }

            for (var index = 0; index < sourceParameters.Count; index++)
            {
                var sourceType = sourceParameters[index].TypeFullName ?? sourceParameters[index].Type;
                var assemblyType = assemblyParameters[index].TypeFullName ?? assemblyParameters[index].Type;
                if (!string.IsNullOrWhiteSpace(sourceType) && !string.IsNullOrWhiteSpace(assemblyType) && !MemberTypeNamesMatch(sourceType, assemblyType))
                {
                    return false;
                }
            }
            return true;
        }

        static bool ReturnTypesMatch(string? sourceReturnType, string? assemblyReturnType, string? memberName) =>
            memberName == ".ctor" || string.IsNullOrWhiteSpace(sourceReturnType) || string.IsNullOrWhiteSpace(assemblyReturnType) || MemberTypeNamesMatch(sourceReturnType, assemblyReturnType);

        static bool MemberTypeNamesMatch(string sourceType, string assemblyType)
        {
            var sourceAliases = MemberTypeAliases(sourceType).ToHashSet(StringComparer.Ordinal);
            if (MemberTypeAliases(assemblyType).Any(sourceAliases.Contains))
            {
                return true;
            }

            // IL ids embed generic instantiations (`Method<args>` decoding) while source ids
            // use the original definition. Exact aliases miss, so compare arity-stripped forms
            // before giving up; the instantiation string itself is preserved as node metadata.
            var strippedSourceAliases = MemberTypeAliases(GraphIdNormalizer.StripGenericInstantiation(sourceType)).ToHashSet(StringComparer.Ordinal);
            return MemberTypeAliases(GraphIdNormalizer.StripGenericInstantiation(assemblyType)).Any(strippedSourceAliases.Contains);
        }

        static IEnumerable<string> MemberTypeAliases(string typeName)
        {
            var normalized = NormalizeSymbolName(typeName)
                .Replace('+', '.')
                .Trim();
            if (string.IsNullOrWhiteSpace(normalized))
            {
                yield break;
            }

            yield return normalized;
            if (normalized.EndsWith("[]", StringComparison.Ordinal))
            {
                foreach (var elementAlias in MemberTypeAliases(normalized[..^2]))
                {
                    yield return elementAlias + "[]";
                }
            }
            var dotIndex = normalized.LastIndexOf('.');
            if (dotIndex >= 0 && dotIndex < normalized.Length - 1)
            {
                yield return normalized[(dotIndex + 1)..];
            }

            foreach (var alias in PrimitiveTypeAliases(normalized))
            {
                yield return alias;
            }

            // One canonical spelling for the generic forms the two renderers choose
            // differently: source `List<int>` / `int?`, metadata
            // `List`1[[System.Int32, System.Private.CoreLib, …]]` /
            // `Nullable`1[[System.Int32, …]]`. Without it a generic overload matches no
            // assembly candidate, gets no mapping row, and its IL edge keeps a node of its
            // own beside the source node (issues #168 and its review).
            var canonical = CanonicalGenericType(normalized);
            if (canonical.Length == 0)
            {
                yield break;
            }

            yield return canonical;
            var canonicalDot = canonical.LastIndexOf('.');
            if (canonicalDot >= 0 && canonicalDot < canonical.Length - 1)
            {
                yield return canonical[(canonicalDot + 1)..];
            }

            if (canonical.EndsWith('?') && canonical.Length > 1)
            {
                yield return $"System.Nullable<{canonical[..^1]}>";
            }
            else if (canonical.StartsWith("System.Nullable<", StringComparison.Ordinal) && canonical.EndsWith('>'))
            {
                yield return canonical["System.Nullable<".Length..^1] + "?";
            }
        }

        static string CanonicalGenericType(string type)
        {
            var builder = new System.Text.StringBuilder();
            var index = 0;
            AppendCanonicalType(builder, type, ref index);
            return builder.ToString();
        }

        static void AppendCanonicalType(System.Text.StringBuilder builder, string type, ref int index)
        {
            while (index < type.Length)
            {
                SkipSpaces(type, ref index);
                var start = index;
                while (index < type.Length && type[index] is not ('<' or '[' or ',' or '>' or ']' or '(' or ')' or '?' or '*' or '&'))
                {
                    index++;
                }

                var name = type[start..index].Trim();
                if (name.Length > 0)
                {
                    var stripped = GraphIdNormalizer.WithoutArityMarker(name);
                    builder.Append((stripped switch
                    {
                        "System.Boolean" => "bool",
                        "System.Byte" => "byte",
                        "System.SByte" => "sbyte",
                        "System.Char" => "char",
                        "System.Decimal" => "decimal",
                        "System.Double" => "double",
                        "System.Single" => "float",
                        "System.Int16" => "short",
                        "System.UInt16" => "ushort",
                        "System.Int32" => "int",
                        "System.UInt32" => "uint",
                        "System.Int64" => "long",
                        "System.UInt64" => "ulong",
                        "System.Object" => "object",
                        "System.String" => "string",
                        "System.Void" => "void",
                        "System.IntPtr" => "nint",
                        "System.UIntPtr" => "nuint",
                        var other => other,
                    }) is var mapped && mapped != name ? mapped : string.Join('.', stripped.Split('.').Select(GraphIdNormalizer.WithoutArityMarker)));
                }

                if (index < type.Length && type[index] == '<')
                {
                    index++;
                    builder.Append('<');
                    var first = true;
                    while (index < type.Length && type[index] != '>')
                    {
                        var before = index;
                        SkipSpaces(type, ref index);
                        if (index < type.Length && type[index] == '>')
                        {
                            break;
                        }

                        if (!first)
                        {
                            builder.Append(',');
                        }

                        first = false;
                        AppendCanonicalType(builder, type, ref index);
                        SkipSpaces(type, ref index);
                        if (index == before)
                        {
                            // A malformed spelling must not spin the loop (the review's hang).
                            index++;
                        }
                        else if (index < type.Length && type[index] == ',')
                        {
                            index++;
                        }
                    }

                    if (index < type.Length)
                    {
                        index++;
                    }

                    builder.Append('>');
                    continue;
                }

                if (index + 1 < type.Length && type[index] == '[' && type[index + 1] == '[')
                {
                    // `List`1[[System.Int32, System.Private.CoreLib, Version=…]]`: each argument
                    // keeps only its type, the assembly qualification after the comma is dropped.
                    // An array argument (`Int32[]`) is consumed whole by the argument parse, so
                    // its brackets never read as the qualification's end.
                    index += 2;
                    builder.Append('<');
                    var first = true;
                    while (index < type.Length)
                    {
                        var before = index;
                        SkipSpaces(type, ref index);
                        if (index < type.Length && type[index] == ']')
                        {
                            break;
                        }

                        if (index < type.Length && type[index] == ',')
                        {
                            index++;
                            continue;
                        }

                        if (index < type.Length && type[index] == '[')
                        {
                            index++;
                        }

                        if (!first)
                        {
                            builder.Append(',');
                        }

                        first = false;
                        SkipSpaces(type, ref index);
                        AppendCanonicalType(builder, type, ref index);
                        // Skip the assembly qualification up to this argument's closing bracket.
                        while (index < type.Length && type[index] != ']')
                        {
                            index++;
                        }

                        if (index < type.Length)
                        {
                            index++;
                        }

                        if (index == before)
                        {
                            index++;
                        }
                    }

                    if (index < type.Length && type[index] == ']')
                    {
                        index++;
                    }

                    builder.Append('>');
                    continue;
                }

                if (index < type.Length && type[index] == '[')
                {
                    // An array suffix, rank included, copies whole: `int[]` and `int[,]` are
                    // different overloads and must not collapse (the review's hang began here,
                    // where a copied `[` was left facing its `]`).
                    var arrayStart = index;
                    var depth = 0;
                    while (index < type.Length)
                    {
                        if (type[index] == '[')
                        {
                            depth++;
                        }
                        else if (type[index] == ']')
                        {
                            depth--;
                            index++;
                            if (depth == 0)
                            {
                                break;
                            }

                            continue;
                        }

                        index++;
                    }

                    builder.Append(type[arrayStart..index].Replace(" ", string.Empty, StringComparison.Ordinal));
                    continue;
                }

                if (index < type.Length && type[index] == '.')
                {
                    builder.Append('.');
                    index++;
                    continue;
                }

                if (index < type.Length && type[index] is '?' or '*' or '&')
                {
                    builder.Append(type[index++]);
                    continue;
                }

                break;
            }
        }

        static void SkipSpaces(string type, ref int index)
        {
            while (index < type.Length && type[index] == ' ')
            {
                index++;
            }
        }

        static IEnumerable<string> PrimitiveTypeAliases(string typeName)
        {
            return typeName switch
            {
                "bool" or "Boolean" or "System.Boolean" => ["bool", "Boolean", "System.Boolean"],
                "byte" or "Byte" or "System.Byte" => ["byte", "Byte", "System.Byte"],
                "char" or "Char" or "System.Char" => ["char", "Char", "System.Char"],
                "decimal" or "Decimal" or "System.Decimal" => ["decimal", "Decimal", "System.Decimal"],
                "double" or "Double" or "System.Double" => ["double", "Double", "System.Double"],
                "float" or "Single" or "System.Single" => ["float", "Single", "System.Single"],
                "int" or "Integer" or "Int32" or "System.Int32" => ["int", "Integer", "Int32", "System.Int32"],
                "long" or "Long" or "Int64" or "System.Int64" => ["long", "Long", "Int64", "System.Int64"],
                "object" or "Object" or "System.Object" => ["object", "Object", "System.Object"],
                "short" or "Short" or "Int16" or "System.Int16" => ["short", "Short", "Int16", "System.Int16"],
                "string" or "String" or "System.String" => ["string", "String", "System.String"],
                "uint" or "UInt32" or "System.UInt32" => ["uint", "UInt32", "System.UInt32"],
                "ulong" or "UInt64" or "System.UInt64" => ["ulong", "UInt64", "System.UInt64"],
                "ushort" or "UInt16" or "System.UInt16" => ["ushort", "UInt16", "System.UInt16"],
                "void" or "Void" or "System.Void" => ["void", "Void", "System.Void"],
                _ => []
            };
        }
    }

    // Using/imports alias targets may resolve to a type, or ambiguously to several
    // candidate types (e.g. the same qualified name shipped by multiple assemblies in
    // the scan directory); only namespace symbols qualify for member enrichment.
    private static INamespaceSymbol? ResolveNamespaceSymbol(SymbolInfo symbolInfo)
    {
        if (symbolInfo.Symbol is INamespaceSymbol namespaceSymbol)
        {
            return namespaceSymbol;
        }

        return symbolInfo.CandidateSymbols.OfType<INamespaceSymbol>().FirstOrDefault();
    }

    private static string GetContainingTypeName(MemberDeclarationSyntax member)
    {
        var parent = member.Parent;
        while (parent is not null)
        {
            if (parent is ClassDeclarationSyntax classDecl)
                return classDecl.Identifier.Text;
            if (parent is StructDeclarationSyntax structDecl)
                return structDecl.Identifier.Text;
            parent = parent.Parent;
        }
        return "";
    }

    /// <summary>
    ///     Name of the nearest named declaring type of a symbol. Members declared in a C# 14+
    ///     <c>extension</c> block (methods, properties, C# 15 extension indexers) are contained in
    ///     a compiler-synthesized nested type whose metadata <see cref="INamedTypeSymbol.Name" />
    ///     is empty - it only renders as <c>extension(...)</c> in display strings. Walking outward
    ///     attributes those members to the enclosing static class, so the inventory keeps the
    ///     grouping callers expect instead of an empty class name.
    /// </summary>
    private static string GetNamedContainingTypeName(ISymbol symbol)
    {
        for (var containingType = symbol.ContainingType; containingType is not null; containingType = containingType.ContainingType)
        {
            if (!string.IsNullOrEmpty(containingType.Name))
            {
                return containingType.Name;
            }
        }
        return string.Empty;
    }

    /// <summary>The counts of <see cref="Method.TypeParameterCounts" /> for a source method, an extension block's as its static method in metadata has them.</summary>
    private static (int OfType, int OfMethod) TypeParameterCountsOf(IMethodSymbol method)
    {
        var declared = method.AssociatedExtensionImplementation ?? method;
        return (declared.ContainingType.Arity, declared.Arity);
    }

    private sealed class MethodCallOperationWalker(SemanticModel model, DispatchResolver.SourceIndex dispatchIndex, IReadOnlyList<DispatchResolver.SourceIndex> dispatchSiblings, Func<SyntaxTree, bool>? isBridgedTree, List<MethodCalls> methodCalls, string sourceFilePath, string fileName, string relativePath, SourceRenderCache renderCache, PackageUrlResolver purlResolver, string rootPath) : DataFlowAnalyzer.DepthBoundedOperationWalker
    {
        // The bound is the Dosai-level MaxUnresolvedCallsPerFile (see there).
        private int capCountedSites;
        private readonly HashSet<(int SiteStart, int CalleeEnd)> recordedSites = [];
        private readonly HashSet<string> keptPackagePurls = new(StringComparer.Ordinal);
        private readonly HashSet<(string SiteKey, string CallerId)> recordedSiteCallers = new();
        private readonly HashSet<string> droppedSiteKeys = new(StringComparer.Ordinal);

        /// <summary>Distinct call sites the per-file cap dropped, for the merge-time diagnostic.</summary>
        public int DroppedUnresolvedSites => droppedSiteKeys.Count;

        /// <summary>Distinct purls the cap's keep path credited, and the first of them, so the merge-time diagnostic reports what the cap actually kept.</summary>
        public string? FirstKeptPackagePurl { get; private set; }

        /// <summary>Call sites the cap's keep path kept as rows in this file: one per distinct package purl.</summary>
        public int KeptPackageSites => keptPackagePurls.Count;

        // Roots overlap: every block, initializer and (VB) statement is handed to this walker,
        // and each nested one is already inside its parent's operation tree, which recorded a
        // call once per enclosing block and walked each member once per nesting level.
        private readonly HashSet<IOperation> visitedOperations = new(ReferenceEqualityComparer.Instance);

        // Every call of a fluent chain starts at the chain's first token, and resolving the
        // enclosing symbol descends the tree to that position, so one lookup per call made a
        // chain quadratic.
        private readonly Dictionary<int, ISymbol?> enclosingSymbols = [];

        // Calls carry no source text here, so the budget can follow the stack (and the
        // OperationDepthGuard limit) and keep every call of a long chain in the graph.
        protected override int MaxAnalysisDepth => 1 << 17;

        // The root whose operation tree is being visited. Initializer attribution (issue #130)
        // applies only when the root is a member initializer's EqualsValue clause: every
        // initializer is also inside some enclosing block root, where the enclosing method is
        // the member the initializer belongs to and the call is dropped as before.
        private SyntaxNode? currentRoot;

        // Immutable symbols per compilation, so the owner list never depends on the worker.
        private readonly Dictionary<ISymbol, IReadOnlyList<IMethodSymbol>> initializerOwnersByMember = new(SymbolEqualityComparer.Default);

        private readonly HashSet<(int Start, int Length)> droppedInitializerSites = [];

        /// <summary>A Visual Basic field or property initializer root: <c>= value</c> or <c>As New T(...)</c>.</summary>
        private static bool IsVisualBasicMemberInitializer(SyntaxNode? root) => root switch
        {
            Microsoft.CodeAnalysis.VisualBasic.Syntax.EqualsValueSyntax { Parent: Microsoft.CodeAnalysis.VisualBasic.Syntax.VariableDeclaratorSyntax { Parent: Microsoft.CodeAnalysis.VisualBasic.Syntax.FieldDeclarationSyntax } or Microsoft.CodeAnalysis.VisualBasic.Syntax.PropertyStatementSyntax } => true,
            Microsoft.CodeAnalysis.VisualBasic.Syntax.AsNewClauseSyntax { Parent: Microsoft.CodeAnalysis.VisualBasic.Syntax.VariableDeclaratorSyntax { Parent: Microsoft.CodeAnalysis.VisualBasic.Syntax.FieldDeclarationSyntax } or Microsoft.CodeAnalysis.VisualBasic.Syntax.PropertyStatementSyntax } => true,
            _ => false
        };

        /// <summary>Call sites in Visual Basic field initializers the guard dropped (issue #130: VB is out of scope, visibly).</summary>
        public int DroppedInitializerCalls { get; private set; }

        internal void VisitRootOperation(SyntaxNode root, IOperation operation)
        {
            currentRoot = root;
            Visit(operation);
            currentRoot = null;
        }

        /// <summary>
        ///     Whether an <c>=</c> clause is a member initializer: a field or event-field
        ///     declarator under a field declaration, or a property declaration. Attribute
        ///     arguments, locals, parameter defaults and enum members are excluded by the parent
        ///     chain (named attribute arguments are <c>=</c> clauses under an attribute
        ///     argument), so they keep today's drop.
        /// </summary>
        private static bool IsMemberInitializer(EqualsValueClauseSyntax clause) => clause.Parent switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax
            {
                Parent: Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclarationSyntax
                {
                    Parent: Microsoft.CodeAnalysis.CSharp.Syntax.FieldDeclarationSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.EventFieldDeclarationSyntax
                }
            } => true,
            Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax => true,
            _ => false
        };

        /// <summary>
        ///     The methods a call at <paramref name="position" /> attributes to: the enclosing
        ///     method, or, inside a member-initializer root, the constructors the compiler runs
        ///     the initializer in (issue #130), one row per owner so a multi-constructor class
        ///     mirrors the IL the compiler emits. Visual Basic initializer roots stay dropped
        ///     but counted, so the gap is a diagnostic instead of silence.
        /// </summary>
        private (IReadOnlyList<IMethodSymbol> Callers, bool FromInitializer) ResolveCallers(IOperation operation, int position)
        {
            if (EnclosingSymbol(position) is IMethodSymbol caller)
            {
                return ([caller], false);
            }

            if (currentRoot is EqualsValueClauseSyntax clause && IsMemberInitializer(clause))
            {
                var member = EnclosingSymbol(clause.SpanStart) ?? EnclosingSymbol(operation.Syntax.SpanStart);
                if (member is IFieldSymbol or IPropertySymbol or IEventSymbol)
                {
                    if (!initializerOwnersByMember.TryGetValue(member, out var owners))
                    {
                        owners = InitializerOwnerConstructors(member);
                        initializerOwnersByMember[member] = owners;
                    }

                    return (owners, true);
                }
            }
            else if (IsVisualBasicMemberInitializer(currentRoot) && EnclosingSymbol(operation.Syntax.SpanStart) is not IMethodSymbol
                     && droppedInitializerSites.Add((operation.Syntax.SpanStart, operation.Syntax.Span.Length)))
            {
                // Counted once per site: the inferred-dispatch recorder asks for the callers of
                // the same call again.
                DroppedInitializerCalls++;
            }

            return ([], false);
        }

        public override void Visit(IOperation? operation)
        {
            if (operation is null)
            {
                return;
            }

            if (MaxDepthReached)
            {
                // Left unmarked so a nested root handed over later still covers it; the base
                // records the truncation.
                base.Visit(operation);
                return;
            }

            if (visitedOperations.Add(operation))
            {
                AddImplicitCalls(operation);
                base.Visit(operation);
            }
        }

        private ISymbol? EnclosingSymbol(int position)
        {
            if (!enclosingSymbols.TryGetValue(position, out var symbol))
            {
                symbol = model.GetEnclosingSymbol(position);
                enclosingSymbols[position] = symbol;
            }

            return symbol;
        }

        /// <summary>A <c>nameof</c> operand is never evaluated, so it calls nothing.</summary>
        public override void VisitNameOf(INameOfOperation operation)
        {
        }

        public override void VisitInvocation(IInvocationOperation operation)
        {
            AddMethodCall(operation, operation.TargetMethod, CallType.MethodCall, operation.Arguments);
            AddSourceDispatchCandidates(operation);
            AddFrameworkAndReflectionCandidates(operation);
            base.VisitInvocation(operation);
        }

        public override void VisitInvalid(IInvalidOperation operation)
        {
            AddUnboundCall(operation, lateBound: false);
            base.VisitInvalid(operation);
        }

        /// <summary>A late-bound call (issue #144): <c>When((dynamic)@event)</c> dispatches at run time among the overloads Roslyn names.</summary>
        public override void VisitDynamicInvocation(IDynamicInvocationOperation operation)
        {
            AddUnboundCall(operation, lateBound: true);
            base.VisitDynamicInvocation(operation);
        }

        public override void VisitDynamicObjectCreation(IDynamicObjectCreationOperation operation)
        {
            AddUnboundCall(operation, lateBound: true);
            base.VisitDynamicObjectCreation(operation);
        }

        // Issue #144 accounting for this file: distinct call sites kept as SourceCandidate rows
        // and sites that still give no row, by reason (roots overlap, so a site is counted once).
        private readonly HashSet<(int Start, int End)> countedUnboundSites = [];
        private readonly Dictionary<string, int> keptCandidateSites = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> droppedUnboundSites = new(StringComparer.Ordinal);
        private readonly HashSet<string> candidateMethodIds = new(StringComparer.Ordinal);
        private readonly HashSet<(string SiteKey, string CallerId, string TargetId)> recordedCandidateRows = [];
        private readonly UnboundCallMemo unboundCallMemo = new();
        private Func<IMethodSymbol, bool>? inCallerProject;

        /// <summary>Call sites of this file kept as <c>SourceCandidate</c> rows, by candidate reason.</summary>
        public IReadOnlyDictionary<string, int> KeptCandidateSites => keptCandidateSites;

        /// <summary>Call sites of this file that did not bind and give no row, by reason.</summary>
        public IReadOnlyDictionary<string, int> DroppedUnboundSites => droppedUnboundSites;

        /// <summary>
        ///     Ids of the source methods named as a candidate by any call site of this file that
        ///     did not bind cleanly, kept or dropped: DeadCode must not call them unreachable, as
        ///     the call may well reach them. It also holds the generated constructors that
        ///     <see cref="AddImplicitBaseCalls" /> names as callers.
        /// </summary>
        public IReadOnlyCollection<string> CandidateMethodIds => candidateMethodIds;

        private void CountUnboundSite(Dictionary<string, int> counts, (int Start, int End) siteId, string reason)
        {
            if (countedUnboundSites.Add(siteId))
            {
                counts[reason] = counts.GetValueOrDefault(reason) + 1;
            }
        }

        /// <summary>
        ///     A call site that bound to an invalid or late-bound operation. Roslyn's own symbol
        ///     information for the site decides what it becomes (issue #144): named candidates give
        ///     <c>SourceCandidate</c> rows, no symbol and no candidates mean the target itself is
        ///     missing (<c>SourceUnresolved</c>, even when the receiver's type resolves, as for an
        ///     extension method from a package that was not restored), and a call on the result of
        ///     an inner call that failed is left to that inner call. C# syntax only: the other
        ///     frontends own their inventories. The cap and the callee-size check run on syntax
        ///     alone, before any semantic binding: a hostile file of call sites that never bind
        ///     must pay the cap's cheap path, not a Roslyn binding per site.
        /// </summary>
        private void AddUnboundCall(IOperation operation, bool lateBound)
        {
            var syntax = operation.Syntax;
            if (!UnboundCalls.IsCallShape(syntax))
            {
                return;
            }

            SyntaxNode? calleeSyntax = syntax switch
            {
                InvocationExpressionSyntax invocation => invocation.Expression,
                ObjectCreationExpressionSyntax created => created.Type,
                _ => null
            };
            // Cheapest checks first: a callee that is itself a long call chain has no name to
            // record, and a hostile file of such chains must not pay a line lookup, a rendering
            // or a semantic binding per site. FullSpan, not Span: a node's Span trims its trivia,
            // which walks down the first and last token paths, so on a deep chain every Span
            // costs the chain's depth.
            if (calleeSyntax is not null && calleeSyntax.FullSpan.Length > MaxUnresolvedCalleeTextLength && !HasMemberName(calleeSyntax))
            {
                return;
            }
            // The site id is per call, not per chain: the statement's start and where the
            // callee's own spelling ends (its name token's position in the full span), which
            // two calls of one chain never share, so the cap counts every call of a chain.
            var siteId = (syntax.FullSpan.Start, (calleeSyntax ?? syntax).FullSpan.End);
            var siteIsKnown = recordedSites.Contains(siteId);
            if (!siteIsKnown && capCountedSites >= MaxUnresolvedCallsPerFileSize)
            {
                AddPastCapUnresolvedCall(operation, calleeSyntax, lateBound);
                return;
            }

            var resolution = ResolveCallers(operation, UnboundCalls.CallerPosition(syntax));
            if (resolution.Callers.Count == 0)
            {
                return;
            }

            inCallerProject ??= UnboundCalls.CallerProjectFilter(rootPath, sourceFilePath);
            var call = UnboundCalls.Classify(model, syntax, renderCache.Signature, lateBound, unboundCallMemo, inCallerProject);
            foreach (var candidate in call.Narrowed.Count > 0 ? call.Narrowed : call.Candidates)
            {
                if (candidate.Locations.Any(location => location.IsInSource))
                {
                    candidateMethodIds.Add(renderCache.Signature(candidate));
                }
            }

            switch (call.Kind)
            {
                case UnboundCallKind.Missing when calleeSyntax is not null:
                    if (UnresolvedSite(syntax, calleeSyntax) is { } missing)
                    {
                        RecordSite(siteId, siteIsKnown);
                        AddUnresolvedRows(missing, resolution.Callers, resolution.FromInitializer, overloadFailure: false, receiverResolves: ReceiverResolves(syntax));
                    }

                    return;
                // On a mixed tree a library's file also compiles into the other families, where a
                // signature that needs a package no restore output supplies (System.Memory beside a
                // net48 caller) fails overload resolution against methods that do exist. That call
                // stays the unresolved site it always was; a single-family tree never takes this arm.
                case UnboundCallKind.Candidates when calleeSyntax is not null && IsOverloadFailureIntoBridgedSource(call) && !HasErrorArgument(call):
                    if (UnresolvedSite(syntax, calleeSyntax) is { } bridged)
                    {
                        RecordSite(siteId, siteIsKnown);
                        AddUnresolvedRows(bridged, resolution.Callers, resolution.FromInitializer, overloadFailure: true, receiverResolves: true);
                    }

                    return;
                case UnboundCallKind.Candidates or UnboundCallKind.DynamicReceiver:
                    // A site that gives one row for a member that exists costs what a bound call
                    // costs, so it does not use up the cap. A dynamic receiver's own node, and a
                    // late-bound site that gives a row per candidate, count against it.
                    RecordSite(siteId, siteIsKnown, countsAgainstCap: call.Kind == UnboundCallKind.DynamicReceiver || (call.IsLateBound && call.Narrowed.Count > 1));
                    AddCandidateRows(operation, call, resolution.Callers, resolution.FromInitializer);
                    CountUnboundSite(keptCandidateSites, siteId, call.Kind == UnboundCallKind.DynamicReceiver ? "DynamicReceiver" : call.Reason == CandidateReason.None ? "LateBound" : call.Reason.ToString());
                    return;
                default:
                    CountUnboundSite(droppedUnboundSites, siteId, call.Kind switch
                    {
                        UnboundCallKind.OnFailedInnerCall => "OnFailedInnerCall",
                        UnboundCallKind.Missing => "MissingWithoutName",
                        _ => call.Reason.ToString()
                    });
                    return;
            }
        }

        private void RecordSite((int Start, int End) siteId, bool siteIsKnown, bool countsAgainstCap = true)
        {
            if (!siteIsKnown && countsAgainstCap)
            {
                capCountedSites++;
            }

            recordedSites.Add(siteId);
        }

        /// <summary>
        ///     Whether an argument of the call has an error type and every project of the tree
        ///     is restored: the argument is then what failed (issue #144) and no restore can
        ///     fix it, so the candidate rows answer and the restore wording would advise
        ///     nothing. On a tree with unrestored projects the same shape stays the unresolved
        ///     site it has been (issue #146): the argument may fail for the missing package,
        ///     and restoring is what gives the call its target.
        /// </summary>
        private bool HasErrorArgument(UnboundCall call) =>
            call.Arguments.Any(argument => model.GetTypeInfo(argument.Expression).Type is { TypeKind: TypeKind.Error })
            && NuGetRestoreCache.IsEveryProjectRestored(rootPath);

        private bool IsOverloadFailureIntoBridgedSource(UnboundCall call) =>
            isBridgedTree is not null
            && call.Reason == CandidateReason.OverloadResolutionFailure
            && call.Candidates.All(candidate => candidate.Locations.Any(location => location.IsInSource))
            // Only a candidate that another family's library brought into this compilation
            // can fail for a signature the family's own references do not supply; a
            // candidate in the family's own trees binds as it always did.
            && call.Candidates.Any(candidate => candidate.Locations.Any(location => location.SourceTree is { } tree && isBridgedTree(tree)));

        /// <summary>
        ///     Past the cap, a site is kept only when its explicit namespace qualification resolves
        ///     to a package the slice's resolver knows and its target is missing, the first per
        ///     resolved purl per file: declaring packages is not free to an attacker, and the bound
        ///     keeps the output linear in file size. The purl is resolved from syntax first, so a
        ///     file of padding pays no semantic binding per site.
        /// </summary>
        private void AddPastCapUnresolvedCall(IOperation operation, SyntaxNode? calleeSyntax, bool lateBound)
        {
            var syntax = operation.Syntax;
            if (calleeSyntax is null || UnresolvedSite(syntax, calleeSyntax) is not { } site)
            {
                var position = syntax.GetLocation().GetLineSpan().StartLinePosition;
                droppedSiteKeys.Add(string.Create(CultureInfo.InvariantCulture, $"{position.Line}:{position.Character}:{syntax.RawKind}"));
                return;
            }

            // Past the cap the site gives no rows, but its in-source candidates still keep
            // their DeadCode protection: a member the call may reach is not unreachable.
            var call = UnboundCalls.Classify(model, syntax, renderCache.Signature, lateBound: false, unboundCallMemo);
            foreach (var candidate in call.Narrowed.Count > 0 ? call.Narrowed : call.Candidates)
            {
                if (candidate.Locations.Any(location => location.IsInSource))
                {
                    candidateMethodIds.Add(renderCache.Signature(candidate));
                }
            }

            if (call.Kind != UnboundCallKind.Missing)
            {
                droppedSiteKeys.Add(site.Key);
                return;
            }

            var purl = lateBound || site.Namespace is null
                ? null
                : purlResolver.Resolve(namespaceName: site.Namespace, location: sourceFilePath);
            if (purl is null || keptPackagePurls.Contains(purl))
            {
                droppedSiteKeys.Add(site.Key);
                return;
            }

            var resolution = ResolveCallers(operation, syntax.SpanStart);
            if (resolution.Callers.Count == 0)
            {
                droppedSiteKeys.Add(site.Key);
                return;
            }

            keptPackagePurls.Add(purl);
            FirstKeptPackagePurl ??= purl;
            recordedSites.Add((syntax.FullSpan.Start, calleeSyntax.FullSpan.End));
            AddUnresolvedRows(site, resolution.Callers, resolution.FromInitializer, overloadFailure: false, receiverResolves: ReceiverResolves(syntax));
        }

        /// <summary>What an unresolved row records of its site, all from syntax.</summary>
        private readonly record struct UnresolvedCallSite(
            string CleanName,
            string[] Segments,
            bool IsCreation,
            string? Namespace,
            string? ClassName,
            int Line,
            int Column,
            string Key,
            List<string> ArgumentTexts);

        private UnresolvedCallSite? UnresolvedSite(SyntaxNode syntax, SyntaxNode calleeSyntax)
        {
            var cleanName = CleanUnresolvedName(UnresolvedCalleeText(calleeSyntax), calleeSyntax);
            if (string.IsNullOrWhiteSpace(cleanName))
            {
                return null;
            }

            var location = syntax.GetLocation().GetLineSpan().StartLinePosition;
            var isCreation = syntax is ObjectCreationExpressionSyntax;
            var segments = cleanName.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            // The type part of the name: everything for a constructor call, everything but
            // the method name for an invocation ("JsonConvert.SerializeObject" -> "JsonConvert").
            var typeSegments = isCreation ? segments : segments.Length > 1 ? segments[..^1] : segments;
            var argumentTexts = syntax switch
            {
                InvocationExpressionSyntax invoked => invoked.ArgumentList.Arguments.Select(argument => SafeSyntaxText.Text(argument.Expression)).ToList(),
                ObjectCreationExpressionSyntax created => created.ArgumentList?.Arguments.Select(argument => SafeSyntaxText.Text(argument.Expression)).ToList() ?? [],
                _ => []
            };
            // A namespace is recorded ONLY when the receiver's own qualification states it
            // ("Newtonsoft.Json.JsonConvert.SerializeObject"). Guessing from the file's using
            // directives fabricates reachability: an unresolvable type in a file that imports
            // exactly one package would promote that innocent package from dependency-only to
            // reachable, and ReachabilityKind is what downstream consumers trust. Unqualified
            // receivers keep a null namespace, a null purl, and the dependency-only fallback.
            var namespaceGuess = typeSegments.Length >= 2 && IsNamespaceQualification(syntax, typeSegments[..^1])
                ? string.Join(".", typeSegments[..^1])
                : null;
            return new UnresolvedCallSite(cleanName, segments, isCreation, namespaceGuess, typeSegments.Length > 0 ? typeSegments[^1] : null,
                location.Line, location.Character, $"{location.Line}:{location.Character}:{cleanName}", argumentTexts);
        }

        /// <summary>
        ///     Records an unresolved site from syntax with the weakest evidence kind, so consumers
        ///     can tell "called but unresolvable" from "not called at all".
        /// </summary>
        private void AddUnresolvedRows(UnresolvedCallSite site, IReadOnlyList<IMethodSymbol> callers, bool fromInitializer, bool overloadFailure, bool receiverResolves)
        {
            var description = (fromInitializer, overloadFailure, receiverResolves) switch
            {
                (_, true, _) => "Call site did not bind: no overload of the target accepts the argument types this family's compilation resolved, usually because a package the signature needs was not restored. Restoring the projects gives the call its target.",
                (_, _, true) => "Call site did not bind: the receiver resolved, but the compilation has no member of this name that it can see (an extension method from a package that was not restored, a member a source generator adds, or an internal type or member of a referenced assembly).",
                (true, _, _) => "Call site did not bind; the target assembly was not available to the compilation. The caller is the constructor the compiler generates from the member initializer.",
                _ => "Call site did not bind; the target assembly was not available to the compilation."
            };
            if (fromInitializer && receiverResolves && !overloadFailure)
            {
                description += " The caller is the constructor the compiler generates from the member initializer.";
            }

            foreach (var callerSymbol in callers)
            {
                var sourceId = renderCache.Signature(callerSymbol);
                // A repeated visit of an admitted site records only the callers that have no
                // row yet: roots overlap, and the same site is handed to the walker once per
                // enclosing block.
                if (!recordedSiteCallers.Add((site.Key, sourceId)))
                {
                    continue;
                }

                methodCalls.Add(new MethodCalls
                {
                    Path = relativePath,
                    FileName = fileName,
                    Namespace = site.Namespace,
                    ClassName = site.ClassName,
                    CalledMethod = site.IsCreation ? site.ClassName ?? site.CleanName : site.Segments[^1],
                    LineNumber = site.Line + 1,
                    ColumnNumber = site.Column + 1,
                    Arguments = site.ArgumentTexts,
                    ArgumentExpressions = site.ArgumentTexts,
                    CallType = site.IsCreation ? CallType.ConstructorCall : CallType.MethodCall,
                    SourceId = sourceId,
                    TargetId = $"Unresolved:{site.CleanName}",
                    CallerMethod = renderCache.MemberName(callerSymbol),
                    CallerNamespace = renderCache.Display(callerSymbol.ContainingNamespace),
                    CallerClass = GetNamedContainingTypeName(callerSymbol),
                    IsInternal = false,
                    EvidenceKind = AnalysisEvidenceKind.SourceUnresolved,
                    Evidence =
                    [
                        new AnalysisEvidence
                        {
                            Kind = AnalysisEvidenceKind.SourceUnresolved,
                            Source = "roslyn-source-unresolved",
                            Confidence = "Low",
                            Description = description,
                            FileName = fileName,
                            LineNumber = site.Line + 1,
                            ColumnNumber = site.Column + 1
                        }
                    ]
                });
            }
        }

        /// <summary>
        ///     Rows for a call whose candidates Roslyn named (issue #144). A call that did not bind
        ///     targets the first candidate its bound arguments admit, in ordinal signature order
        ///     (the overload is a guess when several remain, and the confidence says so); a
        ///     late-bound call targets every admitted candidate, as the run time picks among them;
        ///     candidates in more than one assembly, or a <c>dynamic</c> receiver, give one row with
        ///     no member target and no package (<c>Candidates:&lt;name&gt;</c>,
        ///     <c>Dynamic:&lt;name&gt;</c>), because choosing one would credit a package the call
        ///     may never reach.
        /// </summary>
        private void AddCandidateRows(IOperation operation, UnboundCall call, IReadOnlyList<IMethodSymbol> callers, bool fromInitializer)
        {
            var syntax = operation.Syntax;
            var location = syntax.GetLocation().GetLineSpan().StartLinePosition;
            var argumentExpressions = call.Arguments.Select(argument => SafeSyntaxText.Text(argument.Expression)).ToList();
            var isCreation = syntax is not InvocationExpressionSyntax;
            IReadOnlyList<IMethodSymbol?> targets = call.Kind == UnboundCallKind.DynamicReceiver || call.Target is null
                ? new IMethodSymbol?[] { null }
                : call.IsLateBound ? call.Narrowed.Take(MaxLateBoundTargets).ToList<IMethodSymbol?>() : new IMethodSymbol?[] { call.Target };
            var reason = call.Kind == UnboundCallKind.DynamicReceiver ? "late-bound on a dynamic receiver" : call.Reason == CandidateReason.None ? "LateBound" : call.Reason.ToString();
            // A guess between the candidates that remain scores 1 (a virtual candidate): the
            // first in ordinal order is a choice of convenience, and reachability must not
            // rank it as a bound call.
            var isGuess = call.IsGuess;
            var evidenceKind = isGuess ? AnalysisEvidenceKind.SourceRoslynVirtualCandidate : AnalysisEvidenceKind.SourceCandidate;
            var confidence = targets[0] is null || (!call.IsLateBound && call.Narrowed.Count > 1) ? "Low" : "Medium";
            var description = call.Kind == UnboundCallKind.DynamicReceiver
                ? "Late-bound call on a dynamic receiver: the member is looked up at run time, so the row names it without a target."
                : call.Target is null
                    ? $"Call site did not bind ({reason}); its {Count(call.Narrowed.Count)} candidate(s) live in more than one assembly, so the row credits no member and no package."
                    : call.IsLateBound
                        ? $"Late-bound call; the run time picks among the {Count(call.Narrowed.Count)} candidate(s) Roslyn names for it, and this is one of them."
                        : call.Narrowed.Count > 1
                            ? $"Call site did not bind ({reason}); the target is the first, in ordinal signature order, of the {Count(call.Narrowed.Count)} candidate(s) its bound arguments admit."
                            : $"Call site did not bind ({reason}); the target is the only candidate its bound arguments admit.";
            if (fromInitializer)
            {
                description += " The caller is the constructor the compiler generates from the member initializer.";
            }

            foreach (var target in targets)
            {
                var targetId = target is null
                    ? (call.Kind == UnboundCallKind.DynamicReceiver ? "Dynamic:" : "Candidates:") + call.MemberName
                    : renderCache.Signature(target);
                if (string.IsNullOrWhiteSpace(targetId))
                {
                    continue;
                }

                // An extension call is rendered as its static method, constructed with the type
                // arguments the receiver gave it: the receiver is the first parameter, as it is
                // in the invocation operation of a call that binds.
                var rendered = target?.GetConstructedReducedFrom() ?? target;
                var argumentList = rendered is null
                    ? argumentExpressions
                    : rendered.Parameters.Select(parameter => renderCache.NormalizedFullyQualified(parameter.Type)).ToList();
                var isInMetadata = target?.Locations.Any(locationInfo => locationInfo.IsInMetadata) == true;
                var isInSource = target?.Locations.Any(locationInfo => locationInfo.IsInSource) == true;
                var isInternal = target is not null && (isInSource || SymbolEqualityComparer.Default.Equals(target.ContainingAssembly, model.Compilation.Assembly)) && !isInMetadata;
                var calledMethod = rendered is null
                    ? call.MemberName
                    : rendered.MethodKind == MethodKind.Constructor
                        ? rendered.ContainingType?.Name ?? rendered.Name
                        : IsNestedFunction(rendered) ? renderCache.MemberName(rendered) : renderCache.NormalizedErrorMessage(rendered);
                var siteKey = string.Create(CultureInfo.InvariantCulture, $"{location.Line}:{location.Character}:{syntax.FullSpan.End}");
                foreach (var callerSymbol in callers)
                {
                    var sourceId = renderCache.Signature(callerSymbol);
                    if (string.IsNullOrWhiteSpace(sourceId) || !recordedCandidateRows.Add((siteKey, sourceId, targetId)))
                    {
                        continue;
                    }

                    methodCalls.Add(new MethodCalls
                    {
                        Path = relativePath,
                        FileName = fileName,
                        Assembly = target is null ? null : renderCache.Display(target.ContainingAssembly),
                        Module = target is null ? null : renderCache.Display(target.ContainingModule),
                        Namespace = target is null ? null : renderCache.Display(target.ContainingNamespace),
                        ClassName = target is null ? null : GetNamedContainingTypeName(target),
                        CalledMethod = calledMethod,
                        LineNumber = location.Line + 1,
                        ColumnNumber = location.Character + 1,
                        Arguments = argumentList,
                        ArgumentExpressions = argumentExpressions,
                        CallType = isCreation ? CallType.ConstructorCall : CallType.MethodCall,
                        SourceId = sourceId,
                        TargetId = targetId,
                        CallerMethod = renderCache.MemberName(callerSymbol),
                        CallerNamespace = renderCache.Display(callerSymbol.ContainingNamespace),
                        CallerClass = GetNamedContainingTypeName(callerSymbol),
                        IsInternal = isInternal,
                        EvidenceKind = evidenceKind,
                        Evidence =
                        [
                            new AnalysisEvidence
                            {
                                Kind = evidenceKind,
                                Source = "roslyn-source-candidate",
                                Confidence = confidence,
                                Description = description,
                                FileName = fileName,
                                LineNumber = location.Line + 1,
                                ColumnNumber = location.Character + 1
                            }
                        ]
                    });
                }
            }

            static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>The most targets one late-bound call site gives rows for; a member group larger than this is cut in ordinal order.</summary>
        private const int MaxLateBoundTargets = 64;

        /// <summary>
        ///     Whether a member name can be walked out of the callee at all: the top node is one
        ///     of the name-bearing kinds. Size decides nothing here; what the name is (the
        ///     spine's dotted name, or the member name alone past a value receiver) is decided
        ///     by <see cref="UnresolvedCalleeText" />.
        /// </summary>
        private static bool HasMemberName(SyntaxNode callee) => callee is MemberAccessExpressionSyntax
            or MemberBindingExpressionSyntax
            or Microsoft.CodeAnalysis.CSharp.Syntax.QualifiedNameSyntax
            or AliasQualifiedNameSyntax
            or Microsoft.CodeAnalysis.CSharp.Syntax.SimpleNameSyntax;

        /// <summary>
        ///     The callee's spelling. Past <see cref="MaxUnresolvedCalleeTextLength" /> the
        ///     spelling is decided by shape, not size: a callee's full span crosses the cap
        ///     through its type arguments or through trivia the call does not control, and the
        ///     left spine of name nodes still spells a dotted name whose namespace is the one
        ///     fact that resolves it to a package. The spine is walked one identifier per level
        ///     (never a span or a text render, whose walks cost the chain's depth per level), a
        ///     receiver that is itself a value ends it at the member name as before, and the
        ///     walk is bounded at <see cref="MaxUnresolvedCalleeSegments" /> segments.
        /// </summary>
        private static string UnresolvedCalleeText(SyntaxNode callee)
        {
            if (callee.FullSpan.Length <= MaxUnresolvedCalleeTextLength)
            {
                return SafeSyntaxText.Text(callee);
            }

            // Collected rightmost first (the walk descends the spine), then read back as a name.
            var segments = new List<string>(8);
            var current = callee;
            var levels = 0;
            while (true)
            {
                if (current is Microsoft.CodeAnalysis.CSharp.Syntax.GenericNameSyntax generic)
                {
                    segments.Add(generic.Identifier.ValueText);
                    break;
                }
                // A `?.` binding's receiver lives on the enclosing conditional access and is a
                // value, so the member name ends the name; the `global` alias is not a segment
                // of the name the full text would have carried either.
                if (current is MemberBindingExpressionSyntax memberBinding)
                {
                    segments.Add(memberBinding.Name.Identifier.ValueText);
                    break;
                }
                if (current is Microsoft.CodeAnalysis.CSharp.Syntax.SimpleNameSyntax simple)
                {
                    if (simple.Identifier.ValueText != "global")
                    {
                        segments.Add(simple.Identifier.ValueText);
                    }
                    break;
                }
                if (levels >= MaxUnresolvedCalleeSegments)
                {
                    break;
                }
                switch (current)
                {
                    case MemberAccessExpressionSyntax memberAccess:
                        segments.Add(memberAccess.Name.Identifier.ValueText);
                        current = memberAccess.Expression;
                        break;
                    case Microsoft.CodeAnalysis.CSharp.Syntax.QualifiedNameSyntax qualified:
                        segments.Add(qualified.Right.Identifier.ValueText);
                        current = qualified.Left;
                        break;
                    case AliasQualifiedNameSyntax aliasQualified:
                        segments.Add(aliasQualified.Name.Identifier.ValueText);
                        current = aliasQualified.Alias;
                        break;
                    default:
                        // A value chain: the receiver is not a name, and the member name alone stands.
                        return segments.Count > 0 ? segments[0] : string.Empty;
                }
                levels++;
            }
            segments.Reverse();
            return string.Join(".", segments);
        }

        private static string CleanUnresolvedName(string name, SyntaxNode site)
        {
            // An alias qualifier that names a root namespace goes: `global::` and an extern
            // alias's `Time::` (issue #157), so the namespace that follows is what resolves a
            // package. A using alias's qualifier (`pbr::` for `using pbr = ...Reflection;`)
            // stands for a namespace of its own and stays.
            var cleaned = name.Replace("global::", string.Empty, StringComparison.Ordinal).Trim();
            var qualifier = cleaned.IndexOf("::", StringComparison.Ordinal);
            if (qualifier > 0 && cleaned.AsSpan(0, qualifier).IndexOfAny(" .<(") < 0 &&
                IsExternAliasInScope(site, cleaned[..qualifier]))
            {
                cleaned = cleaned[(qualifier + 2)..].Trim();
            }
            var genericIndex = cleaned.IndexOf('<');
            if (genericIndex >= 0)
            {
                cleaned = cleaned[..genericIndex].Trim();
            }
            return cleaned;
        }

        private static bool IsExternAliasInScope(SyntaxNode site, string alias)
        {
            foreach (var ancestor in site.Ancestors())
            {
                var externs = ancestor switch
                {
                    CompilationUnitSyntax unit => unit.Externs,
                    BaseNamespaceDeclarationSyntax declaration => declaration.Externs,
                    _ => default
                };
                foreach (var directive in externs)
                {
                    if (string.Equals(directive.Identifier.ValueText, alias, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        ///     True when the leading segments of an unresolved receiver really are a namespace
        ///     qualification (<c>Newtonsoft.Json</c> in <c>Newtonsoft.Json.JsonConvert.Serialize</c>)
        ///     rather than a value chain (<c>client</c> in <c>client.Inner.Send</c>). Recording
        ///     the head of a value chain as a namespace puts noise in the Namespace field of
        ///     every unresolved edge, so the head has to look like, and resolve like, a
        ///     namespace: a symbol that resolves to a local, parameter, field or property is
        ///     decisive, and for the common case where nothing resolves at all the .NET naming
        ///     convention (namespace segments are capitalised) is the tiebreak.
        /// </summary>
        private bool IsNamespaceQualification(Microsoft.CodeAnalysis.SyntaxNode syntax, string[] namespaceSegments)
        {
            foreach (var segment in namespaceSegments)
            {
                if (segment.Length == 0 || !(char.IsUpper(segment[0]) || segment[0] == '_'))
                {
                    return false;
                }
            }
            var leftmost = syntax switch
            {
                InvocationExpressionSyntax invocation => LeftmostIdentifier(invocation.Expression),
                ObjectCreationExpressionSyntax created => LeftmostIdentifier(created.Type),
                _ => null
            };
            if (leftmost is null)
            {
                return true;
            }
            // A resolved value receiver is never a namespace, whatever it is named.
            return model.GetSymbolInfo(leftmost).Symbol is not (ILocalSymbol or IParameterSymbol or IFieldSymbol or IPropertySymbol);
        }

        private static IdentifierNameSyntax? LeftmostIdentifier(Microsoft.CodeAnalysis.SyntaxNode? node) => node switch
        {
            IdentifierNameSyntax identifier => identifier,
            MemberAccessExpressionSyntax memberAccess => LeftmostIdentifier(memberAccess.Expression),
            Microsoft.CodeAnalysis.CSharp.Syntax.QualifiedNameSyntax qualified => LeftmostIdentifier(qualified.Left),
            Microsoft.CodeAnalysis.CSharp.Syntax.AliasQualifiedNameSyntax aliased => LeftmostIdentifier(aliased.Name),
            _ => null
        };

        /// <summary>
        ///     Whether the call's receiver (or the created type) resolved, which decides how an
        ///     unresolved row explains itself: when it did, the member is what the compilation
        ///     lacks, not the receiver's assembly. A namespace or type receiver (the <c>Path</c> in
        ///     <c>Path.GetFileName</c>) has no type and resolves through its symbol.
        /// </summary>
        private bool ReceiverResolves(SyntaxNode syntax)
        {
            if (syntax is ObjectCreationExpressionSyntax created)
            {
                return !IsErrorSymbol(model.GetSymbolInfo(created.Type).Symbol);
            }

            if (syntax is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax memberAccess })
            {
                return false;
            }

            // An internal type of a referenced assembly is found but inaccessible: the assembly
            // is there, so the call is not blamed on a missing one.
            var receiverInfo = model.GetSymbolInfo(memberAccess.Expression);
            if (receiverInfo.CandidateReason == CandidateReason.Inaccessible && receiverInfo.CandidateSymbols.Any(candidate => candidate is INamedTypeSymbol))
            {
                return true;
            }

            var receiverType = model.GetTypeInfo(memberAccess.Expression).Type;
            if (receiverType is not null)
            {
                return receiverType.TypeKind != TypeKind.Error && receiverType.Kind != SymbolKind.ErrorType;
            }

            return !IsErrorSymbol(receiverInfo.Symbol);
        }

        private static bool IsErrorSymbol(ISymbol? symbol) => symbol is null || symbol.Kind == SymbolKind.ErrorType;

        public override void VisitObjectCreation(IObjectCreationOperation operation)
        {
            AddMethodCall(operation, operation.Constructor, CallType.ConstructorCall, operation.Arguments);
            AddReflectionConstructorCandidate(operation);
            base.VisitObjectCreation(operation);
        }

        public override void VisitPropertyReference(IPropertyReferenceOperation operation)
        {
            foreach (var accessor in ImplicitCalls.Accessors(operation, operation.Property))
            {
                AddMethodCall(operation, accessor, CallTypeOf(accessor), []);
            }

            base.VisitPropertyReference(operation);
        }

        private static CallType CallTypeOf(IMethodSymbol method) => method.MethodKind switch
        {
            MethodKind.Constructor => CallType.ConstructorCall,
            MethodKind.PropertyGet => CallType.PropertyGet,
            MethodKind.PropertySet => CallType.PropertySet,
            _ => CallType.MethodCall
        };

        /// <summary>
        ///     Whether a call the compiler adds gets a row. Operators and pattern members of the
        ///     framework are left out: nearly every statement has one and none of them says anything
        ///     about the program.
        /// </summary>
        private static bool IsListed(IMethodSymbol method) =>
            method.Locations.Any(location => location.IsInSource)
            || (method.ContainingAssembly is { } assembly && !FrameworkReferences.IsFrameworkAssemblyName(assembly.Identity.Name));

        private void AddImplicitCalls(IOperation operation)
        {
            foreach (var call in ImplicitCalls.For(operation, model))
            {
                if (!IsListed(call.Method))
                {
                    continue;
                }

                var (callers, fromInitializer) = ResolveCallers(operation, call.Syntax.SpanStart);
                AddCallRows(call.Method, CallTypeOf(call.Method), callers, CompilerAdded(call.Construct, fromInitializer), call.Syntax.GetLocation(), [], []);
                if (call.Receiver is not null && !call.Receiver.IsValueType && (call.Method.IsVirtual || call.Method.IsAbstract || call.Method.IsOverride))
                {
                    AddDispatchCandidates(operation, call.Method, call.Receiver, call.Syntax, []);
                }
            }
        }

        private static string CompilerAdded(string construct, bool fromInitializer)
        {
            var description = $"The compiler adds this call ({construct}).";
            return fromInitializer ? description + " The caller is the constructor the compiler generates from the member initializer." : description;
        }

        /// <summary>
        ///     The base constructor calls the compiler adds to the constructors of the classes this
        ///     file declares: for a written constructor with no initializer at its declaration, for
        ///     a primary constructor at the class's name, and for a generated one at the class's
        ///     name in the first part of a partial class.
        /// </summary>
        public void AddImplicitBaseCalls(SyntaxNode root)
        {
            // Once per type: the parts of a partial class share their constructors.
            var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var node in root.DescendantNodes(node => node is not (Microsoft.CodeAnalysis.CSharp.Syntax.BlockSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax)))
            {
                if (node is not (Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.RecordDeclarationSyntax or Microsoft.CodeAnalysis.VisualBasic.Syntax.ClassBlockSyntax)
                    || model.GetDeclaredSymbol(node) is not INamedTypeSymbol { TypeKind: TypeKind.Class, BaseType: { TypeKind: TypeKind.Class, SpecialType: not (SpecialType.System_Object or SpecialType.System_ValueType) } baseType } type
                    || !seen.Add(type))
                {
                    continue;
                }

                var first = type.DeclaringSyntaxReferences.FirstOrDefault();
                var generatedAt = first is not null && first.SyntaxTree == root.SyntaxTree ? TypeIdentifier(first.GetSyntax()) : null;
                var copyConstructor = ImplicitCalls.CopyConstructor(type);
                foreach (var constructor in type.InstanceConstructors)
                {
                    var position = constructor.IsImplicitlyDeclared ? generatedAt : WrittenImplicitBaseCall(constructor, root.SyntaxTree);
                    if (position is null)
                    {
                        continue;
                    }

                    var target = constructor.IsImplicitlyDeclared && SymbolEqualityComparer.Default.Equals(constructor, copyConstructor)
                        ? ImplicitCalls.CopyConstructor(baseType)
                        : ImplicitCalls.ImplicitBaseConstructor(baseType, type, model.Compilation);
                    if (target is null)
                    {
                        continue;
                    }

                    // A generated constructor is no code anyone can delete, so it is not dead code.
                    if (constructor.IsImplicitlyDeclared)
                    {
                        candidateMethodIds.Add(renderCache.Signature(constructor));
                    }

                    AddCallRows(target, CallType.ConstructorCall, [constructor], CompilerAdded("implicit base constructor call", false), position, [], []);
                }
            }
        }

        private static Location? TypeIdentifier(SyntaxNode declaration) => declaration switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax type => type.Identifier.GetLocation(),
            Microsoft.CodeAnalysis.VisualBasic.Syntax.ClassStatementSyntax statement => statement.Identifier.GetLocation(),
            Microsoft.CodeAnalysis.VisualBasic.Syntax.ClassBlockSyntax block => block.ClassStatement.Identifier.GetLocation(),
            _ => null
        };

        /// <summary>Where a written constructor declared in <paramref name="tree" /> calls its base without saying so, or null.</summary>
        private static Location? WrittenImplicitBaseCall(IMethodSymbol constructor, SyntaxTree tree)
        {
            var part = InitializerPart(constructor);
            var declaration = part.DeclaringSyntaxReferences.FirstOrDefault();
            if (declaration is null || declaration.SyntaxTree != tree || part.IsExtern)
            {
                return null;
            }

            switch (declaration.GetSyntax())
            {
                // A primary constructor, whose base call is written after the base type if at all.
                case Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax primary:
                    return primary.BaseList?.Types.Any(type => type is PrimaryConstructorBaseTypeSyntax) == true ? null : primary.Identifier.GetLocation();
                case Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax { Initializer: null } written:
                    return written.GetLocation();
                case Microsoft.CodeAnalysis.VisualBasic.Syntax.SubNewStatementSyntax statement:
                    var body = (statement.Parent as Microsoft.CodeAnalysis.VisualBasic.Syntax.ConstructorBlockSyntax)?.Statements.FirstOrDefault();
                    return IsVisualBasicConstructorChain(body) ? null : statement.GetLocation();
                default:
                    return null;
            }
        }

        private static bool IsVisualBasicConstructorChain(Microsoft.CodeAnalysis.VisualBasic.Syntax.StatementSyntax? statement)
        {
            var expression = statement switch
            {
                Microsoft.CodeAnalysis.VisualBasic.Syntax.ExpressionStatementSyntax call => call.Expression,
                Microsoft.CodeAnalysis.VisualBasic.Syntax.CallStatementSyntax call => call.Invocation,
                _ => null
            };
            if (expression is Microsoft.CodeAnalysis.VisualBasic.Syntax.InvocationExpressionSyntax invocation)
            {
                expression = invocation.Expression;
            }

            return expression is Microsoft.CodeAnalysis.VisualBasic.Syntax.MemberAccessExpressionSyntax
            {
                Expression: Microsoft.CodeAnalysis.VisualBasic.Syntax.MyBaseExpressionSyntax
                    or Microsoft.CodeAnalysis.VisualBasic.Syntax.MeExpressionSyntax
                    or Microsoft.CodeAnalysis.VisualBasic.Syntax.MyClassExpressionSyntax,
                Name.Identifier.ValueText: var name
            } && name.Equals("New", StringComparison.OrdinalIgnoreCase);
        }

        public override void VisitDelegateCreation(IDelegateCreationOperation operation)
        {
            AddCallbackTarget(operation, operation.Target, CallType.DelegateInvoke, AnalysisEvidenceKind.SourceRoslynDelegateTarget, "Delegate target inferred from Roslyn delegate creation operation.");
            base.VisitDelegateCreation(operation);
        }

        public override void VisitEventAssignment(IEventAssignmentOperation operation)
        {
            AddCallbackTarget(operation, operation.HandlerValue, operation.Adds ? CallType.EventSubscribe : CallType.EventUnsubscribe, AnalysisEvidenceKind.SourceRoslynDelegateTarget, "Event handler target inferred from Roslyn event assignment operation.");
            base.VisitEventAssignment(operation);
        }

        public override void VisitAnonymousFunction(IAnonymousFunctionOperation operation)
        {
            AddInferredMethodCall(operation, operation.Symbol, CallType.DelegateInvoke, [], ["source-lambda-target"], AnalysisEvidenceKind.SourceRoslynDelegateTarget, "Lambda callback target inferred from Roslyn anonymous-function operation.", "Medium", operation.Symbol.ContainingSymbol as IMethodSymbol);
            base.VisitAnonymousFunction(operation);
        }

        private void AddMethodCall(IOperation operation, IMethodSymbol? targetMethod, CallType callType, IEnumerable<IArgumentOperation> arguments)
        {
            // A primary constructor's base call binds at the base type's name, where the
            // enclosing symbol is the type; inside its argument list it is the constructor.
            var callerPosition = operation.Syntax is PrimaryConstructorBaseTypeSyntax baseType
                ? baseType.ArgumentList.OpenParenToken.Span.End
                : operation.Syntax.SpanStart;
            if (targetMethod is null)
            {
                return;
            }

            var (callers, fromInitializer) = ResolveCallers(operation, callerPosition);
            var argumentList = arguments.Select(argument => renderCache.NormalizedFullyQualified(argument.Parameter?.Type ?? argument.Value.Type)).ToList();
            var argumentExpressions = arguments.Select(argument => SafeSyntaxText.Text(argument.Value.Syntax)).ToList();
            var description = fromInitializer
                ? "Call discovered from Roslyn semantic operation. The caller is the constructor the compiler generates from the member initializer."
                : "Call discovered from Roslyn semantic operation.";
            AddCallRows(targetMethod, callType, callers, description, operation.Syntax.GetLocation(), argumentList, argumentExpressions);
        }

        private void AddCallRows(IMethodSymbol targetMethod, CallType callType, IReadOnlyList<IMethodSymbol> callers, string description, Location position, List<string> argumentList, List<string> argumentExpressions)
        {
            if (callers.Count == 0)
            {
                return;
            }

            var location = position.GetLineSpan().StartLinePosition;
            var targetId = renderCache.Signature(targetMethod);
            if (string.IsNullOrWhiteSpace(targetId))
            {
                return;
            }

            var targetLocations = targetMethod.Locations;
            var isInMetadata = targetLocations.Any(locationInfo => locationInfo.IsInMetadata);
            var isInSource = targetLocations.Any(locationInfo => locationInfo.IsInSource);
            var isInternal = isInSource || SymbolEqualityComparer.Default.Equals(targetMethod.ContainingAssembly, model.Compilation.Assembly);
            var calledMethod = targetMethod.MethodKind == MethodKind.Constructor
                ? targetMethod.ContainingType?.Name ?? targetMethod.Name
                : IsNestedFunction(targetMethod) ? renderCache.MemberName(targetMethod) : renderCache.NormalizedErrorMessage(targetMethod);

            // A member initializer's calls emit one row per owner constructor, in declaration
            // order (issue #130), keeping the initializer's own line and column.
            foreach (var callerSymbol in callers)
            {
                var sourceId = renderCache.Signature(callerSymbol);
                if (string.IsNullOrWhiteSpace(sourceId))
                {
                    continue;
                }

                methodCalls.Add(new MethodCalls
                {
                    Path = relativePath,
                    FileName = fileName,
                    Assembly = renderCache.Display(targetMethod.ContainingAssembly),
                    Module = renderCache.Display(targetMethod.ContainingModule),
                    Namespace = renderCache.Display(targetMethod.ContainingNamespace),
                    ClassName = GetNamedContainingTypeName(targetMethod),
                    CalledMethod = calledMethod,
                    LineNumber = location.Line + 1,
                    ColumnNumber = location.Character + 1,
                    Arguments = argumentList,
                    ArgumentExpressions = argumentExpressions,
                    CallType = callType,
                    SourceId = sourceId,
                    TargetId = targetId,
                    CallerMethod = renderCache.MemberName(callerSymbol),
                    CallerNamespace = renderCache.Display(callerSymbol.ContainingNamespace),
                    CallerClass = GetNamedContainingTypeName(callerSymbol),
                    IsInternal = isInternal && !isInMetadata,
                    EvidenceKind = AnalysisEvidenceKind.SourceRoslynDirect,
                    Evidence =
                    [
                        new AnalysisEvidence
                        {
                            Kind = AnalysisEvidenceKind.SourceRoslynDirect,
                            Source = "roslyn-source",
                            Description = description,
                            FileName = fileName,
                            LineNumber = location.Line + 1,
                            ColumnNumber = location.Character + 1
                        }
                    ]
                });
            }
        }

        /// <summary>Call sites of this file whose dispatch lookup lost a candidate to a Roslyn failure (issue #64).</summary>
        public int AbandonedDispatchSites { get; private set; }

        /// <summary>Location and member of the first such call site, for the slice diagnostic.</summary>
        public string? FirstAbandonedDispatch { get; private set; }

        private void AddSourceDispatchCandidates(IInvocationOperation operation)
        {
            // A non-virtual invocation of a virtual member - `base.M()`, VB `MyBase.M()` /
            // `MyClass.M()` - runs exactly the bound method, so no override is a candidate.
            if (operation.IsVirtual)
            {
                AddDispatchCandidates(operation, operation.TargetMethod, operation.Instance?.Type, operation.Syntax, operation.Arguments);
            }
        }

        private void AddDispatchCandidates(IOperation operation, IMethodSymbol targetMethod, ITypeSymbol? receiverType, SyntaxNode syntax, IEnumerable<IArgumentOperation> arguments)
        {
            if (!ShouldInferDispatchCandidates(targetMethod))
            {
                return;
            }

            var lookup = dispatchIndex.LookupAcross(targetMethod, receiverType, dispatchSiblings);
            if (lookup.Failure is { } failure)
            {
                AbandonedDispatchSites++;
                if (FirstAbandonedDispatch is null)
                {
                    var line = syntax.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    FirstAbandonedDispatch = string.Create(CultureInfo.InvariantCulture, $"{sourceFilePath}:{line} ('{failure.MemberName}' on '{failure.TypeName}', {failure.ExceptionType})");
                }
            }

            // Sealed/struct receivers resolve to the exact implementation; remaining candidates
            // are ranked instantiated-first with per-edge confidence. Even an exact resolution is a
            // *synthesized* edge, not a witnessed call site, so it keeps the VirtualCandidate
            // evidence kind, consumers that trust SourceRoslynDirect must only see real call
            // sites. DispatchConfidence = "exact" carries the resolution fact.
            foreach (var (candidate, dispatchConfidence) in lookup.Candidates.Take(16))
            {
                var isExact = dispatchConfidence == "exact";
                AddInferredMethodCall(
                    operation,
                    candidate,
                    CallType.MethodCall,
                    arguments,
                    [isExact ? "source-dispatch-exact" : "source-dispatch-candidate"],
                    AnalysisEvidenceKind.SourceRoslynVirtualCandidate,
                    isExact
                        ? "Dispatch resolved exactly (sealed receiver); edge synthesized from type hierarchy, not a witnessed call site."
                        : "Virtual/interface dispatch candidate inferred from source type hierarchy.",
                    isExact ? "High" : dispatchConfidence == "rta-candidate" ? "Medium" : "Low",
                    dispatchConfidence: dispatchConfidence,
                    position: syntax);
            }
        }

        private void AddFrameworkAndReflectionCandidates(IInvocationOperation operation)
        {
            AddDelegateArgumentCallbackCandidates(operation);
            AddDiFrameworkCandidates(operation);
            AddReflectionCandidates(operation);
        }

        private void AddDelegateArgumentCallbackCandidates(IInvocationOperation operation)
        {
            if (!IsFrameworkCallbackRegistration(operation.TargetMethod))
            {
                return;
            }

            foreach (var argument in operation.Arguments)
            {
                if (argument.Value.Type?.TypeKind == TypeKind.Delegate)
                {
                    AddCallbackTarget(operation, argument.Value, CallType.DelegateInvoke, AnalysisEvidenceKind.FrameworkModel, "Framework callback target inferred from delegate argument registration.");
                }
            }
        }

        private void AddDiFrameworkCandidates(IInvocationOperation operation)
        {
            var methodName = operation.TargetMethod.Name;
            if (methodName is "AddSingleton" or "AddScoped" or "AddTransient" or "AddHostedService")
            {
                foreach (var implementationType in ResolveRegistrationImplementationTypes(operation))
                {
                    AddTypeConstructorCandidate(operation, implementationType, AnalysisEvidenceKind.FrameworkModel, $"DI registration {methodName} inferred service implementation constructor.");
                }
            }

            if (methodName is "GetService" or "GetRequiredService")
            {
                foreach (var serviceType in ResolveServiceProviderTypes(operation))
                {
                    AddTypeConstructorCandidate(operation, serviceType, AnalysisEvidenceKind.FrameworkModel, $"DI service resolution {methodName} inferred service constructor.");
                }
            }
        }

        private void AddReflectionCandidates(IInvocationOperation operation)
        {
            var method = operation.TargetMethod;
            var containingType = NormalizeSymbolName(method.ContainingType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty);
            if (containingType == "System.Activator" && method.Name == "CreateInstance")
            {
                foreach (var createdType in ResolveActivatorTypes(operation))
                {
                    AddTypeConstructorCandidate(operation, createdType, AnalysisEvidenceKind.ReflectionHeuristic, "Activator.CreateInstance target inferred from generic type or typeof argument.");
                }
            }

            if (method.Name == "GetMethod" && operation.Instance is ITypeOfOperation typeOf && operation.Arguments.FirstOrDefault()?.Value is { } methodNameOperation && TryGetStringConstant(methodNameOperation, out var reflectedMethodName))
            {
                foreach (var reflectedMethod in ResolveMethodsByName(typeOf.TypeOperand, reflectedMethodName))
                {
                    AddInferredMethodCall(operation, reflectedMethod, CallType.MethodCall, [], ["reflection-getmethod"], AnalysisEvidenceKind.ReflectionHeuristic, "Reflection GetMethod target inferred from typeof(...) and literal method name.", "Low");
                }
            }
        }

        private void AddReflectionConstructorCandidate(IObjectCreationOperation operation)
        {
            if (operation.Type is INamedTypeSymbol createdType && IsFrameworkType(operation.Constructor?.ContainingType))
            {
                AddTypeConstructorCandidate(operation, createdType, AnalysisEvidenceKind.FrameworkModel, "Framework-created type constructor inferred from object creation.");
            }
        }

        private IEnumerable<INamedTypeSymbol> ResolveRegistrationImplementationTypes(IInvocationOperation operation)
        {
            foreach (var typeArgument in operation.TargetMethod.TypeArguments.OfType<INamedTypeSymbol>().Reverse().Take(1))
            {
                yield return typeArgument;
            }

            foreach (var argument in operation.Arguments)
            {
                if (argument.Value is ITypeOfOperation { TypeOperand: INamedTypeSymbol namedType })
                {
                    yield return namedType;
                }
            }
        }

        private IEnumerable<INamedTypeSymbol> ResolveServiceProviderTypes(IInvocationOperation operation)
        {
            foreach (var typeArgument in operation.TargetMethod.TypeArguments.OfType<INamedTypeSymbol>())
            {
                yield return typeArgument;
            }
            foreach (var argument in operation.Arguments)
            {
                if (argument.Value is ITypeOfOperation { TypeOperand: INamedTypeSymbol namedType })
                {
                    yield return namedType;
                }
            }
        }

        private IEnumerable<INamedTypeSymbol> ResolveActivatorTypes(IInvocationOperation operation)
        {
            foreach (var typeArgument in operation.TargetMethod.TypeArguments.OfType<INamedTypeSymbol>())
            {
                yield return typeArgument;
            }
            foreach (var argument in operation.Arguments)
            {
                if (argument.Value is ITypeOfOperation { TypeOperand: INamedTypeSymbol namedType })
                {
                    yield return namedType;
                }
            }
        }

        private IEnumerable<IMethodSymbol> ResolveMethodsByName(ITypeSymbol type, string methodName)
        {
            if (type is not INamedTypeSymbol namedType)
            {
                yield break;
            }

            foreach (var method in namedType.GetMembers(methodName).OfType<IMethodSymbol>().Where(method => method.MethodKind == MethodKind.Ordinary))
            {
                yield return method;
            }
        }

        private void AddTypeConstructorCandidate(IOperation operation, INamedTypeSymbol type, AnalysisEvidenceKind evidenceKind, string description)
        {
            var constructor = type.InstanceConstructors
                .Where(ctor => !ctor.IsStatic)
                .OrderBy(ctor => ctor.Parameters.Length)
                .FirstOrDefault();
            if (constructor is null || constructor.IsImplicitlyDeclared)
            {
                return;
            }

            AddInferredMethodCall(operation, constructor, CallType.ConstructorCall, [], [evidenceKind == AnalysisEvidenceKind.ReflectionHeuristic ? "reflection-constructor" : "framework-constructor"], evidenceKind, description, evidenceKind == AnalysisEvidenceKind.ReflectionHeuristic ? "Low" : "Medium");
        }

        private bool TryGetStringConstant(IOperation operation, out string value)
        {
            var constant = model.GetConstantValue(operation.Syntax);
            value = constant.HasValue ? constant.Value as string ?? string.Empty : string.Empty;
            return !string.IsNullOrWhiteSpace(value);
        }

        private static bool IsFrameworkCallbackRegistration(IMethodSymbol method)
        {
            var name = method.Name;
            var ns = method.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            return ns.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) || name.StartsWith("Map", StringComparison.Ordinal) || name.StartsWith("Use", StringComparison.Ordinal) || name is "Run" or "On" or "Subscribe";
        }

        private static bool IsFrameworkType(INamedTypeSymbol? type)
        {
            var ns = type?.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            return ns.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) || ns.StartsWith("Microsoft.Extensions", StringComparison.Ordinal);
        }

        private void AddCallbackTarget(IOperation operation, IOperation? callbackOperation, CallType callType, AnalysisEvidenceKind evidenceKind, string description)
        {
            var callback = ResolveCallbackMethod(callbackOperation);
            if (callback is null)
            {
                return;
            }

            AddInferredMethodCall(operation, callback, callType, [], ["source-callback-target"], evidenceKind, description, "Medium");
        }

        private void AddInferredMethodCall(IOperation operation, IMethodSymbol targetMethod, CallType callType, IEnumerable<IArgumentOperation> arguments, List<string> argumentExpressions, AnalysisEvidenceKind evidenceKind, string description, string confidence, IMethodSymbol? callerOverride = null, string? dispatchConfidence = null, SyntaxNode? position = null)
        {
            // An explicit caller override stays single; otherwise a member-initializer root
            // attributes to the constructor owners (issue #130), one row per owner.
            var (callers, fromInitializer) = callerOverride is not null ? ([callerOverride], false) : ResolveCallers(operation, (position ?? operation.Syntax).SpanStart);
            if (callers.Count == 0)
            {
                return;
            }

            var targetId = renderCache.Signature(targetMethod);
            if (string.IsNullOrWhiteSpace(targetId))
            {
                return;
            }

            var location = (position ?? operation.Syntax).GetLocation().GetLineSpan().StartLinePosition;
            var argumentList = arguments.Select(argument => renderCache.NormalizedFullyQualified(argument.Parameter?.Type ?? argument.Value.Type)).ToList();
            var targetLocations = targetMethod.Locations;
            var isInMetadata = targetLocations.Any(locationInfo => locationInfo.IsInMetadata);
            var isInSource = targetLocations.Any(locationInfo => locationInfo.IsInSource);

            foreach (var callerSymbol in callers)
            {
                var sourceId = renderCache.Signature(callerSymbol);
                if (string.IsNullOrWhiteSpace(sourceId) || sourceId == targetId)
                {
                    continue;
                }

                methodCalls.Add(new MethodCalls
                {
                    Path = relativePath,
                    FileName = fileName,
                    Assembly = renderCache.Display(targetMethod.ContainingAssembly),
                    Module = renderCache.Display(targetMethod.ContainingModule),
                    Namespace = renderCache.Display(targetMethod.ContainingNamespace),
                    ClassName = GetNamedContainingTypeName(targetMethod),
                    CalledMethod = targetMethod.MethodKind == MethodKind.Constructor ? targetMethod.ContainingType?.Name ?? targetMethod.Name
                        : IsNestedFunction(targetMethod) ? renderCache.MemberName(targetMethod) : renderCache.NormalizedErrorMessage(targetMethod),
                    LineNumber = location.Line + 1,
                    ColumnNumber = location.Character + 1,
                    Arguments = argumentList,
                    ArgumentExpressions = argumentExpressions,
                    CallType = callType,
                    SourceId = sourceId,
                    TargetId = targetId,
                    CallerMethod = renderCache.MemberName(callerSymbol),
                    CallerNamespace = callerSymbol.ContainingNamespace?.ToDisplayString() ?? string.Empty,
                    CallerClass = GetNamedContainingTypeName(callerSymbol),
                    IsInternal = (isInSource || SymbolEqualityComparer.Default.Equals(targetMethod.ContainingAssembly, model.Compilation.Assembly)) && !isInMetadata,
                    EvidenceKind = evidenceKind,
                    DispatchConfidence = dispatchConfidence,
                    Evidence =
                    [
                        new AnalysisEvidence
                        {
                            Kind = evidenceKind,
                            Source = "roslyn-source-inferred",
                            Description = fromInitializer ? $"{description} The caller is the constructor the compiler generates from the member initializer." : description,
                            Confidence = confidence,
                            FileName = fileName,
                            LineNumber = location.Line + 1,
                            ColumnNumber = location.Character + 1
                        }
                    ]
                });
            }
        }

        private bool ShouldInferDispatchCandidates(IMethodSymbol targetMethod)
        {
            if (targetMethod.IsStatic || targetMethod.MethodKind != MethodKind.Ordinary || targetMethod.ContainingType is null)
            {
                return false;
            }

            var containingType = targetMethod.ContainingType;
            var sourceOrApplicationType = containingType.Locations.Any(location => location.IsInSource) || SymbolEqualityComparer.Default.Equals(containingType.ContainingAssembly, model.Compilation.Assembly);
            return sourceOrApplicationType && (containingType.TypeKind == TypeKind.Interface || targetMethod.IsVirtual || targetMethod.IsAbstract || targetMethod.IsOverride);
        }

        private static IMethodSymbol? ResolveCallbackMethod(IOperation? operation)
        {
            while (operation is IConversionOperation conversion)
            {
                operation = conversion.Operand;
            }

            return operation switch
            {
                IDelegateCreationOperation delegateCreation => ResolveCallbackMethod(delegateCreation.Target),
                IMethodReferenceOperation methodReference => methodReference.Method,
                IAnonymousFunctionOperation anonymousFunction => anonymousFunction.Symbol,
                _ => null
            };
        }

    }

    /// <summary>
    /// Get list of files to inspect for the given path and file extensions
    /// </summary>
    /// <param name="path">Filesystem path to assembly/source file or directory containing assembly/source files</param>
    /// <param name="fileExtensions">File extensions to search for</param>
    /// <returns>List of files</returns>
    private static List<string> GetFilesToInspect(string path, params string[]? fileExtensions)
    {
        var filesToInspect = new List<string>();
        var fileAttributes = File.GetAttributes(path);
        if (fileExtensions is null || fileExtensions.Length == 0)
        {
            return filesToInspect; // Return empty list if no extensions provided
        }
        if (fileAttributes.HasFlag(FileAttributes.Directory))
        {
            var sourceExtensions = new HashSet<string>([Constants.CSharpSourceExtension, Constants.VBSourceExtension, Constants.FSharpSourceExtension], StringComparer.OrdinalIgnoreCase);
            // One walk for every requested extension: repeating the recursive enumeration per
            // extension multiplied both the I/O and the warnings a hostile tree produces. Results
            // are bucketed so the caller still sees them grouped by extension, in the requested
            // order, and only matching paths are held.
            var buckets = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var extension in fileExtensions)
            {
                buckets.TryAdd(extension, []);
            }
            // Best-effort discovery: unreadable or over-long subtrees are skipped with a
            // console warning; the inspection continues with the readable remainder.
            using var discoveryPhase = DebugLog.Enabled ? DebugLog.Phase($"discovery {string.Join("/", fileExtensions)}") : null;
            var skippedBuildOutput = 0;
            var excludedBefore = DebugLog.ExcludedTotals;
            var outsideRoot = SafeFileRead.OutsideRootMemoFor(path);
            foreach (var inputFile in SafeFileRead.EnumerateTreeFiles(path))
            {
                var extension = Path.GetExtension(inputFile);
                if (!buckets.TryGetValue(extension, out var bucket))
                {
                    continue;
                }
                // An assembly reached only through a link whose target is outside the tree is
                // tree content pointing at a machine location: its types would join the
                // compilation exactly like a package folder planted in the assets file, so it
                // is not the tree's build output. Source files keep following links.
                if (!sourceExtensions.Contains(extension) && outsideRoot.IsOutside(inputFile))
                {
                    skippedBuildOutput++;
                    continue;
                }
                // Source files follow the rule dataflows and crypto apply; assemblies are read
                // from bin/ and skipped only in obj/, node_modules/ or by a generated name.
                if (sourceExtensions.Contains(extension)
                        ? PathSegments.IsBuildOutputOrGeneratedSource(path, inputFile)
                        : PathSegments.HasDirectorySegmentBelowRoot(path, inputFile, "obj") ||
                          PathSegments.IsUnderNodeModules(path, inputFile) ||
                          inputFile.EndsWith($".g{extension}", StringComparison.OrdinalIgnoreCase))
                {
                    skippedBuildOutput++;
                    continue;
                }
                bucket.Add(inputFile);
            }
            if (DebugLog.Enabled)
            {
                var found = string.Join(", ", fileExtensions.Distinct(StringComparer.OrdinalIgnoreCase).Select(extension => $"{buckets[extension].Count} {extension}"));
                var excludedAfter = DebugLog.ExcludedTotals;
                DebugLog.Log($"discovered under '{path}': {found}; {skippedBuildOutput} skipped in obj/bin or generated; --exclude pruned {excludedAfter.Directories - excludedBefore.Directories} director(ies) and skipped {excludedAfter.Files - excludedBefore.Files} file(s)");
            }
            foreach (var extension in fileExtensions)
            {
                if (buckets.Remove(extension, out var bucket))
                {
                    filesToInspect.AddRange(bucket);
                }
            }
        }
        else
        {
            var extension = Path.GetExtension(path);
            // Check if the file extension matches any of the provided extensions
            if (fileExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            {
                filesToInspect.Add(path);    
            }
        }
        return filesToInspect;
    }

    [GeneratedRegex(@"^#:\s*package\s+([A-Za-z0-9_.\-]+)(?:@(\S+))?", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PackageDirectiveRegex();
}
