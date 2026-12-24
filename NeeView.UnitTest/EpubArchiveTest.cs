using System.IO.Compression;
using System.Text;
using CompressionZipArchive = System.IO.Compression.ZipArchive;

namespace NeeView.UnitTest;

public class EpubArchiveTest
{
    [Fact]
    public async Task EpubEntriesUseNaturalOrderAndStoreLength()
    {
        using var fixture = EpubFixture.CreateValid();
        using var archive = new EpubArchive(fixture.Path, null, ArchiveHint.None);

        var entries = await archive.GetEntriesAsync(false, CancellationToken.None);

        Assert.Equal(["OEBPS/images/1.jpg", "OEBPS/images/2.jpg", "OEBPS/images/10.jpg"], entries.Select(e => e.RawEntryName));
        Assert.Equal([1, 2, 10], entries.Select(e => e.Length));
    }

    [Fact]
    public async Task EpubEntryCanBeOpenedAndExtracted()
    {
        using var fixture = EpubFixture.CreateValid();
        using var archive = new EpubArchive(fixture.Path, null, ArchiveHint.None);
        var entry = (await archive.GetEntriesAsync(false, CancellationToken.None)).Single(e => e.RawEntryName == "OEBPS/images/2.jpg");

        await using (var stream = await entry.OpenEntryAsync(false, CancellationToken.None))
        {
            Assert.Equal([2, 2], await ReadAllAsync(stream));
        }

        var output = System.IO.Path.Combine(fixture.DirectoryPath, "exported.jpg");
        await entry.ExtractToFileAsync(output, false, CancellationToken.None);
        Assert.Equal([2, 2], await File.ReadAllBytesAsync(output));
    }

    [Fact]
    public async Task InvalidEpubZipFallbackIncludesGifAndSvgAndLength()
    {
        using var fixture = EpubFixture.CreateInvalidEpubZip();
        using var archive = new EpubArchive(fixture.Path, null, ArchiveHint.None);

        var entries = await archive.GetEntriesAsync(false, CancellationToken.None);

        Assert.Equal(["images/1.gif", "images/2.svg"], entries.Select(e => e.RawEntryName));
        Assert.Equal([3, 4], entries.Select(e => e.Length));
    }

    [Fact]
    public async Task DisposeWaitsForAnOpenedEntryStream()
    {
        using var fixture = EpubFixture.CreateValid();
        var archive = new EpubArchive(fixture.Path, null, ArchiveHint.None);
        var entry = (await archive.GetEntriesAsync(false, CancellationToken.None)).First();
        var stream = await entry.OpenEntryAsync(false, CancellationToken.None);

        var disposeTask = Task.Run(archive.Dispose);
        await Task.Delay(50);
        Assert.False(disposeTask.IsCompleted);

        await stream.DisposeAsync();
        await disposeTask;
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        return memory.ToArray();
    }

    private sealed class EpubFixture : IDisposable
    {
        private EpubFixture(string directoryPath, string path)
        {
            DirectoryPath = directoryPath;
            Path = path;
        }

        public string DirectoryPath { get; }
        public string Path { get; }

        public static EpubFixture CreateValid()
        {
            var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NeeViewEpubTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var path = System.IO.Path.Combine(directory, "book.epub");

            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                AddEntry(zip, "mimetype", "application/epub+zip"u8.ToArray());
                AddEntry(zip, "META-INF/container.xml", """
                    <?xml version="1.0" encoding="UTF-8"?>
                    <container xmlns="urn:oasis:names:tc:opendocument:xmlns:container" version="1.0"><rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml" /></rootfiles></container>
                    """u8.ToArray());
                AddEntry(zip, "OEBPS/content.opf", """
                    <?xml version="1.0" encoding="UTF-8"?>
                    <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="book-id"><metadata xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:identifier id="book-id">test</dc:identifier><dc:title>Test</dc:title><dc:language>en</dc:language></metadata><manifest><item id="image10" href="images/10.jpg" media-type="image/jpeg" /><item id="image2" href="images/2.jpg" media-type="image/jpeg" /><item id="image1" href="images/1.jpg" media-type="image/jpeg" /></manifest><spine /></package>
                    """u8.ToArray());
                AddEntry(zip, "OEBPS/images/1.jpg", [1]);
                AddEntry(zip, "OEBPS/images/2.jpg", [2, 2]);
                AddEntry(zip, "OEBPS/images/10.jpg", Enumerable.Repeat((byte)10, 10).ToArray());
            }

            return new EpubFixture(directory, path);
        }

        public static EpubFixture CreateInvalidEpubZip()
        {
            var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NeeViewEpubTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var path = System.IO.Path.Combine(directory, "invalid.epub");

            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                AddEntry(zip, "images/2.svg", [2, 2, 2, 2]);
                AddEntry(zip, "images/1.gif", [1, 1, 1]);
            }

            return new EpubFixture(directory, path);
        }

        private static void AddEntry(CompressionZipArchive zip, string name, byte[] content)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
            using var stream = entry.Open();
            stream.Write(content);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
            catch
            {
                // Best effort cleanup for test artifacts.
            }
        }
    }
}
