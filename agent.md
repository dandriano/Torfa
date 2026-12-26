# Coding agent guide

This file provides repository orientation and collaboration guidance for coding agents working on Torfa. It is named `agent.md`, not the conventional auto-loaded `AGENTS.md`; explicitly direct future agents to read it when assigning repository work.

## Repository map

- `Program.cs` configures the ASP.NET Core app, cross-origin isolation headers, HTTP API, static files, and interactive Blazor Server rendering.
- `Components/Pages/Home.razor` implements the torrent source form, status display, video queue, native player, and playback lifecycle.
- `Core/TorrentSession.cs` owns the singleton MonoTorrent engine, active torrent, selected-file priorities, status, and range-capable stream views.
- `Core/TorrentSessionOptions.cs` and `appsettings.json` configure the torrent data directory.
- `wwwroot/playback.js` coordinates browser fallback playback; `wwwroot/ffmpegStreamWorker.js` adapts FFmpeg WebAssembly input and output; `wwwroot/ffmpeg/` contains the core binary and its license and provenance notices.
- `README.md` is the concise user-facing introduction and HTTP API reference. [`architecture.md`](architecture.md) describes the implemented system and its constraints. [`review.md`](review.md) is the implementation review record, including observations, unverified behavior, and known risks.

The project targets .NET 8 and references MonoTorrent and BlazorBlueprint components. The UI invokes the singleton session through dependency injection; browser media uses `/stream`, which also supports HTTP ranges. There is one active torrent per application process. Video recognition is extension-based, and the current browser fallback transcodes video without audio. Consult `architecture.md` and `review.md` before changing these boundaries or describing behavior as verified.

## Delegation

Delegate independent research, review, or GUI testing to subagents when a task has separable questions that can be answered in parallel. Give each agent a narrow question, the files or behavior to examine, and the relevant constraints. Ask for concrete findings, evidence, and unresolved questions. Do not delegate overlapping edits without assigning clear ownership.

The primary executor owns the implementation, integrates delegated findings, resolves conflicts, and updates repository documentation when behavior changes. Each agent chooses the verification appropriate to its own task and reports what it ran and what it could not verify; there is no repository-wide verification sequence prescribed here. Keep `review.md` as the implementation review record rather than creating a second review essay.

## Working guidance

- Describe current behavior from the code and distinguish it from behavior observed in a browser or other environment.
- Preserve the distinction between native media playback and the video-only FFmpeg fallback.
- Treat `wwwroot/ffmpeg/COPYING` and `wwwroot/ffmpeg/NOTICE.md` as part of the bundled decoder assets when changing or redistributing them.
- Keep the README focused on user-facing behavior and the HTTP API; place system design details in `architecture.md`.
