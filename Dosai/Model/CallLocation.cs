namespace Depscan.Model;

public class CallLocation
{
    public string? FileName { get; set; }
    public int LineNumber { get; set; }
    public int ColumnNumber { get; set; }
}