using NuGet.Packaging;

namespace Terrajobst.ApiCatalog;

internal sealed class FrameworkPackExtractor
{
    private readonly HashSet<string> _extractedPaths = new(StringComparer.Ordinal);

    public async Task<FrameworkManifestAssembly> ExtractAsync(PackageArchiveReader package,
                                                            string packageDirectory,
                                                            FrameworkManifestAssembly assembly)
    {
        // The directory includes the store, package ID and version; the remaining key is the archive path.
        var extractedPath = Path.GetFullPath(Path.Join(packageDirectory, assembly.Path));
        if (!_extractedPaths.Contains(extractedPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(extractedPath)!);
            await using (var packageStream = package.GetStream(assembly.Path))
            await using (var extractedStream = File.Create(extractedPath))
                await packageStream.CopyToAsync(extractedStream);

            _extractedPaths.Add(extractedPath);
        }

        return new FrameworkManifestAssembly(extractedPath, assembly.Profiles);
    }
}
