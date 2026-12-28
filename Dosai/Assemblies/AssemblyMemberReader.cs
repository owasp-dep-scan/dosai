using System.Globalization;
using System.Reflection;
using Depscan.Infrastructure;
using Depscan.Model;

namespace Depscan.Assemblies;

/// <summary>
///     Reads the public members of one loaded assembly into an <see cref="AssemblyRead" />. Every
///     member is read on its own, so one whose signature names a type that cannot be resolved costs
///     that member only.
/// </summary>
internal sealed class AssemblyMemberReader(
    Assembly assembly,
    AssemblyRead read,
    string? scanRoot)
{
    private readonly string _filePath = read.FilePath;
    private readonly string _fileName = Path.GetFileName(read.FilePath);

    // The member kinds of types that could not be listed, counted from metadata in one pass.
    private readonly List<(int TypeToken, MemberTypes Kind)> _unlisted = [];

    private readonly AssemblyAttributeReader _attributes = new(assembly, read.FilePath);

    public void Read()
    {
        using var attributes = _attributes;
        var types = LoadTypes();
        foreach (var type in types)
        {
            ReadType(type);
        }

        if (_unlisted.Count > 0)
        {
            read.NoteUnlistedMembers(AssemblyImage.DeclaredPublicMembers(_filePath, _unlisted));
        }

        if (types.Length > 0 && (read.Complete || read.Methods.Count > 0))
        {
            read.Identity = assembly.FullName;
        }

        ReadEntryPoint();
        if (read.LostMembers > 0)
        {
            read.Warnings.Add(string.Create(CultureInfo.InvariantCulture,
                $"Warning: {read.LostMembers} member(s) of {_fileName} could not be read and are left out."));
        }
    }

    private Type[] LoadTypes()
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            read.Warnings.Add($"Warning: Could not load all types from {_fileName}. Some types will be skipped.");
            AddLoaderWarnings(ex);
            var loaded = ex.Types.Where(t => t is not null).Select(t => t!).ToArray();
            var tokens = loaded.Select(t => t.MetadataToken).ToHashSet();
            // Row 1 of the type table is <Module>, which GetTypes never lists.
            var declared = AssemblyImage.DeclaredPublicMembers(
                _filePath, token => !tokens.Contains(token) && token != 0x02000001);
            read.NoteLostTypes(ex.Types.Length - loaded.Length, declared, ex.LoaderExceptions);
            return loaded;
        }
    }

    private void AddLoaderWarnings(ReflectionTypeLoadException ex)
    {
        foreach (var errorMessage in ex.LoaderExceptions.Where(e => e is not null).Select(e => e!.Message).Distinct())
        {
            read.Warnings.Add($"  - {errorMessage}");
            if (errorMessage.Contains("The system cannot find the file specified", StringComparison.Ordinal))
            {
                read.Warnings.Add("    Suggestion: This error often means a .NET Shared Framework is missing. Ensure "
                                  + "the machine running this analysis has the necessary .NET SDKs and Runtimes "
                                  + "(e.g., ASP.NET Core Runtime) installed. Some projects might require Windows "
                                  + "for building.");
            }
        }
    }

    private void ReadType(Type type)
    {
        ReadMembers(type, MemberTypes.Method, type.GetMethods, MethodRowFor);
        ReadMembers(type, MemberTypes.Constructor, type.GetConstructors, ConstructorRowFor);
        ReadMembers(type, MemberTypes.Property, type.GetProperties,
            property => RowFor(property, "Property", property.Name, property.PropertyType.Name, []));
        ReadMembers(type, MemberTypes.Field, type.GetFields,
            field => RowFor(field, field.Attributes.ToString(), field.Name, field.FieldType.Name, []));
        ReadMembers(type, MemberTypes.Event, type.GetEvents,
            evt => RowFor(evt, evt.Attributes.ToString(), evt.Name, evt.EventHandlerType?.Name ?? string.Empty, []));
    }

    // A member is inventoried when the loaded assembly declared it, not when its assembly name
    // happens to match the file name (issue #155): a dll renamed after its build, or one whose name
    // differs only in case, gave no members under the name comparison. Inherited members declared
    // in another assembly still drop, which is what the comparison is for.
    private void ReadMembers<T>(Type type, MemberTypes kind, Func<T[]> list, Func<T, Method> row) where T : MemberInfo
    {
        T[] members;
        try
        {
            members = list();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log($"the {kind} members of {type.FullName}", e);
            _unlisted.Add((type.MetadataToken, kind));
            read.NoteLostKind(e);
            return;
        }

        foreach (var member in members)
        {
            try
            {
                if (ReferenceEquals(member.Module.Assembly, assembly))
                {
                    read.Methods.Add(row(member));
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Log($"a {kind} of {type.FullName}", e);
                read.NoteLostMember(e);
            }
        }
    }

    // The CLI entry point the assembly itself declares (issue #166): the entry method may be
    // private (a declared Main, or the compiler-generated <Main>$ of top-level statements), so the
    // public-member inventory does not hold it, and public members that merely share the name are
    // not the entry point. The marked row is the only member of this assembly the entry points
    // report, and its signature is the id the call graph reads the method by (known methods are
    // matched by token), so reachability runs from the real entry point. A member the inventory
    // already holds (a public Main) keeps its row and gains the mark instead of a second row.
    private void ReadEntryPoint()
    {
        try
        {
            if (assembly.EntryPoint is { } entryPoint)
            {
                var entryRow = read.Methods.FirstOrDefault(row => row.MetadataToken == entryPoint.MetadataToken);
                if (entryRow is null)
                {
                    entryRow = MethodRowFor(entryPoint);
                    read.Methods.Add(entryRow);
                }

                entryRow.IsAssemblyEntryPoint = true;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log("the entry point", e);
            read.NoteLostEntryPoint(e);
        }
    }

    private void Log(string what, Exception e)
    {
        if (DebugLog.Enabled)
        {
            DebugLog.Log($"{what} in '{_fileName}' could not be read: {e.GetType().Name}: {e.Message}");
        }
    }

    // One row of the public-member inventory, built the same way for every method, so the
    // entry-point row added for a private method carries the signature and parameters the
    // inventory gives a public one.
    private Method MethodRowFor(MethodInfo method)
    {
        var parameters = method.GetParameters().Select(p => p.ParameterType.FullName ?? p.ParameterType.Name).ToList();
        var returnType = method.ReturnType.FullName ?? method.ReturnType.Name;
        var className = method.DeclaringType?.Name ?? "UnknownType";
        var ns = method.DeclaringType?.Namespace ?? "";
        // A generic method's name carries its arity marker, as the source rendering does (issue
        // #164): reflection's Name spells none, so `Arity()`, `Arity<T>()` and `Arity<T, U>()` of
        // one class shared one assembly id and one call-graph node on an assembly-only scan.
        var methodName = method.IsGenericMethod
            ? string.Create(CultureInfo.InvariantCulture, $"{method.Name}`{method.GetGenericArguments().Length}")
            : method.Name;
        var signature = $"{ns}.{className}.{methodName}({string.Join(",", parameters)})";
        if (method.Name is not (".ctor" or ".cctor"))
        {
            signature += $":{returnType}";
        }

        var methodParameters = method.GetParameters().Select(p => new Parameter
        {
            Name = p.Name,
            Type = p.ParameterType.FullName ?? p.ParameterType.Name,
            TypeFullName = p.ParameterType.FullName ?? p.ParameterType.Name,
            IsGenericParameter = p.ParameterType.IsGenericParameter
        }).ToList();
        var genericParameters = method.IsGenericMethodDefinition
            ? method.GetGenericArguments().Select(t => t.Name).ToList()
            : [];

        return RowFor(method, method.Attributes.ToString(), method.Name, returnType, methodParameters,
            method.MetadataToken, signature, genericParameters, method.IsGenericMethod,
            method.IsGenericMethodDefinition);
    }

    private Method ConstructorRowFor(System.Reflection.ConstructorInfo ctor)
    {
        var parameters = ctor.GetParameters()
            .Select(p => new Parameter { Name = p.Name, Type = p.ParameterType.FullName })
            .ToList();
        return RowFor(ctor, ctor.Attributes.ToString(), ".ctor", "Void", parameters,
            ctor.MetadataToken, $"{ctor.DeclaringType?.Name}");
    }

    private Method RowFor(
        MemberInfo member, string attributes, string name, string returnType, List<Parameter> parameters,
        int metadataToken = 0, string? signature = null, List<string>? genericParameters = null,
        bool isGeneric = false, bool isGenericDefinition = false)
    {
        var type = member.DeclaringType;
        Exception? degradedBy = null;
        var baseType = Try(() => type?.BaseType?.Name, ref degradedBy);
        var interfaces = Try(() => type?.GetInterfaces().Select(i => i.Name).ToList(), ref degradedBy) ?? [];
        var (path, fullPath) = PathsOf();
        var customAttributes = AttributesOf(member, ref degradedBy);
        if (degradedBy is not null)
        {
            Log($"the attributes or base types of {type?.FullName}.{member.Name}", degradedBy);
            read.NoteDegraded(degradedBy);
        }

        return new Method
        {
            Path = path,
            FullPath = fullPath,
            FileName = _fileName,
            Module = type?.Module.ToString(),
            Namespace = type?.Namespace,
            ClassName = type?.Name ?? string.Empty,
            Attributes = attributes,
            Name = name,
            ReturnType = returnType,
            Parameters = parameters,
            CustomAttributes = customAttributes,
            BaseType = baseType,
            ImplementedInterfaces = interfaces,
            MetadataToken = metadataToken,
            AssemblySignature = signature,
            TypeParameterCounts = (
                (type?.GetGenericArguments().Length ?? 0) - (type?.DeclaringType?.GetGenericArguments().Length ?? 0),
                genericParameters?.Count ?? 0),
            IsGenericMethod = isGeneric,
            IsGenericMethodDefinition = isGenericDefinition,
            GenericParameters = genericParameters ?? []
        };
    }

    // A base type or an interface list that cannot be resolved leaves the row without that one.
    private static T? Try<T>(Func<T?> value, ref Exception? failure) where T : class
    {
        try
        {
            return value();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            failure = e;
            return null;
        }
    }

    private List<CustomAttributeInfo> AttributesOf(MemberInfo member, ref Exception? degradedBy)
    {
        Exception? failure = null;
        var listed = Dosai.ExtractCustomAttributes(member, new List<string>(), e => failure = e);
        if (failure is null)
        {
            return listed;
        }

        var (recovered, complete) = _attributes.Read(member);
        if (!complete)
        {
            degradedBy = failure;
        }

        return recovered;
    }

    // A row read from an assembly names the file the way every other record names a tree file:
    // relative to the scan root with forward slashes (issue #155). The full path travels beside it,
    // out of the JSON, for the readers that match rows back to the inspected file. A file outside
    // the root (none the enumeration produces) keeps the path it was found under.
    private (string Path, string FullPath) PathsOf() =>
        SourceDocumentPaths.UnderScanRoot(scanRoot, _filePath) is var (relative, fullPath)
            ? (relative ?? _filePath, fullPath)
            : (_filePath, _filePath);
}
