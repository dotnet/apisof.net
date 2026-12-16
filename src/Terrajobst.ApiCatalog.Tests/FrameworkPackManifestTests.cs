using System.Text.Json;
using Terrajobst.ApiCatalog.PackManifest.Models;

namespace Terrajobst.ApiCatalog.Tests;

public class FrameworkPackManifestTests
{
    [Fact]
    public void BuiltInReferencesDiscoverFrameworksWithoutWorkloads()
    {
        var sdk = CreateSdk("11.0.101", "net10.0");
        sdk.FrameworkReferences.Add(CreateReference("net11.0", "11.0.0"));
        sdk.FrameworkReferences.Add(CreateReference("net10.0-windows", "10.0.0"));
        var manifest = new DumpPackManifest { BuiltInPackManifests = [sdk] };

        var frameworks = Load(manifest);

        Assert.Equal(new[] { "net10.0", "net11.0" }, frameworks.Select(f => f.Name));
        Assert.All(frameworks, f => Assert.NotEmpty(f.BuiltInPacks));
        Assert.All(frameworks, f => Assert.Empty(f.WorkloadPacks));
    }

    [Fact]
    public void PlatformVersionsMergeAcrossBuiltInAndWorkloadMetadata()
    {
        var sdk = CreateSdk("11.0.101", "net11.0");
        sdk.PlatformVersions =
        [
            new() { Platform = "Windows", Versions = ["10.0.19041.0"] },
            new() { Platform = "Android", Versions = ["35.0"] }
        ];
        var workload = CreateWorkload("11.0.100", "11.0.1");
        workload.PlatformVersions =
        [
            new() { Platform = "android", Versions = ["35.0", "36.0"] },
            new() { Platform = "windows", Versions = ["10.0.26100.0"] }
        ];

        var framework = Assert.Single(Load(new DumpPackManifest
        {
            BuiltInPackManifests = [sdk],
            WorkloadPackManifests = [workload]
        }));

        Assert.Equal(new[] { "10.0.19041", "10.0.26100" },
            Assert.Single(framework.SupportedPlatforms, p => p.Name == "windows").Versions);
        Assert.Equal(new[] { "35.0", "36.0" },
            Assert.Single(framework.SupportedPlatforms, p => p.Name == "android").Versions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WorkloadFeatureBandMatchesSelectedSdkRegardlessOfEnumerationOrder(bool reverse)
    {
        var workloads = new[]
        {
            CreateWorkload("11.0.100", "11.0.1"),
            CreateWorkload("11.0.200", "11.0.2"),
            CreateWorkload("11.0.300", "11.0.3")
        };
        var manifest = new DumpPackManifest
        {
            BuiltInPackManifests = [CreateSdk("11.0.101", "net11.0"), CreateSdk("11.0.203", "net11.0")],
            WorkloadPackManifests = reverse ? workloads.Reverse().ToArray() : workloads
        };

        var framework = Assert.Single(Load(manifest));

        Assert.Equal("11.0.203", Assert.Single(framework.BuiltInPacks).Version);
        Assert.Equal("11.0.2", Assert.Single(framework.WorkloadPacks).Version);
    }

    [Fact]
    public void OlderFrameworkUsesItsOwnSdkAndWorkloadBand()
    {
        var workload = CreateWorkload("10.0.100", "10.0.1");
        workload.DotNetVersion = "net10.0";
        var futureWorkload = CreateWorkload("10.0.200", "10.0.2");
        futureWorkload.DotNetVersion = "net10.0";
        var framework = Assert.Single(Load(new DumpPackManifest
        {
            BuiltInPackManifests = [CreateSdk("11.0.101", "net10.0"), CreateSdk("10.0.105", "net10.0")],
            WorkloadPackManifests = [futureWorkload, workload]
        }));

        Assert.Equal("10.0.105", Assert.Single(framework.BuiltInPacks).Version);
        Assert.Equal("10.0.1", Assert.Single(framework.WorkloadPacks).Version);
    }

    [Fact]
    public void FrameworkWithoutMatchingSdkUsesLatestAvailableWorkloadBand()
    {
        var older = CreateWorkload("10.0.100", "10.0.1");
        older.DotNetVersion = "net10.0";
        var newer = CreateWorkload("10.0.200", "10.0.2");
        newer.DotNetVersion = "net10.0";
        var framework = Assert.Single(Load(new DumpPackManifest
        {
            BuiltInPackManifests = [CreateSdk("11.0.101", "net10.0")],
            WorkloadPackManifests = [older, newer]
        }));

        Assert.Equal("10.0.2", Assert.Single(framework.WorkloadPacks).Version);
    }

    [Fact]
    public void LegacyManifestWithoutFeatureBandStillLoadsAndPredefinedFrameworksAreExcluded()
    {
        var manifest = JsonSerializer.Deserialize<DumpPackManifest>("""
            {"WorkloadPackManifests":[{"DotNetVersion":"net11.0","Packs":[
                {"PackName":"Example.Ref","PackVersion":"11.0.1","PackKind":"Framework"}
            ]}]}
            """)!;

        Assert.Single(Assert.Single(Load(manifest)).WorkloadPacks);
        Assert.Empty(new[] { new FrameworkDefinition("net11.0") { BuiltInPacks = [] } }.LoadDumpPackManifest(manifest));
    }

    [Fact]
    public void CatalogInputErrorsRemainFatal()
    {
        var manifest = new DumpPackManifest
        {
            Errors = [new() { Severity = ErrorSeverity.Error, Error = "Missing reference pack" }]
        };

        var error = Assert.Throws<InvalidDataException>(() => Load(manifest));

        Assert.Contains("Missing reference pack", error.Message);
    }

    private static IReadOnlyList<FrameworkDefinition> Load(DumpPackManifest manifest)
    {
        return Array.Empty<FrameworkDefinition>().LoadDumpPackManifest(manifest);
    }

    private static BuiltInPackManifest CreateSdk(string version, string tfm)
    {
        return new BuiltInPackManifest
        {
            SdkVersion = $".NET SDK {version}",
            FrameworkReferences = [CreateReference(tfm, version)]
        };
    }

    private static FrameworkReferenceContent CreateReference(string tfm, string version)
    {
        return new FrameworkReferenceContent
        {
            TargetFramework = tfm,
            Packs = [new() { PackName = "Microsoft.NETCore.App.Ref", PackVersion = version }]
        };
    }

    private static WorkloadPackManifest CreateWorkload(string band, string packVersion)
    {
        return new WorkloadPackManifest
        {
            DotNetVersion = "net11.0",
            FeatureBand = band,
            Packs =
            [
                new()
                {
                    PackName = "Example.Ref",
                    PackVersion = packVersion,
                    PackKind = "Framework",
                    WorkloadNames = ["example"]
                }
            ]
        };
    }
}
