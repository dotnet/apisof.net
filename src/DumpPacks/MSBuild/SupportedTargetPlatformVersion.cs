using System.Xml.Linq;

public sealed class SupportedTargetPlatformVersion
{
    public SupportedTargetPlatformVersion(string platform, Version version)
    {
        ThrowIfNullOrEmpty(platform);
        ThrowIfNull(version);
        Platform = platform;
        Version = version;
    }

    public string Platform { get; }

    public Version Version { get; }

    public static IReadOnlyList<SupportedTargetPlatformVersion> Load(string path, DumpPackDiagnostics diagnostics)
    {
        return MSBuildMetadata.Load(path, diagnostics, loadFrameworkReferences: false).PlatformVersions.ToArray();
    }

    internal static void Read(XDocument document, List<SupportedTargetPlatformVersion> result)
    {
        const string elementSuffix = "SdkSupportedTargetPlatformVersion";
        foreach (var e in document.Descendants().Where(e => e.Name.LocalName.EndsWith(elementSuffix)))
        {
            var platformName = e.Name.LocalName.Replace(elementSuffix, string.Empty);
            var platformVersionText = e.Attribute("Include")?.Value;
            if (string.IsNullOrEmpty(platformName) ||
                string.IsNullOrEmpty(platformVersionText) ||
                !Version.TryParse(platformVersionText, out var platformVersion))
                continue;

            result.Add(new SupportedTargetPlatformVersion(platformName, platformVersion));
        }
    }
}
