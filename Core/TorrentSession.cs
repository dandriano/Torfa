using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MonoTorrent;
using MonoTorrent.Client;

namespace Torfa.Core;

public sealed class TorrentSession : IAsyncDisposable
{
    public const long MaximumTorrentFileBytes = 16 * 1024 * 1024;
    public const string FriendlyStartError = "Could not start the torrent. Check the magnet link or torrent file and try again.";

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".3gp", ".avi", ".m4v", ".mkv", ".mov", ".mp4", ".mpeg", ".mpg", ".ogv", ".ts", ".webm", ".wmv"
    };

    private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
    private readonly ClientEngine _engine;
    private readonly string _downloadTo;
    private readonly ILogger<TorrentSession> _logger;
    private ActiveTorrent? _active;
    private bool _disposed;

    public TorrentSession(
        IHostEnvironment environment,
        IOptions<TorrentSessionOptions> options,
        ILogger<TorrentSession> logger)
    {
        _logger = logger;
        var configuredDataPath = options.Value.DataPath;
        var dataPath = Path.IsPathRooted(configuredDataPath)
            ? configuredDataPath
            : Path.Combine(environment.ContentRootPath, configuredDataPath);
        _downloadTo = Path.Combine(dataPath, "downloads");
        var cacheTo = Path.Combine(dataPath, "cache");
        Directory.CreateDirectory(_downloadTo);
        Directory.CreateDirectory(cacheTo);

        _engine = new ClientEngine(
            new EngineSettingsBuilder
            {
                CacheDirectory = cacheTo,
                AllowPortForwarding = false
            }.ToSettings()
        );
    }

    public async Task StartMagnetAsync(string magnet, CancellationToken ct = default)
    {
        MagnetLink magnetLink;
        try
        {
            magnetLink = MagnetLink.Parse(magnet);
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            throw new InvalidDataException("The magnet link is invalid.", exception);
        }

        await StartCoreAsync(() => _engine.AddStreamingAsync(magnetLink, _downloadTo), ct);
    }

    public async Task StartTorrentAsync(Stream torrentStream, CancellationToken ct = default)
    {
        // Blazor's browser upload stream is forward-only; MonoTorrent needs a seekable stream.
        using MemoryStream bufferedTorrent = new();
        byte[] buffer = new byte[81920];
        int bytesRead;
        while ((bytesRead = await torrentStream.ReadAsync(buffer.AsMemory(), ct)) != 0)
        {
            if (bufferedTorrent.Length + bytesRead > MaximumTorrentFileBytes)
                throw new InvalidDataException("The .torrent file must not exceed 16 MB.");

            await bufferedTorrent.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
        }

        bufferedTorrent.Position = 0;
        Torrent torrent;
        try
        {
            torrent = await Torrent.LoadAsync(bufferedTorrent);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Could not parse the uploaded .torrent file.");
            throw new InvalidDataException("The uploaded file is not a valid .torrent file.", exception);
        }

        if (torrent.Files.Count == 0)
            throw new InvalidDataException("The .torrent file does not contain any files.");

        await StartCoreAsync(() => _engine.AddStreamingAsync(torrent, _downloadTo), ct);
    }

    private async Task StartCoreAsync(Func<Task<TorrentManager>> addTorrent, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        TorrentManager? manager = null;
        ActiveTorrent? active = null;
        var stage = "stopping the previous torrent";
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await StopActiveCoreAsync();

            stage = "adding the torrent to the engine";
            manager = await addTorrent();
            active = new ActiveTorrent(manager);
            if (manager.HasMetadata)
            {
                stage = "selecting the default file";
                await ChooseDefaultFileAsync(active, ct);
            }

            _active = active;
            stage = "starting the torrent manager";
            await manager.StartAsync();

            if (!manager.HasMetadata)
                _ = FinishMetadataSetupAsync(active);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Torrent startup failed while {Stage}.", stage);
            if (active is not null && ReferenceEquals(_active, active))
                _active = null;
            var cleanupFailures = await CleanupTorrentAsync(manager, active?.Cancellation);
            LogCleanupFailures(cleanupFailures, "failed torrent start");
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task FinishMetadataSetupAsync(ActiveTorrent active)
    {
        try
        {
            await active.Manager.WaitForMetadataAsync(active.Cancellation.Token);
            await _gate.WaitAsync(active.Cancellation.Token);
            try
            {
                if (!ReferenceEquals(_active, active))
                    return;

                await ChooseDefaultFileAsync(active, active.Cancellation.Token);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException) when (active.Cancellation.IsCancellationRequested)
        {
            // A replacement or stop ended this metadata wait.
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not finish loading torrent metadata.");
            try
            {
                await _gate.WaitAsync();
                try
                {
                    if (ReferenceEquals(_active, active))
                        active.Error = "Torrent metadata could not be loaded.";
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (ObjectDisposedException)
            {
                // The service is shutting down.
            }
        }
    }

    private static async Task ChooseDefaultFileAsync(ActiveTorrent active, CancellationToken ct)
    {
        var files = active.Manager.Files;
        if (files.Count == 0)
            throw new InvalidDataException("Torrent metadata does not contain any files.");

        var videoIndexes = Enumerable.Range(0, files.Count)
            .Where(index => IsRecognizedVideo(files[index].Path))
            .ToArray();

        if (videoIndexes.Length == 1)
        {
            await SetSelectedFileCoreAsync(active, videoIndexes[0], ct);
            return;
        }

        foreach (ITorrentManagerFile file in files)
            await active.Manager.SetFilePriorityAsync(file, Priority.DoNotDownload);
    }

    private static async Task SetSelectedFileCoreAsync(ActiveTorrent active, int selectedIndex, CancellationToken ct)
    {
        var files = active.Manager.Files;
        if (selectedIndex < 0 || selectedIndex >= files.Count)
            throw new ArgumentOutOfRangeException(nameof(selectedIndex));

        for (int index = 0; index < files.Count; index++)
        {
            var priority = index == selectedIndex ? Priority.Normal : Priority.DoNotDownload;
            await active.Manager.SetFilePriorityAsync(files[index], priority);
        }

        active.SelectedFileIndex = selectedIndex;
        active.Error = null;
    }

    public async Task<bool> SelectFileAsync(int index, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_active is null || !_active.Manager.HasMetadata || index < 0 || index >= _active.Manager.Files.Count)
                return false;

            await DisposeStreamAsync(_active);
            await SetSelectedFileCoreAsync(_active, index, ct);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(Stream stream, string dest)?> OpenSelectedStreamAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_active is null || !_active.Manager.HasMetadata || _active.SelectedFileIndex is not int index)
                return null;

            if (_active.Manager.StreamProvider is null)
                throw new InvalidOperationException("The torrent engine did not create a streaming provider.");

            var file = _active.Manager.Files[index];
            if (_active.Stream is null || _active.StreamFileIndex != index)
            {
                await DisposeStreamAsync(_active);
                _active.Stream = await _active.Manager.StreamProvider.CreateStreamAsync(file, ct);
                _active.StreamFileIndex = index;
            }

            return (new TorrentRangeStream(_active, _active.Stream), file.Path);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TorrentSessionStatus> GetStatusAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var active = _active;
            if (active is null)
                return TorrentSessionStatus.Stopped;

            var manager = active.Manager;
            return new TorrentSessionStatus(
                Active: true,
                MetadataReady: manager.HasMetadata,
                Name: manager.Name,
                State: manager.State.ToString(),
                Progress: manager.PartialProgress,
                DownloadSpeedBytesPerSecond: manager.Monitor.DownloadRate,
                ConnectedPeers: manager.OpenConnections,
                SelectedFileIndex: active.SelectedFileIndex,
                Error: active.Error,
                Files: CreateFileList(active));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<TorrentFileInfo>> GetFilesAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return _active is null ? Array.Empty<TorrentFileInfo>() : CreateFileList(_active);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await StopActiveCoreAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopActiveCoreAsync()
    {
        var active = _active;
        if (active is null)
            return;

        _active = null;
        try
        {
            await DisposeStreamAsync(active);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Could not dispose the selected torrent stream before stopping.");
        }

        var cleanupFailures = await CleanupTorrentAsync(active.Manager, active.Cancellation);
        if (cleanupFailures.Count == 0)
            return;

        LogCleanupFailures(cleanupFailures.Skip(1), "torrent stop");
        ExceptionDispatchInfo.Capture(cleanupFailures[0].Exception).Throw();
    }

    private async Task<List<CleanupFailure>> CleanupTorrentAsync(
        TorrentManager? manager,
        CancellationTokenSource? cancellation)
    {
        var failures = new List<CleanupFailure>();

        if (cancellation is not null)
        {
            try
            {
                cancellation.Cancel();
            }
            catch (Exception exception)
            {
                failures.Add(new CleanupFailure("canceling torrent work", exception));
            }
        }

        if (manager is not null)
        {
            try
            {
                await manager.StopAsync();
            }
            catch (Exception exception)
            {
                failures.Add(new CleanupFailure("stopping the torrent manager", exception));
            }

            try
            {
                await _engine.RemoveAsync(manager);
            }
            catch (Exception exception)
            {
                failures.Add(new CleanupFailure("removing the torrent manager from the engine", exception));
            }
        }

        if (cancellation is not null)
        {
            try
            {
                cancellation.Dispose();
            }
            catch (Exception exception)
            {
                failures.Add(new CleanupFailure("disposing the torrent cancellation source", exception));
            }
        }

        return failures;
    }

    private void LogCleanupFailures(IEnumerable<CleanupFailure> failures, string context)
    {
        foreach (var failure in failures)
            _logger.LogWarning(failure.Exception, "Could not complete {CleanupStep} during {CleanupContext}.", failure.Step, context);
    }

    public static bool IsRecognizedVideo(string path)
    {
        return VideoExtensions.Contains(Path.GetExtension(path));
    }

    private static TorrentFileInfo[] CreateFileList(ActiveTorrent active)
    {
        if (!active.Manager.HasMetadata)
            return Array.Empty<TorrentFileInfo>();

        return active.Manager.Files
            .Select((file, index) => new TorrentFileInfo(
                Index: index,
                Path: file.Path,
                Length: file.Length,
                Selected: active.SelectedFileIndex == index))
            .ToArray();
    }

    private static async Task DisposeStreamAsync(ActiveTorrent active)
    {
        await active.StreamIoGate.WaitAsync();
        try
        {
            Stream? stream = active.Stream;
            active.Stream = null;
            active.StreamFileIndex = null;
            if (stream is not null)
                await stream.DisposeAsync();
        }
        finally
        {
            active.StreamIoGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        Exception? failure = null;
        try
        {
            if (_disposed)
                return;

            try
            {
                await StopActiveCoreAsync();
            }
            catch (Exception exception)
            {
                failure = exception;
            }

            _disposed = true;
            try
            {
                _engine.Dispose();
            }
            catch (Exception exception)
            {
                if (failure is null)
                    failure = exception;
                else
                    _logger.LogWarning(exception, "Could not dispose the torrent engine during session shutdown.");
            }
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class ActiveTorrent
    {
        public ActiveTorrent(TorrentManager manager)
        {
            Manager = manager;
        }

        public TorrentManager Manager { get; }
        public CancellationTokenSource Cancellation { get; } = new();
        public SemaphoreSlim StreamIoGate { get; } = new(1, 1);
        public Stream? Stream { get; set; }
        public int? StreamFileIndex { get; set; }
        public int? SelectedFileIndex { get; set; }
        public string? Error { get; set; }
    }

    private sealed class TorrentRangeStream : Stream
    {
        private readonly ActiveTorrent _active;
        private readonly Stream _stream;
        private long _position;
        private bool _disposed;

        public TorrentRangeStream(ActiveTorrent active, Stream stream)
        {
            _active = active;
            _stream = stream;
        }

        public override bool CanRead => !_disposed && _stream.CanRead;
        public override bool CanSeek => !_disposed && _stream.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _stream.Length;

        public override long Position
        {
            get => _position;
            set
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (value < 0 || value > Length)
                    throw new ArgumentOutOfRangeException(nameof(value));
                _position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await _active.StreamIoGate.WaitAsync(cancellationToken);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _stream.Position = _position;
                int bytesRead = await _stream.ReadAsync(buffer, cancellationToken);
                _position += bytesRead;
                return bytesRead;
            }
            finally
            {
                _active.StreamIoGate.Release();
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(_position + offset),
                SeekOrigin.End => checked(Length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (position < 0 || position > Length)
                throw new IOException("The requested position is outside the torrent file.");
            _position = position;
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed record CleanupFailure(string Step, Exception Exception);
}

public sealed record TorrentFileInfo(int Index, string Path, long Length, bool Selected);

public sealed record TorrentSessionStatus(
    bool Active,
    bool MetadataReady,
    string? Name,
    string State,
    double Progress,
    long DownloadSpeedBytesPerSecond,
    int ConnectedPeers,
    int? SelectedFileIndex,
    string? Error,
    IReadOnlyList<TorrentFileInfo> Files)
{
    public static TorrentSessionStatus Stopped { get; } = new(
        Active: false,
        MetadataReady: false,
        Name: null,
        State: "Stopped",
        Progress: 0,
        DownloadSpeedBytesPerSecond: 0,
        ConnectedPeers: 0,
        SelectedFileIndex: null,
        Error: null,
        Files: Array.Empty<TorrentFileInfo>());
}
