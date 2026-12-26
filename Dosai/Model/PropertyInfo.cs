namespace Depscan.Model;

public class PropertyInfo
{
    public string? Path { get; set; }
    public string? FileName { get; init; }
    public string? Assembly { get; set; }
    public string? Module { get; set; }
    public string? Namespace { get; init; }
    public string? ClassName { get; init; }
    public string? Attributes { get; set; }
    public string? Name { get; init; }
    public string? Type { get; init; }
    public int LineNumber { get; set; }
    public int ColumnNumber { get; set; }
    public List<CustomAttributeInfo>? CustomAttributes { get; set; }
    public bool HasGetter { get; set; }
    public bool HasSetter { get; set; }
    public List<string>? Implements { get; set; }
    public string? BaseType { get; set; }
    public List<string>? ImplementedInterfaces { get; set; }
    public int MetadataToken { get; set; }
    public string? TypeFullName { get; init; }
    public string? Purl { get; set; }
}