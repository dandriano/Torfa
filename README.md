# Torfa

For the system design and implementation constraints, see [architecture.md](architecture.md). Repository orientation and coding-agent guidance are in [agent.md](agent.md).

## HTTP API

- `GET /healthz` — liveness response.
- `POST /start` — start a torrent. Send JSON `{ "magnet": "magnet:?…" }`, or multipart form data with a `.torrent` file in the `torrent` field. Returns `202 Accepted`.
- `GET /status` — metadata readiness, torrent state, download progress, peers, selected file, and file list.
- `GET /files` — torrent files with their indices and selection state.
- `POST /select` — select a file with JSON `{ "index": 0 }`.
- `GET /stream` — stream the selected file with HTTP byte range support for seeking.
- `POST /stop` — stop the active torrent.

The UI recognizes videos by filename extension (`.3gp`, `.avi`, `.m4v`, `.mkv`, `.mov`, `.mp4`, `.mpeg`, `.mpg`, `.ogv`, `.ts`, `.webm`, and `.wmv`); it does not inspect media contents. A torrent with exactly one recognized video selects it automatically. With no recognized videos, playback is unavailable. With multiple recognized videos, the UI shows a queue in torrent metadata order and waits for a click to begin. Queue entries can be reordered by dragging or with the move buttons, and removed. Playback continues through later queue entries and stops at the end or after a playback error. Queue edits are limited to the current page and torrent; reloading restores metadata order. Only the currently selected file is given download priority. Starting another torrent replaces the active session.

Native browser playback is attempted first. If it fails, a local FFmpeg WebAssembly worker reads requested byte ranges from `/stream` and transcodes video to scaled, video-only VP8 WebM for MediaSource playback. Audio is omitted from fallback playback. It loads the 31 MB WebAssembly binary only when needed. Seeking outside the buffered range restarts the worker at the requested time; changing files, stopping, or leaving the page aborts reads and terminates it. The worker needs `SharedArrayBuffer`, so the app serves the `Cross-Origin-Opener-Policy: same-origin` and `Cross-Origin-Embedder-Policy: require-corp` headers. The fallback requires a secure browser context (HTTPS, or localhost) and a browser with VP8 WebM MediaSource support.

The bundled decoder is `@ffmpeg/core` 0.12.10 from [ffmpeg.wasm](https://github.com/ffmpegwasm/ffmpeg.wasm), licensed GPL-2.0-or-later. Its license is in [wwwroot/ffmpeg/COPYING](wwwroot/ffmpeg/COPYING); package and upstream details are in [wwwroot/ffmpeg/NOTICE.md](wwwroot/ffmpeg/NOTICE.md). Review the decoder's license and distribution obligations before redistributing the app.

## Scope

The app uses MonoTorrent in-process. It supports standard BitTorrent peers and does not connect to WebRTC-only peers. The first version has one active torrent and no database, subtitles, casting, or dashboard.
