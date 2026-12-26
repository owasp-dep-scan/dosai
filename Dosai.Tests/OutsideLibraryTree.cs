using Depscan.Crypto;

namespace Dosai.Tests;

internal static class OutsideLibraryTree
{
    private const string AppProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net11.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """;

    private static string LibraryDeclaring(string types) => $$"""
        using System.Collections.Generic;
        using System.Security.Cryptography;
        using System.Security.Cryptography.X509Certificates;
        using System.Threading.Tasks;

        namespace Vendor
        {
        {{types}}
        }
        """;

    private static string ProgramRunning(string imports, string types, string statements) => $$"""
        using System;
        using System.Security.Cryptography.X509Certificates;
        {{imports}}

        namespace Contoso
        {
        {{types}}

            public static class Program
            {
                public static void Main()
                {
        {{statements}}
                }
            }
        }
        """;

    private static CryptoAnalysisResult Analyze(string program, Action<string>? emitLibraryInto)
    {
        using var fixture = new TempTree("outsidelibrary");
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), program);
        File.WriteAllText(Path.Combine(fixture.Root, "App.csproj"), AppProject);
        if (emitLibraryInto is not null)
        {
            var lib = Path.Combine(fixture.Root, "lib");
            Directory.CreateDirectory(lib);
            emitLibraryInto(lib);
        }

        return CryptoAnalyzer.Analyze(fixture.Root);
    }

    public static CryptoAnalysisResult AnalyzeCrypto(string libraryTypes, string programTypes, string mainStatements) =>
        Analyze(
            ProgramRunning("using Vendor;", programTypes, mainStatements)
            , lib => EmitFixture.Emit(lib, "Vendor", LibraryDeclaring(libraryTypes), "Vendor.cs")
        );

    public static CryptoAnalysisResult AnalyzeCrypto(string libraryTypes, string mainStatements) =>
        AnalyzeCrypto(libraryTypes, string.Empty, mainStatements);

    public static CryptoAnalysisResult AnalyzeCryptoWithUnsafeLibrary(string libraryTypes, string mainStatements) =>
        Analyze(
            ProgramRunning("using Vendor;", string.Empty, mainStatements)
            , lib => EmitFixture.EmitWithUnsafeCode(lib, "Vendor", LibraryDeclaring(libraryTypes), "Vendor.cs")
        );

    public static CryptoAnalysisResult AnalyzeCrypto(string mainStatements) =>
        Analyze(ProgramRunning(string.Empty, string.Empty, mainStatements), null);
}
