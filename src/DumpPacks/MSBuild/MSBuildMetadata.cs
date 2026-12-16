using System.Xml.Linq;
using Terrajobst.ApiCatalog.PackManifest.Models;

internal sealed class MSBuildMetadata
{
    public List<KnownFrameworkReference> FrameworkReferences { get; } = [];
    public List<SupportedTargetPlatformVersion> PlatformVersions { get; } = [];

    public static MSBuildMetadata Load(string path, DumpPackDiagnostics diagnostics,
                                      bool loadFrameworkReferences = true, bool loadPlatformVersions = true)
    {
        var result = new MSBuildMetadata();

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            var extension = Path.GetExtension(file);
            if (!extension.Equals(".props", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".targets", StringComparison.OrdinalIgnoreCase))
                continue;

            XDocument document;
            try
            {
                document = XDocument.Load(file);
            }
            catch (Exception ex)
            {
                diagnostics.Report(ErrorSeverity.Error, $"Can't read '{file}': {ex.Message}");
                continue;
            }

            if (loadFrameworkReferences)
                Read(() => KnownFrameworkReference.Read(document, result.FrameworkReferences));
            if (loadPlatformVersions)
                Read(() => SupportedTargetPlatformVersion.Read(document, result.PlatformVersions));

            void Read(Action read)
            {
                try
                {
                    read();
                }
                catch (Exception ex)
                {
                    diagnostics.Report(ErrorSeverity.Error, $"Can't read '{file}': {ex.Message}");
                }
            }
        }

        return result;
    }
}
