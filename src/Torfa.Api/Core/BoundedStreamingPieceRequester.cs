using System;
using MonoTorrent;
using MonoTorrent.PiecePicking;

namespace Torfa.Api.Core;

/// <summary>
/// Keeps MonoTorrent's normal streaming prioritisation inside a forward window
/// for the file and position currently being read.
/// </summary>
internal sealed class BoundedStreamingPieceRequester : IPieceRequester, IStreamingPieceRequester
{
    private readonly int _windowPieces;
    private readonly object _positionLock = new object();
    private readonly StreamingPieceRequester _inner = new StreamingPieceRequester();
    private IPieceRequesterData? _torrentData;
    private ITorrentManagerFile? _file;
    private long _position;
    private bool _initialized;

    public BoundedStreamingPieceRequester(int windowPieces)
    {
        if (windowPieces <= 0)
            throw new ArgumentOutOfRangeException(nameof(windowPieces));

        _windowPieces = windowPieces;
    }

    public void Initialise(
        IPieceRequesterData torrentData,
        IMessageEnqueuer enqueuer,
        ReadOnlySpan<ReadOnlyBitField> ignorableBitfields)
    {
        lock (_positionLock)
        {
            _torrentData = torrentData;
            _initialized = false;
        }

        _inner.Initialise(torrentData, enqueuer, ignorableBitfields);

        ITorrentManagerFile? file;
        long position;
        lock (_positionLock)
        {
            _initialized = true;
            file = _file;
            position = _position;
        }

        if (file is not null)
            _inner.SeekToPosition(file, position);
    }

    public void SeekToPosition(ITorrentManagerFile file, long position)
    {
        bool initialized;
        lock (_positionLock)
        {
            _file = file;
            _position = position;
            initialized = _initialized;
        }

        // MonoTorrent cancels pending requests from the old stream position here.
        if (initialized)
            _inner.SeekToPosition(file, position);
    }

    public void ReadToPosition(ITorrentManagerFile file, long position)
    {
        bool initialized;
        lock (_positionLock)
        {
            _file = file;
            _position = position;
            initialized = _initialized;
        }

        if (initialized)
            _inner.ReadToPosition(file, position);
    }

    public bool InEndgameMode => _inner.InEndgameMode;

    public void AddRequests(ReadOnlySpan<(IRequester Peer, ReadOnlyBitField Available)> peers)
    {
        var boundedPeers = new (IRequester Peer, ReadOnlyBitField Available)[peers.Length];
        for (int index = 0; index < peers.Length; index++)
            boundedPeers[index] = (peers[index].Peer, Bound(peers[index].Available));

        _inner.AddRequests(boundedPeers);
    }

    public void AddRequests(
        IRequester peer,
        ReadOnlyBitField available,
        ReadOnlySpan<ReadOnlyBitField> otherAvailable)
    {
        var boundedOthers = new ReadOnlyBitField[otherAvailable.Length];
        for (int index = 0; index < otherAvailable.Length; index++)
            boundedOthers[index] = Bound(otherAvailable[index]);

        _inner.AddRequests(peer, Bound(available), boundedOthers);
    }

    public bool IsInteresting(IRequester peer, ReadOnlyBitField bitfield) =>
        _inner.IsInteresting(peer, Bound(bitfield));

    public bool ValidatePiece(
        IRequester peer,
        PieceSegment pieceSegment,
        out bool pieceComplete,
        System.Collections.Generic.HashSet<IRequester> peersInvolved) =>
        _inner.ValidatePiece(peer, pieceSegment, out pieceComplete, peersInvolved);

    public void CancelRequests(IRequester peer, int startIndex, int endIndex) =>
        _inner.CancelRequests(peer, startIndex, endIndex);

    public void RequestRejected(IRequester peer, PieceSegment pieceSegment) =>
        _inner.RequestRejected(peer, pieceSegment);

    public int CurrentRequestCount() => _inner.CurrentRequestCount();

    private ReadOnlyBitField Bound(ReadOnlyBitField available)
    {
        IPieceRequesterData? torrentData;
        ITorrentManagerFile? file;
        long position;
        lock (_positionLock)
        {
            torrentData = _torrentData;
            file = _file;
            position = _position;
        }

        var bounded = new BitField(available.Length).SetAll(false);
        if (torrentData is null || file is null || file.Length <= 0 || available.Length == 0)
            return bounded;

        int firstFilePiece = torrentData.ByteOffsetToPieceIndex(file.OffsetInTorrent);
        int lastFilePiece = torrentData.ByteOffsetToPieceIndex(file.OffsetInTorrent + file.Length - 1);
        int currentPiece = torrentData.ByteOffsetToPieceIndex(
            file.OffsetInTorrent + Math.Clamp(position, 0, file.Length - 1));

        int firstPiece = Math.Max(0, Math.Max(firstFilePiece, currentPiece));
        int lastPiece = (int)Math.Min(
            Math.Min(available.Length - 1L, lastFilePiece),
            (long)currentPiece + _windowPieces - 1);

        for (int piece = firstPiece; piece <= lastPiece; piece++)
            if (available[piece])
                bounded.Set(piece, true);

        return bounded;
    }
}
