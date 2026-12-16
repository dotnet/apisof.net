using System.IO.Compression;
using NuGet.Packaging;

namespace Terrajobst.ApiCatalog.Tests;

public class FrameworkPackExtractorTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("apisof-extraction-").FullName;

    [Fact]
    public async Task SharedAssetsAreNotOverwrittenAndTfmSpecificAssetsAndProfilesArePreserved()
    {
        using var package = CreatePackage();
        var extractor = new FrameworkPackExtractor();
        var packageDirectory = Path.Combine(_directory, "Example.Ref", "11.0.0");
        var first = await extractor.ExtractAsync(package, packageDirectory,
            new FrameworkManifestAssembly("ref/shared.dll", ["first"]));

        // Deny writes so a second extraction of the same archive entry would fail.
        using (File.Open(first.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var second = await extractor.ExtractAsync(package, packageDirectory,
                new FrameworkManifestAssembly("ref/shared.dll", ["second"]));
            Assert.Equal(first.Path, second.Path);
            Assert.Equal(new[] { "second" }, second.Profiles);
        }

        var other = await extractor.ExtractAsync(package, packageDirectory,
            new FrameworkManifestAssembly("ref/net11.0/specific.dll"));
        Assert.Equal("shared", await File.ReadAllTextAsync(first.Path));
        Assert.Equal("specific", await File.ReadAllTextAsync(other.Path));
    }

    [Fact]
    public async Task DifferentPackageVersionsAndStoresAreExtractedSeparately()
    {
        using var package = CreatePackage();
        var extractor = new FrameworkPackExtractor();
        var asset = new FrameworkManifestAssembly("ref/shared.dll");
        var first = await extractor.ExtractAsync(package, Path.Combine(_directory, "release", "Example", "1.0"), asset);
        var otherVersion = await extractor.ExtractAsync(package, Path.Combine(_directory, "release", "Example", "2.0"), asset);
        var otherStore = await extractor.ExtractAsync(package, Path.Combine(_directory, "preview", "Example", "1.0"), asset);

        Assert.Equal(3, new[] { first.Path, otherVersion.Path, otherStore.Path }.Distinct().Count());
        Assert.All(new[] { first, otherVersion, otherStore }, a => Assert.True(File.Exists(a.Path)));
    }

    [Fact]
    public async Task FailedExtractionIsNotCached()
    {
        using var package = CreatePackage();
        var extractor = new FrameworkPackExtractor();
        var asset = new FrameworkManifestAssembly("ref/shared.dll");
        var blockedPath = Directory.CreateDirectory(Path.Combine(_directory, "ref", "shared.dll")).FullName;

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => extractor.ExtractAsync(package, _directory, asset));
        Directory.Delete(blockedPath);
        var extracted = await extractor.ExtractAsync(package, _directory, asset);

        Assert.Equal("shared", await File.ReadAllTextAsync(extracted.Path));
    }

    private static PackageArchiveReader CreatePackage()
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write("ref/shared.dll", "shared");
            Write("ref/net11.0/specific.dll", "specific");

            void Write(string path, string content)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(content);
            }
        }

        stream.Position = 0;
        return new PackageArchiveReader(stream);
    }

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }
}
