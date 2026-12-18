using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Dosai.Tests.BuildReference;

internal sealed class BuildReferenceBaseline
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public required IReadOnlyList<string> RightCalls { get; init; }

    public required IReadOnlyList<string> RowsNotInTheBuild { get; init; }

    public static BuildReferenceBaseline? Load(string caseName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "BuildReference", "Baselines", caseName + ".json");
        return File.Exists(path) ? JsonSerializer.Deserialize<BuildReferenceBaseline>(File.ReadAllText(path)) : null;
    }

    public static void Save(string caseName, CallRowComparisonResult result)
    {
        var baseline = new BuildReferenceBaseline
        {
            RightCalls = result.RightCalls,
            RowsNotInTheBuild = result.RowsNotInTheBuild,
        };
        var path = Path.Combine(SourceDirectory(), "Baselines", caseName + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(baseline, WriteOptions) + "\n");
    }

    private static string SourceDirectory([CallerFilePath] string file = "")
    {
        return Path.GetDirectoryName(file)!;
    }
}
