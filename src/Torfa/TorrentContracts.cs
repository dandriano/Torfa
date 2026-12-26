using System;
using System.Collections.Generic;
using System.IO;

namespace Torfa;

public sealed record StartMagnetRequest(string Magnet);

public sealed record SelectFileRequest(int Index);

public sealed record SystemMemoryStatus(long WorkingSetBytes);

public static class TorrentFileTypes
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".3gp", ".avi", ".m4v", ".mkv", ".mov", ".mp4", ".mpeg", ".mpg", ".ogv", ".ts", ".webm", ".wmv"
    };

    public static bool IsRecognizedVideo(string path) => VideoExtensions.Contains(System.IO.Path.GetExtension(path));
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
    public const long MaximumTorrentFileBytes = 16 * 1024 * 1024;
    public const string FriendlyStartError = "Could not start the torrent. Check the magnet link or torrent file and try again.";
}
