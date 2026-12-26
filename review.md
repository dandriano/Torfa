# Implementation review

## Assessment

The native player is tried first. The fallback uses an FFmpeg WebAssembly worker, requests byte ranges from `/stream`, writes VP8 WebM into MediaSource, and restarts decoding when the user seeks outside buffered media. The fallback currently emits video only; audio is omitted. Under the approved review plan, that is an incomplete requirement and a blocker until audio is supported or the requirement is explicitly changed.

Static review found the main range and cleanup paths in place. The fallback checks that the returned `Content-Range` starts at the requested byte, but does not verify the returned end or total length ([`playback.js`](wwwroot/playback.js#L160)). Unexpectedly short or inconsistent partial responses could be handled as short reads rather than reported clearly. The torrent stream gives each response its own position and serializes reads on the shared MonoTorrent stream ([`TorrentSession.cs`](Core/TorrentSession.cs#L503)).

## Checks and outcomes

### Current live server and stale request investigation

- Before starting a torrent, `GET /status` reported `Stopped`, no selected file, and an empty file list. A ranged `GET /stream` returned HTTP 404 with `No video file is selected. Start a torrent and wait for its metadata.` This is the expected response for that backend state ([`Program.cs`](Program.cs#L99), [`TorrentSession.cs`](Core/TorrentSession.cs#L245)).
- Started the root `tr.torrent` on 2026-12-25. It contains one 1,544,864,614-byte MKV, automatically selected as file index 0. Firefox displayed the selected filename, `Streaming`, a `Playing` queue entry, and moving video frames while the torrent was incomplete (the page showed 50.2%; later `/status` reported 74.5%). At the same time, `/status` reported the same filename and selected index. Ranged requests for bytes `0-1023` and `5000000-5001023` returned HTTP 206 with matching `Content-Range` headers.
- Stopped the active session through `POST /stop`. The endpoint returned stopped status; a following `/status` showed no active or selected file, and ranged `/stream` returned the expected 404. Firefox’s page updated to `Stopped` and returned to the source form. The browser did not show a new stale fallback request during this stop check, so the timing behind the original report remains unconfirmed.
- Restarted the same torrent after the stop check. The page returned to `Playing` and displayed video again while `/status` showed the same selected file and 86.3% progress; a fresh ranged request returned 206. At the final check, the live server remained active and downloading at 95.0%, with file index 0 selected.
- The browser console showed `Security Error: Content at http://127.0.0.1:8881/ may not load or link to file:///` during playback. Video continued rendering; the source of this console error was not determined.
- A separate manual probe issued `/select?idx=0` concurrently with a ranged `/stream` request. The stream response failed with HTTP 500 and `ObjectDisposedException: LocalStream` in `TorrentRangeStream.ReadAsync` at [`TorrentSession.cs`](Core/TorrentSession.cs#L546). Repeating the normal select-then-stream order returned 200 from selection and 206 from the range request. The concurrent API sequence can dispose the shared stream while a response is reading; it is not the page’s normal initial-play order, but reselection during active reads remains a lifecycle risk.
- Lifecycle review found that the UI calls `StopFallbackAsync` before stopping or replacing a torrent, and fallback cleanup aborts its active range fetch ([`Home.razor`](Components/Pages/Home.razor#L454), [`playback.js`](wwwroot/playback.js#L30)). A plausible race remains: the native `<video>` element also points directly at `/stream` ([`Home.razor`](Components/Pages/Home.razor#L131)); its error handler can start fallback while a stop or replacement is underway, does not check `busy`, and the selected file is cleared after asynchronous stop completes ([`Home.razor`](Components/Pages/Home.razor#L370), [`Home.razor`](Components/Pages/Home.razor#L454)). An already dispatched request can also reach the endpoint after session clear. This is code-supported but was not reproduced in the browser.

### Passed

- `dotnet build Torfa.sln --no-restore` succeeded with zero warnings and zero errors.
- `git diff --check` passed.
- The isolated local app returned HTTP 200 from `/healthz`. Its response included `Cross-Origin-Opener-Policy: same-origin` and `Cross-Origin-Embedder-Policy: require-corp`.
- Firefox playback from the root MKV was visibly working while the torrent was incomplete. The page’s selected file matched `/status`, and ranged streaming returned valid 206 responses.
- An earlier Firefox run, recorded before this review, played native media from the completed, seeding single-video MKV torrent. Forcing fallback produced VP8 output with about 83 seconds buffered; seeking to 200 seconds restarted decoding and resumed with a buffer beginning at that position.
- An earlier concurrent range-request check, also recorded before this review, returned valid partial responses after the torrent stream was changed to share one underlying stream with serialized range views.
- The bundled FFmpeg core's SHA-256 values match the values recorded in [`NOTICE.md`](wwwroot/ffmpeg/NOTICE.md). The notice identifies `@ffmpeg/core` 0.12.10, its declared GPL-2.0-or-later license, upstream provenance, and the included [`COPYING`](wwwroot/ffmpeg/COPYING) license text. This is a notice and provenance check, not a distribution-compliance review.

### Blocker

- **Fallback audio is missing.** The worker maps only the first video stream and passes `-an`; fallback playback is silent. Native audio success does not satisfy the fallback audio requirement.

### Could not run

- **Seeking while the torrent is incomplete:** not verified in the browser. Playback itself was observed while the torrent was incomplete as recorded above. The earlier successful seek test used the completed torrent.
- **Multi-video queue selection, reorder, remove, and keyboard operation:** not verified in a browser. The supplied torrent has one video. Source inspection confirms labeled play, remove, move-up, and move-down buttons; the move buttons provide a keyboard-operable path, but no interaction was observed. Removing the final queue entry currently repopulates the queue from all recognized videos ([`Home.razor`](Components/Pages/Home.razor#L416)); confirm whether that is the intended behavior.
- **Browser interaction limitation:** Firefox was opened against the live server and the rendered page was inspected. The player source could not be read from DevTools, so this run does not distinguish native playback from fallback. In an earlier isolated-app attempt, the raw DLL launch used Production mode and its Blazor circuit logged a failed import for `_content/BlazorBlueprint.Components/js/text-input.js`. Package static assets are not copied under the build output's `wwwroot`, so it remains unclear whether that failure is specific to that launch mode or affects a published deployment.
- **Additional container and codec combinations:** not exercised. Only the supplied MKV has prior playback results. Public CC0 sample candidates were researched and downloaded to `/tmp`, outside the project: [MDN flower MP4](https://interactive-examples.mdn.mozilla.net/media/cc0-videos/flower.mp4) (1,128,375 bytes) and [MDN flower WebM](https://interactive-examples.mdn.mozilla.net/media/cc0-videos/flower.webm) (554,058 bytes). They were not played or probed; exact codecs remain unverified. The MKV is the only local fixture that has prior playback results, so all other recognized extensions and codec combinations remain unverified.

## Remaining risks

- Range response validation checks the start offset but not the `Content-Range` end or total length ([`playback.js`](wwwroot/playback.js#L160)).
- No legal review was performed for distributing the GPL-2.0-or-later FFmpeg core or the app as a whole.
- The browser checks above that are marked “could not run” remain outstanding; build success and static review do not establish their runtime behavior.
