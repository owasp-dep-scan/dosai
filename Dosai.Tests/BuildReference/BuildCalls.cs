using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Xunit;

namespace Dosai.Tests.BuildReference;

internal static class BuildCalls
{
    public static IReadOnlyList<BuildCall> List(MsBuildProject project, string scanRoot)
    {
        var parseOptions = ParseOptions(project);
        var trees = project.CompileItems
            .Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), parseOptions, path))
            .ToList();
        var origins = project.References
            .GroupBy(reference => reference.Path, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Origin, StringComparer.Ordinal);
        var compilation = WithGeneratedSources(
            CSharpCompilation.Create(
                "BuildReference"
                , trees
                , project.References.Select(Reference)
                , CompilationOptions(project)
            )
            , project.Analyzers
            , parseOptions
        );
        var errors = compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Take(5)
            .ToList();
        Assert.True(
            errors.Count == 0
            , $"The build's inputs for {project.ProjectDirectory} do not compile, so they are no reference for dosai:{Environment.NewLine}{string.Join(Environment.NewLine, errors)}"
        );

        var ownFiles = project.OwnSourceFiles().ToHashSet(StringComparer.Ordinal);
        return trees
            .Where(tree => ownFiles.Contains(tree.FilePath))
            .SelectMany(tree => Calls(compilation, tree, origins, scanRoot))
            .ToList();
    }

    private static IEnumerable<BuildCall> Calls(
        Compilation compilation
        , SyntaxTree tree
        , IReadOnlyDictionary<string, string> origins
        , string scanRoot
    )
    {
        var model = compilation.GetSemanticModel(tree);
        var file = Path.GetRelativePath(scanRoot, tree.FilePath).Replace('\\', '/');
        foreach (var root in OperationRoots(model, tree))
        {
            foreach (var (operation, method, kind) in Calls(root))
            {
                if (kind is CallKind.InsideNameOf or CallKind.RemovedByCompiler)
                {
                    continue;
                }

                var start = operation.Syntax.GetLocation().GetLineSpan().StartLinePosition;
                yield return new BuildCall
                {
                    Site = new CallSite
                    {
                        Path = file,
                        Line = start.Line + 1,
                        Column = start.Character + 1,
                        Target = Signature(method),
                    },
                    IsInExpressionTree = kind == CallKind.InsideExpressionTree,
                    AssemblyName = method.ContainingAssembly.Identity.Name,
                    LeastOverriddenType = LeastOverriddenType(method),
                    Origin = compilation.GetMetadataReference(method.ContainingAssembly) is PortableExecutableReference { FilePath: { } path }
                        ? origins.GetValueOrDefault(Path.GetFullPath(path), "unknown")
                        : "source",
                };
            }
        }
    }

    private enum CallKind
    {
        Ordinary,
        InsideExpressionTree,
        InsideNameOf,
        RemovedByCompiler,
    }

    private static CSharpCompilationOptions CompilationOptions(MsBuildProject project)
    {
        return new CSharpCompilationOptions(
            project.OutputType.Equals("Exe", StringComparison.OrdinalIgnoreCase) ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary
            , nullableContextOptions: project.Nullable switch
            {
                "enable" => NullableContextOptions.Enable,
                "warnings" => NullableContextOptions.Warnings,
                "annotations" => NullableContextOptions.Annotations,
                _ => NullableContextOptions.Disable,
            }
            , allowUnsafe: true
        );
    }

    private static CSharpParseOptions ParseOptions(MsBuildProject project)
    {
        var defines = project.DefineConstants.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var version = LanguageVersionFacts.TryParse(project.LangVersion, out var parsed) ? parsed : LanguageVersion.Latest;
        return new CSharpParseOptions(
            version
            , preprocessorSymbols: defines
        );
    }

    private static MetadataReference Reference(MsBuildReference reference)
    {
        var metadata = MetadataReference.CreateFromFile(reference.Path);
        return reference.Aliases.Count == 0 ? metadata : metadata.WithAliases(reference.Aliases);
    }

    private static CSharpCompilation WithGeneratedSources(
        CSharpCompilation compilation
        , IReadOnlyList<string> analyzers
        , CSharpParseOptions parseOptions
    )
    {
        var loader = new AnalyzerLoader();
        var generators = analyzers
            .Select(path => new AnalyzerFileReference(
                path
                , loader
            ))
            .SelectMany(reference => reference.GetGeneratorsForAllLanguages())
            .ToList();
        CSharpGeneratorDriver
            .Create(generators, parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var updated, out _);
        return (CSharpCompilation)updated;
    }

    private static IEnumerable<IOperation> OperationRoots(SemanticModel model, SyntaxTree tree)
    {
        return tree.GetRoot()
            .DescendantNodesAndSelf()
            .Select(node => model.GetOperation(node))
            .OfType<IOperation>()
            .Where(operation => operation.Parent is null && operation.Kind != OperationKind.Attribute);
    }

    private static IEnumerable<(IOperation Operation, IMethodSymbol Method, CallKind Kind)> Calls(IOperation root)
    {
        var pending = new Stack<(IOperation Operation, CallKind Kind)>();
        pending.Push((root, CallKind.Ordinary));
        while (pending.Count > 0)
        {
            var (operation, inherited) = pending.Pop();
            var kind = operation switch
            {
                INameOfOperation => CallKind.InsideNameOf,
                IInvocationOperation invocation when inherited == CallKind.Ordinary && IsRemovedByCompiler(invocation) => CallKind.RemovedByCompiler,
                IAnonymousFunctionOperation lambda when inherited == CallKind.Ordinary && IsExpressionTree(lambda) => CallKind.InsideExpressionTree,
                _ => inherited,
            };
            foreach (var method in Targets(operation))
            {
                yield return (operation, method, kind);
            }

            foreach (var child in operation.ChildOperations.Reverse())
            {
                pending.Push((child, kind));
            }
        }
    }

    private static bool IsRemovedByCompiler(IInvocationOperation invocation)
    {
        var method = invocation.TargetMethod.OriginalDefinition;
        if (method.IsPartialDefinition && method.PartialImplementationPart is null)
        {
            return true;
        }

        var conditions = ConditionalSymbols(method).ToList();
        return conditions.Count > 0 && !conditions.Any(DefinedSymbols(invocation.Syntax.SyntaxTree).Contains);
    }

    private static HashSet<string> DefinedSymbols(SyntaxTree tree)
    {
        var defined = tree.Options.PreprocessorSymbolNames.ToHashSet(StringComparer.Ordinal);
        var root = (CSharpSyntaxNode)tree.GetRoot();
        for (var directive = root.GetFirstDirective(); directive is not null; directive = directive.GetNextDirective())
        {
            switch (directive)
            {
                case DefineDirectiveTriviaSyntax define:
                    defined.Add(define.Name.ValueText);
                    break;
                case UndefDirectiveTriviaSyntax undefine:
                    defined.Remove(undefine.Name.ValueText);
                    break;
            }
        }

        return defined;
    }

    private static IEnumerable<string> ConditionalSymbols(IMethodSymbol method)
    {
        for (var current = method; current is not null; current = current.OverriddenMethod)
        {
            foreach (var attribute in current.GetAttributes())
            {
                if (attribute.AttributeClass?.ToDisplayString() == "System.Diagnostics.ConditionalAttribute"
                    && attribute.ConstructorArguments is [{ Value: string symbol }])
                {
                    yield return symbol;
                }
            }
        }
    }

    private static bool IsExpressionTree(IAnonymousFunctionOperation lambda)
    {
        var converted = lambda.SemanticModel?.GetTypeInfo(lambda.Syntax).ConvertedType;
        for (var type = converted; type is not null; type = type.BaseType)
        {
            if (type.OriginalDefinition.ToDisplayString() == "System.Linq.Expressions.Expression")
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<IMethodSymbol> Targets(IOperation operation)
    {
        return operation switch
        {
            IInvocationOperation invocation => [invocation.TargetMethod],
            IObjectCreationOperation { Constructor: { } constructor } => [constructor],
            IPropertyReferenceOperation property => Accessors(property),
            _ => [],
        };
    }

    private static IEnumerable<IMethodSymbol> Accessors(IPropertyReferenceOperation operation)
    {
        var current = (IOperation)operation;
        var parent = operation.Parent;
        while (parent is IConversionOperation or IParenthesizedOperation)
        {
            current = parent;
            parent = parent.Parent;
        }

        var getter = operation.Property.GetMethod;
        var setter = operation.Property.SetMethod;
        IMethodSymbol?[] accessors = parent switch
        {
            ISimpleAssignmentOperation assignment when ReferenceEquals(assignment.Target, current) => [setter],
            ICompoundAssignmentOperation compound when ReferenceEquals(compound.Target, current) => [getter, setter],
            ICoalesceAssignmentOperation coalesce when ReferenceEquals(coalesce.Target, current) => [getter, setter],
            IIncrementOrDecrementOperation => [getter, setter],
            ITupleOperation tuple when IsDeconstructionTarget(tuple) => [setter],
            _ => [getter],
        };
        return accessors.OfType<IMethodSymbol>();
    }

    private static bool IsDeconstructionTarget(ITupleOperation tuple)
    {
        var outermost = (IOperation)tuple;
        while (outermost.Parent is ITupleOperation or IConversionOperation)
        {
            outermost = outermost.Parent;
        }

        return outermost.Parent is IDeconstructionAssignmentOperation assignment
            && ReferenceEquals(assignment.Target, outermost);
    }

    private static string LeastOverriddenType(IMethodSymbol method)
    {
        var least = method;
        while (least.OverriddenMethod is { } overridden)
        {
            least = overridden;
        }

        return least.ContainingType.Name;
    }

    private static string Signature(IMethodSymbol method)
    {
        var definition = (method.ReducedFrom ?? method).OriginalDefinition;
        var name = definition.MethodKind switch
        {
            MethodKind.Constructor => ".ctor",
            MethodKind.LocalFunction => $"<{definition.ContainingSymbol.Name}>{definition.Name}",
            _ => definition.MetadataName.Split('`')[0],
        };
        var parameters = string.Join(",", definition.Parameters.Select(parameter => Display(parameter.Type)));
        return $"{Display(definition.ContainingType)}.{name}({parameters})";
    }

    private static string Display(ITypeSymbol type)
    {
        var text = type
            .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            .Replace("global::", "", StringComparison.Ordinal);
        return string.Concat(text.Where(character => !char.IsWhiteSpace(character)));
    }

    private sealed class AnalyzerLoader : IAnalyzerAssemblyLoader
    {
        public void AddDependencyLocation(string fullPath)
        {
        }

        public Assembly LoadFromPath(string fullPath)
        {
            return Assembly.LoadFrom(fullPath);
        }
    }
}
