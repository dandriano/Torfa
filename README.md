# Torfa

## HTTP API

- `GET /healthz` — liveness response.
- `POST /start` — start a torrent. Send JSON `{ "magnet": "magnet:?…" }`, or multipart form data with a `.torrent` file in the `torrent` field. Returns `202 Accepted`.
- `GET /status` — metadata readiness, torrent state, download progress, peers, selected file, and file list.
- `GET /files` — torrent files with their indices and selection state.
- `POST /select` — select a file with JSON `{ "index": 0 }`.
- `GET /stream` — stream the selected file with HTTP byte range support for seeking.
- `POST /stop` — stop the active torrent.

The UI recognizes videos by filename extension (`.3gp`, `.avi`, `.m4v`, `.mkv`, `.mov`, `.mp4`, `.mpeg`, `.mpg`, `.ogv`, `.ts`, `.webm`, and `.wmv`); it does not inspect media contents. A torrent with exactly one recognized video selects it automatically. With no recognized videos, playback is unavailable. With multiple recognized videos, the UI shows a queue in torrent metadata order and waits for a click to begin. Queue entries can be reordered by dragging or with the move buttons, and removed. Playback continues through later queue entries and stops at the end or after a playback error. Queue edits are limited to the current page and torrent; reloading restores metadata order. Only the currently selected file is given download priority. Starting another torrent replaces the active session.

## Scope

The app uses MonoTorrent in-process. It supports standard BitTorrent peers and does not connect to WebRTC-only peers. The first version has one active torrent and no database, subtitles, casting, or dashboard.
