using Xunit;
using Xunit.Abstractions;

namespace Dosai.Tests.BuildReference;

public sealed class BuildReferenceTests
{
    private const string UpdateVariable = "DOSAI_UPDATE_BUILD_REFERENCE_BASELINES";

    private readonly ITestOutputHelper output;

    public BuildReferenceTests(ITestOutputHelper output)
    {
        this.output = output;
    }

    [Theory]
    [InlineData("alias-through-library", "App/App.csproj")]
    [InlineData("probe-net48", "Probe/Probe.csproj")]
    [InlineData("probe-netstandard2.0", "Probe/Probe.csproj")]
    [InlineData("call-shapes", "App/App.csproj")]
    [InlineData("generic-parameter-overloads", "App/App.csproj")]
    [InlineData("implicit-calls", "App/App.csproj")]
    public void MethodCalls_KeepEveryBaselineCallTheBuildBindsAndAddNoRowWithoutOne(string caseName, string projectFile)
    {
        using var tree = new CaseTree(
            caseName
        );
        var project = MsBuildProject.Build(Path.Combine(tree.Path, projectFile));
        var buildCalls = BuildCalls.List(project, tree.Path);
        var ilCalls = IlCalls.Read(project.TargetPath, tree.Path);
        var slice = Depscan.Dosai.GetMethodsSlice(tree.Path);

        var comparedFiles = project.OwnSourceFiles()
            .Select(file => Path.GetRelativePath(tree.Path, file).Replace('\\', '/'))
            .ToHashSet(StringComparer.Ordinal);

        var result = CallRowComparison.Compare(buildCalls, comparedFiles, slice.MethodCalls ?? [], ilCalls);

        Assert.True(
            result.BuildCallsWithoutIl.Count == 0
            , "The reference lists calls the built assembly does not make in that statement, so the reference is wrong, not dosai:"
            + Lines(result.BuildCallsWithoutIl)
        );
        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            BuildReferenceBaseline.Save(caseName, result);
            return;
        }

        var baseline = BuildReferenceBaseline.Load(caseName);
        Assert.True(baseline is not null, $"{caseName} has no baseline. Run the test with {UpdateVariable}=1 to write one from today's results.");
        var lost = Without(baseline.RightCalls, result.RightCalls);
        var added = Without(result.RowsNotInTheBuild, baseline.RowsNotInTheBuild);
        Report(Without(result.RightCalls, baseline.RightCalls), Without(baseline.RowsNotInTheBuild, result.RowsNotInTheBuild), result.WrongCalls);
        Assert.True(
            lost.Count == 0 && added.Count == 0
            , $"dosai no longer gets right {lost.Count} call(s) the baseline holds, and has {added.Count} new row(s) the build has no call for."
            + $"{Environment.NewLine}Calls lost:{Lines(lost)}{Environment.NewLine}Rows added:{Lines(added)}"
            + $"{Environment.NewLine}Every build call dosai gets wrong now:{Lines(result.WrongCalls)}"
            + $"{Environment.NewLine}When the change is intended, run the test with {UpdateVariable}=1 and commit the baseline."
        );
    }

    private void Report(IReadOnlyList<string> gained, IReadOnlyList<string> gone, IReadOnlyList<string> wrong)
    {
        output.WriteLine($"Calls right that the baseline does not hold yet:{Lines(gained)}");
        output.WriteLine($"Baseline rows without a build call that are gone:{Lines(gone)}");
        output.WriteLine($"Build calls dosai gets wrong:{Lines(wrong)}");
    }

    private static List<string> Without(IReadOnlyList<string> entries, IReadOnlyList<string> removed)
    {
        var remaining = removed
            .GroupBy(entry => entry, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var entry in entries)
        {
            if (remaining.TryGetValue(entry, out var count) && count > 0)
            {
                remaining[entry] = count - 1;
            }
            else
            {
                result.Add(entry);
            }
        }

        return result;
    }

    private static string Lines(IEnumerable<string> entries)
    {
        var text = string.Concat(entries.Select(entry => Environment.NewLine + "  " + entry));
        return text.Length == 0 ? " none" : text;
    }

    private sealed class CaseTree : IDisposable
    {
        public CaseTree(string caseName)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-build-reference-" + Guid.NewGuid().ToString("N"));
            Copy(System.IO.Path.Combine(AppContext.BaseDirectory, "BuildReference", "Cases", caseName), Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static void Copy(string source, string target)
        {
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var destination = System.IO.Path.Combine(target, System.IO.Path.GetRelativePath(source, file));
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }
        }
    }
}
