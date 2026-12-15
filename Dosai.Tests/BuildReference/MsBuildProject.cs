using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Dosai.Tests.BuildReference;

internal sealed class MsBuildProject
{
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(5);

    public required string ProjectDirectory { get; init; }

    public required IReadOnlyList<string> CompileItems { get; init; }

    public required IReadOnlyList<MsBuildReference> References { get; init; }

    public required IReadOnlyList<string> Analyzers { get; init; }

    public required string DefineConstants { get; init; }

    public required string LangVersion { get; init; }

    public required string Nullable { get; init; }

    public required string OutputType { get; init; }

    public required string TargetPath { get; init; }

    public static MsBuildProject Build(string projectFile)
    {
        var output = RunMsBuild(projectFile);
        using var document = JsonDocument.Parse(output);
        var properties = document.RootElement.GetProperty("Properties");
        var items = document.RootElement.GetProperty("Items");
        var projectDirectory = Path.GetDirectoryName(Path.GetFullPath(projectFile))!;
        var project = new MsBuildProject
        {
            ProjectDirectory = projectDirectory,
            CompileItems = Identities(items, "Compile")
                .Select(identity => Path.GetFullPath(Path.Combine(projectDirectory, identity)))
                .ToList(),
            References = items.GetProperty("ReferencePathWithRefAssemblies")
                .EnumerateArray()
                .Select(Reference)
                .ToList(),
            Analyzers = Identities(items, "Analyzer").ToList(),
            DefineConstants = Text(properties, "DefineConstants"),
            LangVersion = Text(properties, "LangVersion"),
            Nullable = Text(properties, "Nullable"),
            OutputType = Text(properties, "OutputType"),
            TargetPath = Text(properties, "TargetPath"),
        };
        Assert.True(
            project.CompileItems.Count > 0
            , $"MSBuild listed no Compile items for {projectFile}. A project with several target frameworks needs one of them named."
        );
        return project;
    }

    public IEnumerable<string> OwnSourceFiles()
    {
        return CompileItems
            .Where(path => Path.GetRelativePath(ProjectDirectory, path).Split('/', '\\')[0] is not ("obj" or "bin"));
    }

    private static string RunMsBuild(string projectFile)
    {
        var output = new StringBuilder();
        var errors = new StringBuilder();
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(
            "dotnet"
        )
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(projectFile))!,
        };
        foreach (var argument in MsBuildArguments(projectFile))
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        process.OutputDataReceived += (_, line) => Append(output, line.Data);
        process.ErrorDataReceived += (_, line) => Append(errors, line.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (!process.WaitForExit(BuildTimeout))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"dotnet msbuild did not finish {projectFile} within {BuildTimeout}.{Environment.NewLine}{Snapshot(output)}{Snapshot(errors)}");
        }

        process.WaitForExit();
        Assert.True(
            process.ExitCode == 0
            , $"dotnet msbuild could not restore and build {projectFile} (exit code {process.ExitCode}). "
            + "These tests need the .NET SDK on PATH and a NuGet restore, so a network or a NuGet cache that already holds the fixture's packages."
            + $"{Environment.NewLine}{Snapshot(output)}{Snapshot(errors)}"
        );
        return Snapshot(output);
    }

    private static IEnumerable<string> MsBuildArguments(string projectFile)
    {
        return
        [
            "msbuild",
            projectFile,
            "-restore",
            "-t:Build",
            "-p:Configuration=Release",
            "-nologo",
            "-nodeReuse:false",
            "-p:UseSharedCompilation=false",
            "-p:DeterministicSourcePaths=false",
            "-getItem:Compile",
            "-getItem:ReferencePathWithRefAssemblies",
            "-getItem:Analyzer",
            "-getProperty:DefineConstants",
            "-getProperty:LangVersion",
            "-getProperty:Nullable",
            "-getProperty:OutputType",
            "-getProperty:TargetPath",
        ];
    }

    private static void Append(StringBuilder builder, string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (builder)
        {
            builder.AppendLine(line);
        }
    }

    private static string Snapshot(StringBuilder builder)
    {
        lock (builder)
        {
            return builder.ToString();
        }
    }

    private static IEnumerable<string> Identities(JsonElement items, string name)
    {
        return items.TryGetProperty(name, out var list)
            ? list.EnumerateArray().Select(item => item.GetProperty("Identity").GetString()!)
            : [];
    }

    private static string Text(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";
    }

    private static MsBuildReference Reference(JsonElement item)
    {
        return new MsBuildReference
        {
            Path = Path.GetFullPath(item.GetProperty("Identity").GetString()!),
            Aliases = Text(item, "Aliases").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            Origin = Origin(item),
        };
    }

    private static string Origin(JsonElement item)
    {
        var packageId = Text(item, "NuGetPackageId");
        return (Text(item, "ReferenceSourceTarget"), Text(item, "FrameworkReferenceName"), packageId) switch
        {
            ("ProjectReference", _, _) => $"project:{Path.GetFileNameWithoutExtension(Text(item, "MSBuildSourceProjectFile"))}",
            (_, { Length: > 0 } framework, _) => $"framework:{framework}@{Text(item, "FrameworkReferenceVersion")}",
            (_, _, "NETStandard.Library") => "framework:NETStandard.Library",
            (_, _, var id) when id.StartsWith("Microsoft.NETFramework.ReferenceAssemblies", StringComparison.OrdinalIgnoreCase) => "framework:.NETFramework",
            (_, _, { Length: > 0 }) => $"nuget:{packageId}@{Text(item, "NuGetPackageVersion")}",
            _ => "file",
        };
    }
}
