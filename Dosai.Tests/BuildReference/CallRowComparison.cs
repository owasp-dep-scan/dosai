using System.Text.RegularExpressions;
using Depscan.Model;

namespace Dosai.Tests.BuildReference;

internal static partial class CallRowComparison
{
    private static readonly AnalysisEvidenceKind[] CallRowKinds =
    [
        AnalysisEvidenceKind.SourceRoslynDirect,
        AnalysisEvidenceKind.SourceCandidate,
        AnalysisEvidenceKind.SourceUnresolved,
    ];

    private static readonly Dictionary<string, string> KeywordTypeNames = new(StringComparer.Ordinal)
    {
        ["bool"] = "Boolean",
        ["byte"] = "Byte",
        ["char"] = "Char",
        ["decimal"] = "Decimal",
        ["double"] = "Double",
        ["float"] = "Single",
        ["int"] = "Int32",
        ["long"] = "Int64",
        ["nint"] = "IntPtr",
        ["nuint"] = "UIntPtr",
        ["object"] = "Object",
        ["sbyte"] = "SByte",
        ["short"] = "Int16",
        ["string"] = "String",
        ["uint"] = "UInt32",
        ["ulong"] = "UInt64",
        ["ushort"] = "UInt16",
    };

    public static CallRowComparisonResult Compare(
        IReadOnlyList<BuildCall> buildCalls
        , IReadOnlyCollection<string> comparedFiles
        , IEnumerable<MethodCalls> methodCalls
        , IReadOnlyList<IlCall> ilCalls
    )
    {
        var unmatchedRows = methodCalls
            .Where(row => CallRowKinds.Contains(row.EvidenceKind) && comparedFiles.Contains(RowPath(row)))
            .GroupBy(RowSite)
            .ToDictionary(group => group.Key, group => group.OrderBy(row => Array.IndexOf(CallRowKinds, row.EvidenceKind)).ToList());
        var rightCalls = new List<string>();
        var wrongCalls = new List<string>();
        foreach (var call in buildCalls)
        {
            var row = Take(unmatchedRows, call.Site);
            if (call.IsInExpressionTree)
            {
                continue;
            }

            var problem = row is null ? "no row" : BindingProblem(call, row);
            if (problem is null)
            {
                rightCalls.Add($"{call.Site} {row!.EvidenceKind}");
            }
            else
            {
                wrongCalls.Add($"{call.Site}: {problem}");
            }
        }

        var rowsNotInTheBuild = unmatchedRows
            .SelectMany(entry => entry.Value.Select(row => $"{entry.Key} {row.EvidenceKind}, {IlEvidence(entry.Key, ilCalls)}"))
            .ToList();
        var buildCallsWithoutIl = buildCalls
            .Where(call => !call.IsInExpressionTree && !HasIlCall(call, ilCalls))
            .Select(call => call.Site.ToString())
            .ToList();
        return new CallRowComparisonResult
        {
            RightCalls = Sorted(rightCalls),
            WrongCalls = Sorted(wrongCalls),
            RowsNotInTheBuild = Sorted(rowsNotInTheBuild),
            BuildCallsWithoutIl = Sorted(buildCallsWithoutIl),
        };
    }

    private static MethodCalls? Take(Dictionary<CallSite, List<MethodCalls>> rows, CallSite site)
    {
        if (!rows.TryGetValue(site, out var candidates))
        {
            return null;
        }

        var row = candidates[0];
        candidates.RemoveAt(0);
        if (candidates.Count == 0)
        {
            rows.Remove(site);
        }

        return row;
    }

    private static string? BindingProblem(BuildCall call, MethodCalls row)
    {
        if (call.Origin == "source" || call.Origin.StartsWith("project:", StringComparison.Ordinal))
        {
            return null;
        }

        var rowAssembly = (row.Assembly ?? "").Split(',')[0];
        var onDosaiRuntime = call.Origin.StartsWith($"framework:Microsoft.NETCore.App@{Environment.Version.Major}.", StringComparison.Ordinal)
            && rowAssembly.StartsWith("System.Private.", StringComparison.Ordinal);
        if (rowAssembly != call.AssemblyName && !onDosaiRuntime)
        {
            return $"bound to {(rowAssembly.Length == 0 ? "no assembly" : rowAssembly)}, the build binds {call.AssemblyName}";
        }

        if (!call.Origin.StartsWith("nuget:", StringComparison.Ordinal))
        {
            return null;
        }

        var expectedPurl = "pkg:nuget/" + call.Origin["nuget:".Length..];
        return string.Equals(row.Purl, expectedPurl, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"purl {row.Purl ?? "none"}, the build resolves {expectedPurl}";
    }

    private static string IlEvidence(CallSite site, IReadOnlyList<IlCall> ilCalls)
    {
        return HasIlCall(site, ilCalls, null)
            ? "its statement has an IL call of that name and parameter count"
            : "its statement has no IL call of that name and parameter count";
    }

    private static bool HasIlCall(BuildCall call, IReadOnlyList<IlCall> ilCalls)
    {
        if (HasIlCall(call.StatementSite ?? call.Site, ilCalls, call.LeastOverriddenType))
        {
            return true;
        }

        if (!call.IsCompilerAdded)
        {
            return false;
        }

        var (type, name, parameters) = Loose(call.Site.Target);
        if (call.ClonedType is not null)
        {
            (type, name, parameters) = (call.ClonedType, "<Clone>$", 0);
        }

        return ilCalls.Any(made => (call.GeneratedIn is null ? made.BodyHolds(call.Site) : made.Caller == (call.GeneratedIn, ".ctor"))
            && made.MethodName == name
            && made.ParameterCount == parameters
            && (made.TypeName == type || made.TypeName == call.LeastOverriddenType || made.TypeName == call.InterfaceType));
    }

    private static bool HasIlCall(CallSite site, IReadOnlyList<IlCall> ilCalls, string? leastOverriddenType)
    {
        var holding = ilCalls.Where(call => call.Holds(site)).ToList();
        if (holding.Count == 0)
        {
            return false;
        }

        var innermost = holding
            .OrderByDescending(call => (call.StartLine, call.StartColumn))
            .ThenBy(call => (call.EndLine, call.EndColumn))
            .First();
        var (type, name, parameters) = Loose(site.Target);
        return holding.Any(call => call.StartLine == innermost.StartLine
            && call.StartColumn == innermost.StartColumn
            && call.EndLine == innermost.EndLine
            && call.EndColumn == innermost.EndColumn
            && call.MethodName == name
            && call.ParameterCount == parameters
            && (call.TypeName == type || call.TypeName == leastOverriddenType || call.TypeName == "Object"));
    }

    private static (string Type, string Name, int Parameters) Loose(string target)
    {
        var head = target[..target.IndexOf('(', StringComparison.Ordinal)];
        var parameters = target[(head.Length + 1)..target.LastIndexOf(')')];
        var (typePart, name) = head.EndsWith("..ctor", StringComparison.Ordinal)
            ? (head[..^"..ctor".Length], ".ctor")
            : (head[..head.LastIndexOf('.')], head[(head.LastIndexOf('.') + 1)..]);
        var simple = WithoutGenericArguments(typePart).Split('.')[^1];
        return (KeywordTypeNames.GetValueOrDefault(simple, simple), name, ParameterCount(parameters));
    }

    private static string WithoutGenericArguments(string text)
    {
        string previous;
        do
        {
            previous = text;
            text = GenericArguments().Replace(text, "");
        }
        while (previous != text);
        return text;
    }

    private static int ParameterCount(string parameters)
    {
        if (string.IsNullOrWhiteSpace(parameters))
        {
            return 0;
        }

        var depth = 0;
        var count = 1;
        foreach (var character in parameters)
        {
            depth += character switch
            {
                '<' or '[' or '(' => 1,
                '>' or ']' or ')' => -1,
                _ => 0,
            };
            if (character == ',' && depth == 0)
            {
                count++;
            }
        }

        return count;
    }

    private static string RowPath(MethodCalls row)
    {
        return (row.Path ?? "").Replace('\\', '/');
    }

    private static CallSite RowSite(MethodCalls row)
    {
        var target = ReturnType().Replace(row.TargetId ?? "", ")");
        return new CallSite
        {
            Path = RowPath(row),
            Line = row.LineNumber,
            Column = row.ColumnNumber,
            Target = string.Concat(target.Where(character => !char.IsWhiteSpace(character))),
        };
    }

    private static IReadOnlyList<string> Sorted(List<string> entries)
    {
        entries.Sort(StringComparer.Ordinal);
        return entries;
    }

    [GeneratedRegex(@"\):.*$")]
    private static partial Regex ReturnType();

    [GeneratedRegex("<[^<>]*>")]
    private static partial Regex GenericArguments();
}
