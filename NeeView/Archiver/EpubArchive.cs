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
        private readonly object _lifecycleLock = new();
        private readonly ManualResetEventSlim _noActiveOperations = new(true);
        private Dictionary<string, long>? _zipEntries;
        private int _activeOperations;
        private bool _disposeStarted;

        public EpubArchive(string path, ArchiveEntry? source, ArchiveHint archiveHint)
            : base(path, source, archiveHint)
        {
        }

        public override string ToString() => "Epub";
        public override bool IsSupported() => true;

        protected override async Task<List<ArchiveEntry>> GetEntriesInnerAsync(bool decrypt, CancellationToken token)
        {
            EnterOperation();
            try
            {
                try
                {
                    return await GetEntriesByEpubAsync(token);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (EpubReaderException ex)
                {
                    Debug.WriteLine($"EpubArchive: EPUB parsing failed, fallback ZIP\n{ex}");
                    return await GetEntriesByZipAsync(token);
                }
                catch (InvalidDataException ex)
                {
                    Debug.WriteLine($"EpubArchive: EPUB ZIP parsing failed, fallback ZIP\n{ex}");
                    return await GetEntriesByZipAsync(token);
                }
            }
            finally
            {
                ExitOperation();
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

            foreach (var img in images.OrderBy(i => i.Key, NaturalSort.Comparer))
            {
                token.ThrowIfCancellationRequested();

                list.Add(new ArchiveEntry(this)
                {
                    IsValid = true,
                    Id = id++,
                    RawEntryName = img.Key,
                    Length = bookRef.EpubFile.GetEntry(img.FilePath)?.Length ?? 0,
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
                    Task<EpubBookRef>? openTask = null;
                    try
                    {
                        fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        openTask = EpubReader.OpenBookAsync(fs);
                        var bookRef = await openTask.WaitAsync(token);
                        try
                        {
                            token.ThrowIfCancellationRequested();
                            _bookRef = bookRef;
                        }
                        catch
                        {
                            bookRef.Dispose();
                            throw;
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested && openTask is not null)
                    {
                        try
                        {
                            (await openTask.ConfigureAwait(false)).Dispose();
                        }
                        catch
                        {
                            fs?.Dispose();
                        }

                        throw;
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
                if (_zipEntries != null)
                    return _zipEntries.OrderBy(e => e.Key, NaturalSort.Comparer).Select((entry, index) => new ArchiveEntry(this)
                    {
                        Id = index,
                        RawEntryName = entry.Key,
                        IsValid = true,
                        Length = entry.Value,
                        CreationTime = CreationTime,
                        LastWriteTime = LastWriteTime
                    }).ToList();

                using var zip = ZipFile.OpenRead(Path);
                var zipEntries = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var entry in zip.Entries)
                {
                    if (IsImageFile(entry.FullName) && !HasPathTraversal(entry.FullName))
                    {
                        zipEntries.TryAdd(entry.FullName, entry.Length);
                    }
                }

                _zipEntries = zipEntries;

                int id = 0;
                var list = new List<ArchiveEntry>();
                foreach (var entry in _zipEntries.OrderBy(e => e.Key, NaturalSort.Comparer))
                {
                    token.ThrowIfCancellationRequested();
                    list.Add(new ArchiveEntry(this)
                    {
                        Id = id++,
                        RawEntryName = entry.Key,
                        IsValid = true,
                        Length = entry.Value,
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
            EnterOperation();
            var operationTransferred = false;
            try
            {
                token.ThrowIfCancellationRequested();

                if (_zipEntries != null && _zipEntries.ContainsKey(entry.RawEntryName))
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
                            return new OperationStream(ms, ExitOperation);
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
                var fileRef = bookRef.Content.Images.Local
                    .FirstOrDefault(f => string.Equals(f.Key, entry.RawEntryName, StringComparison.Ordinal));

                if (fileRef == null)
                {
                    throw new FileNotFoundException(entry.RawEntryName);
                }

                var streamTask = fileRef.GetContentStreamAsync();
                Stream stream;
                try
                {
                    stream = await streamTask.WaitAsync(token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    operationTransferred = true;
                    _ = DisposeCanceledStreamAsync(streamTask, ExitOperation);
                    throw;
                }
                try
                {
                    token.ThrowIfCancellationRequested();
                    return new OperationStream(stream, ExitOperation);
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            }
            catch
            {
                if (!operationTransferred)
                {
                    ExitOperation();
                }
                throw;
            }
        }

        private static async Task DisposeCanceledStreamAsync(Task<Stream> streamTask, Action releaseOperation)
        {
            try
            {
                (await streamTask.ConfigureAwait(false)).Dispose();
            }
            catch
            {
                // The failed task has no stream to release.
            }
            finally
            {
                releaseOperation();
            }
        }

        private static bool IsImageFile(string name)
        {
            return name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasPathTraversal(string path)
        {
            return path.Split('/', '\\').Any(seg => seg == "..");
        }

        protected override async Task ExtractToFileInnerAsync(ArchiveEntry entry, string exportFileName, bool isOverwrite, CancellationToken token)
        {
            FileIO.CheckOverwrite(exportFileName, isOverwrite);

            using var input = await OpenStreamInnerAsync(entry, decrypt: false, token);
            await using var output = new FileStream(exportFileName, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await input.CopyToAsync(output, token);
            await output.FlushAsync(token);
            await WriteZoneIdentifierAsync(exportFileName, token);
        }

        public override bool CanRealize(ArchiveEntry entry) => !entry.IsDirectory;

        protected override void Dispose(bool disposing)
        {
            if (!disposing)
            {
                base.Dispose(disposing);
                return;
            }

            lock (_lifecycleLock)
            {
                if (_disposeStarted)
                    return;

                _disposeStarted = true;
            }

            _noActiveOperations.Wait();

            _bookRef?.Dispose();
            _bookRef = null;
            _bookLock.Dispose();
            _zipLock.Dispose();
            _noActiveOperations.Dispose();

            base.Dispose(disposing);
        }

        private void EnterOperation()
        {
            lock (_lifecycleLock)
            {
                if (_disposeStarted)
                    throw new ObjectDisposedException(nameof(EpubArchive));

                if (_activeOperations++ == 0)
                    _noActiveOperations.Reset();
            }
        }

        private void ExitOperation()
        {
            lock (_lifecycleLock)
            {
                if (--_activeOperations == 0)
                    _noActiveOperations.Set();
            }
        }

        private sealed class OperationStream : Stream
        {
            private readonly Stream _inner;
            private readonly Action _release;
            private int _released;

            public OperationStream(Stream inner, Action release)
            {
                _inner = inner;
                _release = release;
            }

            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => _inner.CanWrite;
            public override long Length => _inner.Length;
            public override long Position { get => _inner.Position; set => _inner.Position = value; }
            public override void Flush() => _inner.Flush();
            public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override int Read(Span<byte> buffer) => _inner.Read(buffer);
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _inner.ReadAsync(buffer, offset, count, cancellationToken);
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
            public override void SetLength(long value) => _inner.SetLength(value);
            public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
            public override void Write(ReadOnlySpan<byte> buffer) => _inner.Write(buffer);
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _inner.WriteAsync(buffer, offset, count, cancellationToken);
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _inner.WriteAsync(buffer, cancellationToken);

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    try
                    {
                        _inner.Dispose();
                    }
                    finally
                    {
                        Release();
                    }
                }

                base.Dispose(disposing);
            }

            public override async ValueTask DisposeAsync()
            {
                try
                {
                    await _inner.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    Release();
                }

                GC.SuppressFinalize(this);
            }

            private void Release()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                    _release();
            }
        }
    }
}
