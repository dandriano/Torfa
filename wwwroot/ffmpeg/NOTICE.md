# FFmpeg WebAssembly assets

`ffmpeg-core.js` and `ffmpeg-core.wasm` are the UMD distribution of npm package `@ffmpeg/core` version `0.12.10`.

- Package: <https://www.npmjs.com/package/@ffmpeg/core/v/0.12.10>
- Upstream project: <https://github.com/ffmpegwasm/ffmpeg.wasm>
- Upstream release source: <https://github.com/ffmpegwasm/ffmpeg.wasm/tree/c3a763857c5e615ae8674715ad5e4f63ff469e9d>
- Declared package license: GPL-2.0-or-later
- License text: [COPYING](COPYING)
- npm tarball SHA-512: `dzNplnn2Nxle2c2i2rrDhqcB19q9cglCkWnoMTDN9Q9l3PvdjZWd1HfSPjCNWc/p8Q3CT+Es9fWOR0UhAeYQZA==`
- `ffmpeg-core.js` SHA-256: `b266ab5b952555881dd6310663986994a182acb2b7ff25cf10a25f7a37ac2b21`
- `ffmpeg-core.wasm` SHA-256: `9f57947a5bd530d8f00c5b3f2cb2a3492faa7e5d823315342d6a8656d0a6b7b7`

The app's range-backed input and MediaSource output bridge is implemented in `../ffmpegStreamWorker.js` and `../playback.js`; the FFmpeg core assets are unmodified.
