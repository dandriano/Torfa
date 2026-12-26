# Torfa architecture

Torfa is a single-process ASP.NET Core and Blazor Server application. The Blazor page manages a torrent and playback queue; `TorrentSession` owns the in-process MonoTorrent engine; `/stream` exposes the selected file as a seekable HTTP response.

## Components

```mermaid
flowchart LR
    Browser[Browser]
    Home[Blazor Server UI<br/>Home.razor]
    API[ASP.NET Core endpoints<br/>Program.cs]
    Session[TorrentSession singleton]
    Engine[MonoTorrent ClientEngine]
    Native[Native HTML video]
    JS[playback.js]
    Worker[FFmpeg WebAssembly worker]
    Core[Bundled FFmpeg core<br/>JS + WASM]
    MSE[MediaSource<br/>VP8 WebM]

    Browser <-->|Blazor Server circuit| Home
    Home -->|DI calls: start, select, status, stop| Session
    Browser -->|REST API requests| API
    API -->|session operations| Session
    Session --> Engine
    Native -->|GET /stream, byte ranges| API
    JS -->|GET /stream, byte ranges| API
    JS --> Worker
    Worker --> Core
    Worker -->|video segments| MSE
    MSE --> Native
    API --> Session
```

`Home.razor` is the interactive page. It calls the registered singleton `TorrentSession` through dependency injection for torrent actions and one-second status polling. The HTTP API exposes the same session operations for external clients. Browser media requests go through the HTTP endpoint and do not call the session directly.

`TorrentSession` owns one MonoTorrent `ClientEngine` and at most one active `TorrentManager`. Starting a magnet link or uploaded `.torrent` stops and replaces the current manager. Uploaded torrent files are buffered and limited to 16 MB. Torrent data and cache are written under the configured `TorrentSessionOptions:DataPath` (default `data`), in `downloads` and `cache` subdirectories.

When metadata becomes available, the session recognizes video files by extension only: `.3gp`, `.avi`, `.m4v`, `.mkv`, `.mov`, `.mp4`, `.mpeg`, `.mpg`, `.ogv`, `.ts`, `.webm`, and `.wmv`. It does not inspect container contents or codecs. A single recognized video is selected automatically; with multiple videos, the page presents a queue in torrent order and waits for a choice. Queue edits live in the page and are not persisted. Selecting a file gives it download priority and disables priority for other files.

## Playback and data flow

```mermaid
flowchart TD
    Start[Play selected file] --> Native[Browser plays /stream natively]
    Native -->|Supported| Playing[Native playback]
    Native -->|Media error| Check{Fallback prerequisites available?}
    Check -->|No| Error[Report playback error]
    Check -->|Yes| Load[Load FFmpeg WebAssembly worker on demand]
    Load --> Range[Worker requests byte ranges from /stream]
    Range --> Decode[FFmpeg reads source ranges and transcodes video]
    Decode --> VP8[VP8 WebM video segments]
    VP8 --> Buffer[Append segments to MediaSource]
    Buffer --> PlayingFallback[Fallback playback]
    Playing --> Seek{User seeks}
    PlayingFallback --> Seek
    Seek -->|Within buffered data| Continue[Continue playback]
    Seek -->|Outside buffered data| Restart[Stop worker and restart decoding at target time]
    Restart --> Range
    Continue --> Playing
    Continue --> PlayingFallback
```

The native `<video>` element points to `/stream`; ASP.NET Core enables range processing so the browser can request portions of the selected torrent file, including for native seeking. The session wraps MonoTorrent's streaming provider in per-response position views and serializes reads against its shared underlying stream.

If native playback reports an error, `playback.js` starts a worker that loads the bundled `@ffmpeg/core` assets on demand. The worker requests source bytes from `/stream`, transcodes the first video stream to scaled VP8 WebM, and sends output to a `MediaSource` buffer. The current fallback is video-only (`-an`): it has no audio. A seek within already buffered media continues normally; a seek outside the buffer stops and restarts decoding at the requested time.

The worker uses `SharedArrayBuffer`, so `Program.cs` sets `Cross-Origin-Opener-Policy: same-origin` and `Cross-Origin-Embedder-Policy: require-corp` on responses. Fallback playback requires a secure browser context (HTTPS or localhost), `SharedArrayBuffer`, and MediaSource support for VP8 WebM. Native playback can still work in browsers that do not meet the fallback requirements.

## Extension points and constraints

- **Torrent sources and endpoints:** `/start` accepts a magnet link as JSON or a `.torrent` upload as multipart form data. `/status`, `/files`, `/select`, `/stream`, `/stop`, and `/healthz` are mapped in `Program.cs`. The engine is in-process and the app supports one active torrent; it does not connect to WebRTC-only peers.
- **Video selection:** add or remove extensions in `TorrentSession`'s recognized-video set and keep the `/stream` content-type mappings in `Program.cs` aligned. Extension recognition is not a codec compatibility check.
- **Playback fallback:** `playback.js` coordinates MediaSource, range fetches, and seeking; `ffmpegStreamWorker.js` installs the range-backed FFmpeg input and MediaSource output bridge. The worker currently maps only the first video stream and omits audio.
- **Decoder distribution:** the bundled `@ffmpeg/core` 0.12.10 is identified as GPL-2.0-or-later. Its license text and provenance are in [`wwwroot/ffmpeg/COPYING`](wwwroot/ffmpeg/COPYING) and [`wwwroot/ffmpeg/NOTICE.md`](wwwroot/ffmpeg/NOTICE.md). `review.md` records that no legal review of redistribution obligations was performed.

## Known limitations recorded in the review

[`review.md`](review.md) is the implementation review record. It notes that the fallback checks the returned `Content-Range` start but not the end or total length, so inconsistent or unexpectedly short range responses may be treated as short reads. It also records an observed lifecycle risk: concurrent reselection can dispose the shared stream during an in-flight range read, and a native video error racing with stop or replacement could start fallback against a cleared session. The latter race was not reproduced in the browser. These are current limitations, not guarantees of safe concurrent replacement.

The review also leaves incomplete-torrent seeking, multi-video queue interactions, more container and codec combinations, and published-deployment static asset behavior unverified. Native playback was observed and earlier fallback tests confirmed VP8 playback and seeking with a completed sample torrent; those observations do not establish support for every recognized extension or codec.
