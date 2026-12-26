using System;

namespace Torfa.Api.Core;

public sealed class TorrentSessionOptions
{
    private int _streamingWindowPieces = 15;

    public string DataPath { get; set; } = "data";

    public int StreamingWindow
    {
        get => _streamingWindowPieces;
        set => _streamingWindowPieces = value > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), "The streaming window must include at least one piece.");
    }
}
