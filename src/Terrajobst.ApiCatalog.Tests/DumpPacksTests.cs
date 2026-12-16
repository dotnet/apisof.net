using Terrajobst.ApiCatalog.PackManifest.Models;

namespace Terrajobst.ApiCatalog.Tests;

public class DumpPacksTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("apisof-dumppacks-").FullName;

    [Fact]
    public async Task MissingRuntimeReferencesAreIgnoredButMissingCatalogPacksAreReported()
    {
        var workloadDirectory = Directory.CreateDirectory(Path.Combine(_directory, "workload")).FullName;
        await File.WriteAllTextAsync(Path.Combine(workloadDirectory, "WorkloadManifest.json"), """
            {
                "version": "11.0.0",
                "workloads": {
                    "example": {
                        "packs": ["Microsoft.NETCore.App.Runtime.osx-x64",
                                  "Example.Missing.Ref", "Example.Ref"]
                    }
                },
                "packs": {
                    "Example.Ref": { "kind": "framework", "version": "11.0.0" }
                }
            }
            """);
        var diagnostics = new DumpPackDiagnostics();
        var environment = await WorkloadEnvironment.LoadAsync(_directory, diagnostics);

        var packs = environment.GetFlattenedPacks();

        Assert.Equal("Example.Ref", Assert.Single(packs).Item1.Name);
        var error = Assert.Single(diagnostics.Drain());
        Assert.Equal(ErrorSeverity.Error, error.Severity);
        Assert.Contains("Example.Missing.Ref", error.Error);
    }

    [Fact]
    public void ExistingMetadataReadersPreserveFrameworkAndPlatformValues()
    {
        File.WriteAllText(Path.Combine(_directory, "Sdk.props"), """
            <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
                <ItemGroup>
                    <KnownFrameworkReference Include="WindowsDesktop"
                        TargetFramework="net11.0-windows10.0.19041"
                        TargetingPackName="Microsoft.WindowsDesktop.App.Ref"
                        TargetingPackVersion="11.0.1" />
                    <WindowsSdkSupportedTargetPlatformVersion Include="10.0.19041.0" />
                </ItemGroup>
            </Project>
            """);
        var diagnostics = new DumpPackDiagnostics();

        var reference = Assert.Single(KnownFrameworkReference.Load(_directory, diagnostics));
        var platform = Assert.Single(SupportedTargetPlatformVersion.Load(_directory, diagnostics));

        Assert.Equal("net11.0-windows10.0.19041", reference.TargetFramework.GetShortFolderName());
        Assert.Equal("Microsoft.WindowsDesktop.App.Ref", reference.TargetingPackName);
        Assert.Equal("11.0.1", reference.TargetingPackVersion.ToString());
        Assert.Equal("Windows", platform.Platform);
        Assert.Equal(new Version(10, 0, 19041, 0), platform.Version);
        Assert.Empty(diagnostics.Drain());
    }

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }
}
