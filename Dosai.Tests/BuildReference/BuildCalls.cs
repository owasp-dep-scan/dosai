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
        var found = OperationRoots(model, tree)
            .SelectMany(Calls)
            .Where(call => call.Kind is not (CallKind.InsideNameOf or CallKind.RemovedByCompiler))
            .Concat(ImplicitBaseCalls(model, tree).Select(call => (Call: call, Kind: CallKind.Ordinary)));
        foreach (var (call, kind) in found)
        {
            var (at, method, added, generatedIn) = call;
            var origin = compilation.GetMetadataReference(method.ContainingAssembly) is PortableExecutableReference { FilePath: { } path }
                ? origins.GetValueOrDefault(Path.GetFullPath(path), "unknown")
                : "source";
            // Of the calls the compiler adds, dosai lists those into source and packages, and the base constructors.
            if (added is Added.Member or Added.Copy && origin.StartsWith("framework:", StringComparison.Ordinal))
            {
                continue;
            }

            yield return new BuildCall
            {
                Site = Site(file, at.GetLocation()!, method),
                IsInExpressionTree = kind == CallKind.InsideExpressionTree,
                IsCompilerAdded = added != Added.No,
                StatementSite = at.AsNode() is ConstructorInitializerSyntax initializer ? Site(file, initializer.ThisOrBaseKeyword.GetLocation(), method) : null,
                GeneratedIn = generatedIn,
                // A `with` expression calls the copy constructor through the clone method.
                ClonedType = added == Added.Copy ? method.ContainingType.Name : null,
                InterfaceType = ImplementedInterface(method),
                AssemblyName = method.ContainingAssembly.Identity.Name,
                LeastOverriddenType = LeastOverriddenType(method),
                Origin = origin,
            };
        }
    }

    private static CallSite Site(string file, Location at, IMethodSymbol method)
    {
        var start = at.GetLineSpan().StartLinePosition;
        return new CallSite
        {
            Path = file,
            Line = start.Line + 1,
            Column = start.Character + 1,
            Target = Signature(method),
        };
    }

    private enum Added
    {
        No,
        Member,
        Copy,
        BaseConstructor,
    }

    private readonly record struct Found(SyntaxNodeOrToken At, IMethodSymbol Method, Added Added, string? GeneratedIn = null);

    private static string? ImplementedInterface(IMethodSymbol method)
    {
        return method.ContainingType.AllInterfaces
            .SelectMany(contract => contract.GetMembers().OfType<IMethodSymbol>())
            .Where(member => SymbolEqualityComparer.Default.Equals(method.ContainingType.FindImplementationForInterfaceMember(member), method))
            .Select(member => member.ContainingType.Name)
            .FirstOrDefault();
    }

    private static IEnumerable<Found> ImplicitBaseCalls(SemanticModel model, SyntaxTree tree)
    {
        foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(declaration) is not { TypeKind: TypeKind.Class } type
                || type.BaseType is not { } parent
                || parent.SpecialType == SpecialType.System_Object)
            {
                continue;
            }

            var isFirst = type.DeclaringSyntaxReferences[0].GetSyntax() == declaration;
            foreach (var constructor in type.InstanceConstructors)
            {
                SyntaxToken name;
                var syntax = constructor.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
                var copies = type.IsRecord && constructor.Parameters is [{ Type: var copied }] && SymbolEqualityComparer.Default.Equals(copied, type);
                if (constructor.IsImplicitlyDeclared)
                {
                    if (!isFirst)
                    {
                        continue;
                    }

                    name = declaration.Identifier;
                }
                // A written constructor with no initializer has the call in its operation tree.
                else if (syntax == declaration && declaration.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().Any() != true)
                {
                    name = declaration.Identifier;
                }
                else
                {
                    continue;
                }

                var target = constructor.IsImplicitlyDeclared && copies
                    ? parent.InstanceConstructors.FirstOrDefault(candidate => candidate.Parameters is [{ Type: var copied }] && SymbolEqualityComparer.Default.Equals(copied, parent))
                    : parent.InstanceConstructors
                        .Where(candidate => candidate.DeclaredAccessibility != Accessibility.Private && candidate.Parameters.All(parameter => parameter.IsOptional || parameter.IsParams))
                        .OrderBy(candidate => candidate.Parameters.Length)
                        .FirstOrDefault();
                if (target is not null)
                {
                    yield return new Found(name, target, Added.BaseConstructor, constructor.IsImplicitlyDeclared ? type.Name : null);
                }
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

    private static IEnumerable<(Found Call, CallKind Kind)> Calls(IOperation root)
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
                yield return (new Found(operation.Syntax, method, Added.No), kind);
            }

            foreach (var call in CompilerAddedCalls(operation))
            {
                yield return (call, kind);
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
            // The base() the compiler adds to a written constructor of a class deriving from object.
            IInvocationOperation { IsImplicit: true, TargetMethod: { MethodKind: MethodKind.Constructor, ContainingType.SpecialType: SpecialType.System_Object } } => [],
            IInvocationOperation invocation => [invocation.TargetMethod],
            // `new S()` of a struct with no such constructor only zeroes it.
            IObjectCreationOperation { Constructor: { IsImplicitlyDeclared: true, Parameters.Length: 0, ContainingType.IsValueType: true } } => [],
            IObjectCreationOperation { Constructor: { } constructor } => [constructor],
            IPropertyReferenceOperation property => Accessors(property, property.Property),
            _ => [],
        };
    }

    private static IEnumerable<IMethodSymbol> Accessors(IOperation operation, IPropertySymbol property)
    {
        var current = (IOperation)operation;
        var parent = operation.Parent;
        while (parent is IConversionOperation or IParenthesizedOperation)
        {
            current = parent;
            parent = parent.Parent;
        }

        var getter = property.GetMethod;
        var setter = property.SetMethod;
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

    private static IEnumerable<Found> CompilerAddedCalls(IOperation operation)
    {
        var model = operation.SemanticModel!;
        var at = operation.Syntax;
        var members = new List<(SyntaxNode At, IMethodSymbol? Method)>();
        switch (operation)
        {
            case IUsingOperation statement:
                Disposals(model, statement.Resources, statement.IsAsynchronous, members);
                break;
            case IUsingDeclarationOperation declaration:
                Disposals(model, declaration.DeclarationGroup, declaration.IsAsynchronous, members);
                break;
            case IForEachLoopOperation loop when loop.Syntax is CommonForEachStatementSyntax statement:
            {
                var info = model.GetForEachStatementInfo(statement);
                var collection = statement.Expression;
                var dispose = info.DisposeMethod;
                if (dispose is { ContainingType.TypeKind: TypeKind.Interface } && info.GetEnumeratorMethod?.ReturnType is INamedTypeSymbol { TypeKind: not TypeKind.Interface } enumerator)
                {
                    dispose = enumerator.FindImplementationForInterfaceMember(dispose) as IMethodSymbol ?? dispose;
                }

                members.Add((collection, info.GetEnumeratorMethod));
                members.Add((collection, info.MoveNextMethod));
                members.Add((collection, info.CurrentProperty?.GetMethod));
                members.Add((collection, dispose));
                if (statement is ForEachVariableStatementSyntax deconstructing)
                {
                    Deconstructions(model.GetDeconstructionInfo(deconstructing), deconstructing.Variable, members);
                }

                break;
            }
            case IAwaitOperation when at is AwaitExpressionSyntax awaited:
            {
                var info = model.GetAwaitExpressionInfo(awaited);
                members.Add((at, info.GetAwaiterMethod));
                members.Add((at, info.IsCompletedProperty?.GetMethod));
                members.Add((at, info.GetResultMethod));
                break;
            }
            case IDeconstructionAssignmentOperation when at is AssignmentExpressionSyntax assignment:
                Deconstructions(model.GetDeconstructionInfo(assignment), at, members);
                break;
            case IRecursivePatternOperation pattern:
                members.Add((at, pattern.DeconstructSymbol as IMethodSymbol));
                break;
            case IListPatternOperation list:
                members.Add((at, (list.LengthSymbol as IPropertySymbol)?.GetMethod));
                if (list.Patterns.Any(element => element is not (IDiscardPatternOperation or ISlicePatternOperation)))
                {
                    members.Add((at, (list.IndexerSymbol as IPropertySymbol)?.GetMethod));
                }

                break;
            case ISlicePatternOperation { Pattern: not (null or IDiscardPatternOperation) } slice:
                members.Add((at, slice.SliceSymbol as IMethodSymbol ?? (slice.SliceSymbol as IPropertySymbol)?.GetMethod));
                break;
            case IImplicitIndexerReferenceOperation indexer:
                members.Add((at, (indexer.LengthSymbol as IPropertySymbol)?.GetMethod));
                if (indexer.IndexerSymbol is IPropertySymbol property)
                {
                    members.AddRange(Accessors(indexer, property).Select(accessor => (at, (IMethodSymbol?)accessor)));
                }
                else
                {
                    members.Add((at, indexer.IndexerSymbol as IMethodSymbol));
                }

                break;
            case ICollectionExpressionOperation { ConstructMethod: { } construct } collection:
                members.Add((at, construct));
                if (construct.MethodKind == MethodKind.Constructor && collection.Elements.Length > 0)
                {
                    members.Add((at, collection.Type!.GetMembers("Add").OfType<IMethodSymbol>().SingleOrDefault(add => add.Parameters.Length == 1)));
                }

                break;
            case IVariableDeclaratorOperation when at is VariableDeclaratorSyntax { Initializer.Value: { } value, Parent.Parent: FixedStatementSyntax }:
                members.Add((value, model.GetTypeInfo(value).Type?.GetMembers("GetPinnableReference").OfType<IMethodSymbol>().FirstOrDefault()));
                break;
            case IConversionOperation conversion:
                members.Add((at, conversion.OperatorMethod));
                break;
            case IUnaryOperation unary:
                members.Add((at, unary.OperatorMethod));
                break;
            case IIncrementOrDecrementOperation step:
                members.Add((at, step.OperatorMethod));
                break;
            case ICompoundAssignmentOperation compound:
                members.Add((at, compound.OperatorMethod));
                break;
            case IBinaryOperation { OperatorMethod: { } method } binary:
                members.Add((at, method));
                var test = binary.OperatorKind switch
                {
                    BinaryOperatorKind.ConditionalAnd => "op_False",
                    BinaryOperatorKind.ConditionalOr => "op_True",
                    _ => null,
                };
                if (test is not null)
                {
                    members.Add((at, method.ContainingType.GetMembers(test).OfType<IMethodSymbol>().FirstOrDefault()));
                }

                break;
        }

        foreach (var (position, method) in members)
        {
            if (method is not null)
            {
                yield return new Found(position, method.GetConstructedReducedFrom() ?? method, Added.Member);
            }
        }

        if (operation is IWithOperation { Type: INamedTypeSymbol { IsRecord: true, IsReferenceType: true } record })
        {
            var copy = record.InstanceConstructors.First(constructor => constructor.Parameters is [{ Type: var copied }] && SymbolEqualityComparer.Default.Equals(copied, record));
            yield return new Found(at, copy, Added.Copy);
        }
    }

    private static void Disposals(SemanticModel model, IOperation resources, bool isAsynchronous, List<(SyntaxNode, IMethodSymbol?)> members)
    {
        var declared = resources is IVariableDeclarationGroupOperation group
            ? group.Declarations.SelectMany(declaration => declaration.Declarators).Select(declarator => (declarator.Syntax, Type: (ITypeSymbol?)declarator.Symbol.Type))
            : [(resources.Syntax, resources.Type)];
        var contract = model.Compilation.GetTypeByMetadataName(isAsynchronous ? "System.IAsyncDisposable" : "System.IDisposable")!;
        var required = (IMethodSymbol)contract.GetMembers().Single();
        foreach (var (at, type) in declared)
        {
            var pattern = isAsynchronous || type!.IsRefLikeType
                ? type!.GetMembers(required.Name).OfType<IMethodSymbol>().FirstOrDefault(method => method.Parameters.Length == 0 && method.DeclaredAccessibility == Accessibility.Public)
                : null;
            members.Add((at, pattern ?? type!.FindImplementationForInterfaceMember(required) as IMethodSymbol));
        }
    }

    private static void Deconstructions(DeconstructionInfo info, SyntaxNode at, List<(SyntaxNode, IMethodSymbol?)> members)
    {
        members.Add((at, info.Method));
        foreach (var nested in info.Nested.IsDefault ? [] : info.Nested)
        {
            Deconstructions(nested, at, members);
        }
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
        var parameters = string.Join(",", definition.Parameters.Select(parameter => Display(parameter.Type) + (parameter.RefKind == RefKind.None ? "" : "&")));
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
