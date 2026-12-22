using SharpTS.Testing;
using System.Diagnostics;
using Xunit;

namespace SharpTS.Tests.Infrastructure;

/// <summary>
/// Collection fixture for third-party assembly-reference tests (issue #1197): builds,
/// ONCE per test run, a small classlib DLL and two local NuGet packages (Main → Base
/// dependency) that tests reference from sharpts.json manifests / -r flags. Uses
/// `dotnet build`/`dotnet pack` — the suite already requires the SDK for its
/// subprocess runs.
/// </summary>
public sealed class ExternalAssemblyFixture : IDisposable
{
    public const string GreeterTypeName = "SharpTsFixtures.External.Greeter";
    public const string GreeterAssemblyName = "SharpTsExternalFixture";
    public const string MainPackageId = "TestPkg.Main";
    public const string BasePackageId = "TestPkg.Base";
    public const string PackageVersion = "1.0.0";
    public const string MainTypeName = "TestPkg.Main.MainInfo";

    private readonly string _root;

    /// <summary>Path to the built classlib DLL (SharpTsExternalFixture.dll).</summary>
    public string GreeterDllPath { get; }

    /// <summary>A complete library whose implementation intentionally triggers upstream trim/AOT diagnostics.</summary>
    public string NativeWarningDllPath { get; }

    /// <summary>A real AnyCPU implementation containing an unproved P/Invoke; tests never execute it.</summary>
    public string NativeImportDllPath { get; }

    /// <summary>Folder containing TestPkg.Main/TestPkg.Base .nupkg files (a NuGet folder source).</summary>
    public string PackageSourceDir { get; }

    public ExternalAssemblyFixture()
    {
        _root = Path.Combine(Path.GetTempPath(), $"sharpts_extasm_fixture_{Guid.NewGuid():N}");
        PackageSourceDir = Path.Combine(_root, "pkgsource");
        try
        {
            (GreeterDllPath, NativeWarningDllPath, NativeImportDllPath) = BuildFixtures();
        }
        catch
        {
            // xUnit cannot dispose a collection fixture whose constructor failed.
            TestDirectory.TryDelete(_root);
            throw;
        }
    }

    private (string Greeter, string NativeWarning, string NativeImport) BuildFixtures()
    {
        Directory.CreateDirectory(PackageSourceDir);

        // Classlib referenced via "references" / -r.
        string libDir = WriteProject("greeter", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>{GreeterAssemblyName}</AssemblyName>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """,
            ("Greeter.cs", """
            namespace SharpTsFixtures.External;

            public class Greeter
            {
                public static string Hello(string name) => $"Hello, {name}!";
                public double Add(double a, double b) => a + b;
            }
            """));
        RunDotnet(libDir, "build -c Release --nologo -v q");
        string greeterDllPath = Path.Combine(libDir, "bin", "Release", "net10.0", $"{GreeterAssemblyName}.dll");
        if (!File.Exists(greeterDllPath))
            throw new InvalidOperationException($"Fixture build produced no DLL at {greeterDllPath}");

        // Two packages, Main depending on Base — exercises transitive restore + closure copy.
        string warningDir = WriteProject("native-warning", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>
              <AssemblyName>ExternalNativeWarning</AssemblyName></PropertyGroup></Project>
            """, ("Warning.cs", """
            using System.Diagnostics.CodeAnalysis;
            namespace ExternalNativeWarning;
            public static class Entry
            {
                public static string Run() => Hidden();
                [RequiresUnreferencedCode("external-closure-trim-probe")]
                [RequiresDynamicCode("external-closure-aot-probe")]
                private static string Hidden() => "unreachable after strict rejection";
            }
            """));
        RunDotnet(warningDir, "build -c Release --nologo -v q");
        string nativeWarningDllPath = Path.Combine(warningDir, "bin", "Release", "net10.0", "ExternalNativeWarning.dll");

        string importDir = WriteProject("native-import", """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>
              <AssemblyName>UnprovedNativeAssets</AssemblyName></PropertyGroup></Project>
            """, ("NativeProbe.cs", """
            using System.Runtime.InteropServices;
            namespace UnprovedNativeAssets;
            public static class NativeProbe
            {
                [DllImport("sharpts_unproved_native_assets", EntryPoint = "answer", ExactSpelling = true)]
                public static extern int Answer();
            }
            """));
        RunDotnet(importDir, "build -c Release --nologo -v q");
        string nativeImportDllPath = Path.Combine(importDir, "bin", "Release", "net10.0", "UnprovedNativeAssets.dll");

        string baseDir = WriteProject("pkgbase", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>{BasePackageId}</AssemblyName>
                <PackageId>{BasePackageId}</PackageId>
                <Version>{PackageVersion}</Version>
              </PropertyGroup>
            </Project>
            """,
            ("BaseInfo.cs", """
            namespace TestPkg.Base;
            public class BaseInfo
            {
                public static string Version() => "base-1.0";
            }
            """));
        string mainDir = WriteProject("pkgmain", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>{MainPackageId}</AssemblyName>
                <PackageId>{MainPackageId}</PackageId>
                <Version>{PackageVersion}</Version>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../pkgbase/pkgbase.csproj" />
              </ItemGroup>
            </Project>
            """,
            ("MainInfo.cs", """
            namespace TestPkg.Main;
            public class MainInfo
            {
                public static string Describe() => $"main-1.0 on {TestPkg.Base.BaseInfo.Version()}";
            }
            """));
        RunDotnet(baseDir, $"pack -c Release --nologo -v q -o \"{PackageSourceDir}\"");
        RunDotnet(mainDir, $"pack -c Release --nologo -v q -o \"{PackageSourceDir}\"");
        return (greeterDllPath, nativeWarningDllPath, nativeImportDllPath);
    }

    /// <summary>
    /// Writes a nuget.config into <paramref name="dir"/> that sees ONLY the fixture's
    /// folder source and redirects the global packages folder into the test directory —
    /// restore tests touch neither the network nor the user's package cache.
    /// </summary>
    public void WriteHermeticNuGetConfig(string dir)
    {
        File.WriteAllText(Path.Combine(dir, "nuget.config"), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="fixture" value="{PackageSourceDir}" />
              </packageSources>
              <config>
                <add key="globalPackagesFolder" value="./pkgcache" />
              </config>
            </configuration>
            """);
    }

    private string WriteProject(string name, string csproj, params (string Name, string Content)[] sources)
    {
        string dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"{name}.csproj"), csproj);
        // Isolate from any ambient MSBuild configuration above the temp root.
        File.WriteAllText(Path.Combine(dir, "Directory.Build.props"), "<Project></Project>");
        File.WriteAllText(Path.Combine(dir, "Directory.Build.targets"), "<Project></Project>");
        File.WriteAllText(Path.Combine(dir, "Directory.Packages.props"), "<Project></Project>");
        foreach (var (sourceName, content) in sources)
            File.WriteAllText(Path.Combine(dir, sourceName), content);
        return dir;
    }

    private static void RunDotnet(string workingDirectory, string arguments)
    {
        var psi = new ProcessStartInfo("dotnet", arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        var result = TestProcess.Run(psi, TimeSpan.FromMinutes(5), $"dotnet {arguments} in {workingDirectory}");
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"'dotnet {arguments}' failed ({result.ExitCode}) in {workingDirectory}:\n{result.StandardOutput}\n{result.StandardError}");
    }

    public void Dispose() => TestDirectory.TryDelete(_root);
}

[CollectionDefinition("ExternalAssembly")]
public class ExternalAssemblyCollection : ICollectionFixture<ExternalAssemblyFixture>;
