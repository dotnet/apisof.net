using System.Xml.Linq;
using NuGet.Frameworks;
using NuGet.Versioning;

public sealed class KnownFrameworkReference
{
    public KnownFrameworkReference(string frameworkName,
                                   NuGetFramework targetFramework,
                                   string targetingPackName,
                                   NuGetVersion targetingPackVersion)
    {
        FrameworkName = frameworkName;
        TargetFramework = targetFramework;
        TargetingPackName = targetingPackName;
        TargetingPackVersion = targetingPackVersion;
    }

    public string FrameworkName { get; }
    public NuGetFramework TargetFramework { get; }
    public string TargetingPackName { get; }
    public NuGetVersion TargetingPackVersion { get; }

    public static IReadOnlyList<KnownFrameworkReference> Load(string path, DumpPackDiagnostics diagnostics)
    {
        return MSBuildMetadata.Load(path, diagnostics, loadPlatformVersions: false).FrameworkReferences.ToArray();
    }

    internal static void Read(XDocument document, List<KnownFrameworkReference> result)
    {
        foreach (var e in document.Descendants().Where(e => e.Name.LocalName == "KnownFrameworkReference"))
        {
            var frameworkName = e.Attribute("Include")?.Value;
            if (string.IsNullOrEmpty(frameworkName))
                continue;

            var targetFramework = NuGetFramework.Parse(e.Attribute("TargetFramework")!.Value);
            var targetingPackName = e.Attribute("TargetingPackName")!.Value;
            var targetingPackVersion = NuGetVersion.Parse(e.Attribute("TargetingPackVersion")!.Value);

            result.Add(new KnownFrameworkReference(frameworkName, targetFramework, targetingPackName, targetingPackVersion));
        }
    }
}