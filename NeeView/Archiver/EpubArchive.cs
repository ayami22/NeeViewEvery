using VersOne.Epub;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NeeView
{
    public class EpubArchive : Archive
    {
        private volatile EpubBookRef? _bookRef;
        private readonly SemaphoreSlim _bookLock = new(1, 1);
        private readonly SemaphoreSlim _zipLock = new(1, 1);
        private HashSet<string>? _zipEntries;

        public EpubArchive(string path, ArchiveEntry? source, ArchiveHint archiveHint)
            : base(path, source, archiveHint)
        {
        }

        public override string ToString() => "Epub";
        public override bool IsSupported() => true;

        protected override async Task<List<ArchiveEntry>> GetEntriesInnerAsync(bool decrypt, CancellationToken token)
        {
            try
            {
                return await GetEntriesByEpubAsync(token);
            }
            catch (NotSupportedException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"EpubArchive: VersOne lazy-load failed, fallback ZIP\n{ex}");
                return await GetEntriesByZipAsync(token);
            }
        }

        private async Task<List<ArchiveEntry>> GetEntriesByEpubAsync(CancellationToken token)
        {
            var bookRef = await LoadBookRefAsync(token);

            var images = bookRef.Content?.Images?.Local;
            if (images == null || images.Count == 0)
                return new List<ArchiveEntry>();

            var list = new List<ArchiveEntry>();
            int id = 0;

            foreach (var img in images.OrderBy(i => i.Key, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();

                list.Add(new ArchiveEntry(this)
                {
                    IsValid = true,
                    Id = id++,
                    RawEntryName = img.Key,
                    Length = 0,
                    CreationTime = CreationTime,
                    LastWriteTime = LastWriteTime
                });
            }

            return list;
        }

        private async Task<EpubBookRef> LoadBookRefAsync(CancellationToken token)
        {
            if (_bookRef != null)
                return _bookRef;

            await _bookLock.WaitAsync(token);
            try
            {
                if (_bookRef == null)
                {
                    FileStream? fs = null;
                    try
                    {
                        fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        _bookRef = await EpubReader.OpenBookAsync(fs);
                    }
                    catch
                    {
                        fs?.Dispose();
                        throw;
                    }
                }
                return _bookRef;
            }
            finally
            {
                _bookLock.Release();
            }
        }

        private async Task<List<ArchiveEntry>> GetEntriesByZipAsync(CancellationToken token)
        {
            await _zipLock.WaitAsync(token);
            try
            {
                if (_zipEntries != null && _zipEntries.Count > 0)
                    return _zipEntries.Select((name, index) => new ArchiveEntry(this)
                    {
                        Id = index,
                        RawEntryName = name,
                        IsValid = true,
                        Length = 0,
                        CreationTime = CreationTime,
                        LastWriteTime = LastWriteTime
                    }).ToList();

                using var zip = ZipFile.OpenRead(Path);
                _zipEntries = new HashSet<string>(zip.Entries
                    .Where(e => IsImageFile(e.FullName) && !HasPathTraversal(e.FullName))
                    .Select(e => e.FullName));

                int id = 0;
                var list = new List<ArchiveEntry>();
                foreach (var name in _zipEntries.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                {
                    token.ThrowIfCancellationRequested();
                    list.Add(new ArchiveEntry(this)
                    {
                        Id = id++,
                        RawEntryName = name,
                        IsValid = true,
                        Length = 0,
                        CreationTime = CreationTime,
                        LastWriteTime = LastWriteTime
                    });
                }
                return list;
            }
            finally
            {
                _zipLock.Release();
            }
        }

        protected override async Task<Stream> OpenStreamInnerAsync(ArchiveEntry entry, bool decrypt, CancellationToken token)
        {
            if (_zipEntries != null && _zipEntries.Contains(entry.RawEntryName))
            {
                await _zipLock.WaitAsync(token);
                try
                {
                    using var zip = ZipFile.OpenRead(Path);
                    var zipEntry = zip.GetEntry(entry.RawEntryName)
                        ?? throw new FileNotFoundException(entry.RawEntryName);

                    var ms = new MemoryStream();
                    try
                    {
                        using var s = zipEntry.Open();
                        await s.CopyToAsync(ms, token);
                        ms.Position = 0;
                        return ms;
                    }
                    catch
                    {
                        ms.Dispose();
                        throw;
                    }
                }
                finally
                {
                    _zipLock.Release();
                }
            }

            var bookRef = await LoadBookRefAsync(token);
            var fileRef = bookRef.Content?.Images?.Local?
                .FirstOrDefault(f => string.Equals(f.Key, entry.RawEntryName, StringComparison.OrdinalIgnoreCase));

            if (fileRef == null)
                throw new FileNotFoundException(entry.RawEntryName);

            return await fileRef.GetContentStreamAsync();
        }

        private static bool IsImageFile(string name)
        {
            return name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasPathTraversal(string path)
        {
            return path.Split('/', '\\').Any(seg => seg == "..");
        }

        protected override Task ExtractToFileInnerAsync(ArchiveEntry entry, string exportFileName, bool isOverwrite, CancellationToken token)
        {
            throw new NotSupportedException("Use stream extraction for EPUB images.");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _bookRef?.Dispose();
                _bookRef = null;
                _bookLock.Dispose();
                _zipLock.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
