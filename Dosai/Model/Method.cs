
namespace Depscan.Model;

public class Method
{
    /// <summary>
    ///     The file a row read from an assembly was found under, kept for the readers that
    ///     match rows back to the inspected file (the IL call graph and its state machines)
    ///     and never serialized: <see cref="Path" /> carries the root-relative form the
    ///     output gives every other record (issue #155).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FullPath { get; init; }

    /// <summary>
    ///     The assembly itself named this row its CLI entry point (<c>Assembly.EntryPoint</c>,
    ///     issue #166): the entry method may be private, so the public-member inventory does not
    ///     hold it, and public members that merely share the name are not the entry point. Never
    ///     serialized, like <see cref="FullPath" />: the JSON keeps the row's own shape.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsAssemblyEntryPoint { get; set; }

    /// <summary>
    ///     How many type parameters the declaring type and the method have of their own, as an
    ///     assembly id spells them: <see cref="ClassName" /> and <see cref="Name" /> of a source
    ///     row spell neither, and <c>Result.Clear()</c> and <c>Result&lt;T&gt;.Clear()</c> are two
    ///     members. Null where the language's frontend does not read them. Never serialized.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public (int OfType, int OfMethod)? TypeParameterCounts { get; init; }

    public string? Path { get; init; }
    public string? FileName { get; init; }
    public string? Assembly {  get; init; }
    public string? Module { get; init; }
    public string? Namespace { get; init; }
    public string? ClassName { get; init; }
    public string? Attributes { get; set; }
    public string? Name { get; init; }
    public string? ReturnType { get; init; }
    public int LineNumber { get; init; }
    public int ColumnNumber { get; init; }
    public List<Parameter>? Parameters { get; init; }
    public List<CustomAttributeInfo>? CustomAttributes { get; set; }
    public string? BaseType { get; init; }
    public List<string>? ImplementedInterfaces { get; init; }
    public int MetadataToken { get; init; }
    public string? SourceSignature { get; init; }
    public string? AssemblySignature { get; init; }
    public string? Purl { get; set; }
    public MethodIdentity? Identity { get; set; }
    public List<AnalysisEvidence> Evidence { get; set; } = [];
    public bool IsGenericMethod { get; init; }
    public List<string>? GenericParameters { get; init; }
    public bool IsGenericMethodDefinition { get; set; }
}