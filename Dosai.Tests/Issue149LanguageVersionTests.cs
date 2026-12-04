using Depscan;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Issue #149: parsing every file at C# preview changed what already-legal code binds to. A
///     net8.0 project parsed at C# 14 bound <c>names.Reverse()</c> on an array to the span
///     extension (returning void, which also lost the <c>ToArray</c> chained on it and the calls
///     inside the loop over it) and read a <c>field</c> identifier in a property accessor as the
///     synthesized backing field. The tree now parses at the version its projects build with:
///     the project's <c>&lt;LangVersion&gt;</c>, else the target framework's documented default,
///     and a tree of disagreeing projects parses at the highest because one compilation holds
///     one language version. Fixtures are temporary directories.
/// </summary>
public class Issue149LanguageVersionTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue149-" + Guid.NewGuid().ToString("N"));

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
    }

    private static string Write(string directory, string name, string content)
    {
        Directory.CreateDirectory(directory);
        var path = System.IO.Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    private const string Net8Project = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <OutputType>Library</OutputType>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
  </ItemGroup>
</Project>
""";

    // Both constructs changed meaning between C# 12 and C# 14: `names.Reverse()` on an array
    // gained a void-returning span extension as a candidate, and `field` in an accessor became
    // the synthesized backing field's keyword.
    private const string NamesSource = """
using System;
using System.Linq;
using Newtonsoft.Json;

namespace Repro
{
    public static class Names
    {
        public static string[] Backwards(string[] names)
        {
            return names.Reverse().ToArray();
        }

        public static void Print(string[] names)
        {
            foreach (var name in names.Reverse())
            {
                Console.WriteLine(JsonConvert.SerializeObject(name));
            }
        }
    }
}
""";

    private const string HolderSource = """
using System.Reflection;

namespace Repro
{
    public class Holder
    {
        private readonly FieldInfo field;

        public Holder(FieldInfo info)
        {
            field = info;
        }

        public object Current
        {
            get { return field.GetValue(null); }
        }

        public object Read(object target)
        {
            return field.GetValue(target);
        }
    }
}
""";

    [Fact]
    public void GetMethods_Net8Project_ParsesAtCSharp12AndKeepsTheCallsItsBuildMakes()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "Repro.csproj", Net8Project);
        Write(fixture.Path, "Names.cs", NamesSource);
        Write(fixture.Path, "Holder.cs", HolderSource);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var reverse = slice.MethodCalls!.Where(call => call.TargetId!.Contains("Reverse", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(reverse);
        // The array binds the LINQ extension the net8.0 build binds, not the span extension a
        // C# 14 parse reaches for, and the loop body keeps its calls.
        Assert.All(reverse, call => Assert.DoesNotContain("MemoryExtensions", call.TargetId, StringComparison.Ordinal));
        Assert.Contains(slice.MethodCalls!, call => call.TargetId!.Contains("Enumerable.ToArray", StringComparison.Ordinal));
        Assert.Contains(slice.MethodCalls!, call => call.TargetId!.Contains("JsonConvert.SerializeObject", StringComparison.Ordinal));
        // The accessor's `field` identifier reads the FieldInfo, so both GetValue calls have
        // rows; a C# 14 parse loses the getter's.
        var getterRows = slice.MethodCalls!.Where(call => call.TargetId!.Contains("FieldInfo.GetValue", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, getterRows.Count);
        Assert.DoesNotContain(slice.Diagnostics ?? [], diagnostic => diagnostic.Contains("build at different C# versions", StringComparison.Ordinal));
    }

    [Fact]
    public void GetMethods_ExplicitPreviewLangVersion_KeepsThePreviewParse()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "Repro.csproj", Net8Project.Replace("<OutputType>Library</OutputType>", "<OutputType>Library</OutputType><LangVersion>preview</LangVersion>", StringComparison.Ordinal));
        Write(fixture.Path, "Names.cs", NamesSource);
        Write(fixture.Path, "Holder.cs", HolderSource);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The project pins preview itself, so the span extension is the answer again and the
        // getter's GetValue stays unrecorded, exactly as its own build behaves.
        Assert.Contains(slice.MethodCalls!, call => call.TargetId!.Contains("MemoryExtensions.Reverse", StringComparison.Ordinal));
        Assert.Equal(1, slice.MethodCalls!.Count(call => call.TargetId!.Contains("FieldInfo.GetValue", StringComparison.Ordinal)));
    }

    [Fact]
    public void GetMethods_MixedProjects_ParseAtTheHighestVersionAndNameTheDifference()
    {
        using var fixture = new TempDir();
        Write(System.IO.Path.Combine(fixture.Path, "A"), "A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "B"), "B.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "A"), "Holder.cs", HolderSource);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Contains(slice.Diagnostics ?? [], diagnostic => diagnostic.Contains("build at different C# versions", StringComparison.Ordinal) && diagnostic.Contains("C# 14", StringComparison.Ordinal));
        // Both files parse (the lower project's file keeps its calls; only version-dependent
        // semantics differ, which the diagnostic names).
        Assert.Contains(slice.MethodCalls!, call => call.FileName == "Holder.cs" && call.TargetId!.Contains("FieldInfo.GetValue", StringComparison.Ordinal));
    }

    [Fact]
    public void ForTargetFramework_MapsTheSdkDefaults()
    {
        AssertPreview(LanguageVersionDetection.ForTargetFramework("net11.0"));
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net10.0"), 14, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net9.0"), 13, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net8.0"), 12, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net7.0"), 11, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net6.0"), 10, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net5.0"), 9, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("netcoreapp3.1"), 8, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("netcoreapp2.1"), 7, 3);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("netstandard2.1"), 8, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("netstandard2.0"), 7, 3);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("netstandard1.6"), 7, 3);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net48"), 7, 3);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net472"), 7, 3);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net8.0-windows"), 12, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("junk"), 7, 3);
    }

    [Fact]
    public void ParseExplicit_MapsTheSdkLangVersionValues()
    {
        AssertPreview(LanguageVersionDetection.ParseExplicit("preview")!.Value);
        AssertPreview(LanguageVersionDetection.ParseExplicit("Preview")!.Value);
        AssertChoice(LanguageVersionDetection.ParseExplicit("latest")!.Value, LanguageVersionDetection.LatestNamedMajor, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("latestMajor")!.Value, LanguageVersionDetection.LatestNamedMajor, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("default")!.Value, LanguageVersionDetection.LatestNamedMajor, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("12")!.Value, 12, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("12.0")!.Value, 12, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("9")!.Value, 9, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("7.3")!.Value, 7, 3);
        AssertChoice(LanguageVersionDetection.ParseExplicit("7.1")!.Value, 7, 1);
        AssertChoice(LanguageVersionDetection.ParseExplicit("7")!.Value, 7, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("iso-2")!.Value, 2, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("1")!.Value, 1, 0);
        // A version the referenced compiler cannot name parses at Preview.
        AssertPreview(LanguageVersionDetection.ParseExplicit("15")!.Value);
        AssertPreview(LanguageVersionDetection.ParseExplicit("15.0")!.Value);
        Assert.Null(LanguageVersionDetection.ParseExplicit("$(PropertyVersion)"));
        Assert.Null(LanguageVersionDetection.ParseExplicit("banana"));
        Assert.Null(LanguageVersionDetection.ParseExplicit(null));
    }

    [Fact]
    public void ParseExplicit_AndDefaults_RankPreviewAboveEveryNamedVersion()
    {
        var preview = LanguageVersionDetection.ForTargetFramework("net11.0");
        var csharp14 = LanguageVersionDetection.ForTargetFramework("net10.0");
        var csharp12 = LanguageVersionDetection.ForTargetFramework("net8.0");
        Assert.True(preview.CompareTo(csharp14) > 0);
        Assert.True(csharp14.CompareTo(csharp12) > 0);
        Assert.True(csharp12.CompareTo(LanguageVersionDetection.ForTargetFramework("net48")) > 0);
        Assert.Equal("C# 12", csharp12.DisplayName);
        Assert.Equal("preview", preview.DisplayName);
    }

    private static void AssertPreview(LanguageVersionDetection.LanguageVersionChoice choice)
    {
        Assert.True(choice.IsPreview);
        Assert.Equal(LanguageVersion.Preview, choice.Version);
    }

    private static void AssertChoice(LanguageVersionDetection.LanguageVersionChoice choice, int major, int minor)
    {
        Assert.False(choice.IsPreview);
        Assert.Equal(major, choice.Major);
        Assert.Equal(minor, choice.Minor);
    }
}
