const VIDEO_CODEC = 'video/webm; codecs="vp8"';
const INPUT_BUFFER_SIZE = 1024 * 1024;
const INPUT_STATUS = 0;
const INPUT_OFFSET_LOW = 1;
const INPUT_OFFSET_HIGH = 2;
const INPUT_LENGTH = 3;
const INPUT_RESULT_LENGTH = 4;

let activePlayback;

export async function startFallback(video, fileLength, extension, dotNetReference) {
    stopFallback(false);

    if (!globalThis.crossOriginIsolated || typeof SharedArrayBuffer === "undefined") {
        await reportError(dotNetReference, "The browser does not allow the isolated worker needed for video decoding.");
        return;
    }
    if (!("MediaSource" in globalThis) || !MediaSource.isTypeSupported(VIDEO_CODEC)) {
        await reportError(dotNetReference, "This browser cannot play the fallback video format.");
        return;
    }
    if (!Number.isSafeInteger(fileLength) || fileLength <= 0) {
        await reportError(dotNetReference, "The selected video's size is not available.");
        return;
    }

    await createFallbackSession(video, fileLength, extension, dotNetReference, 0, video.autoplay || !video.paused);
}

export function stopFallback(clearVideo = true) {
    const state = activePlayback;
    activePlayback = undefined;
    if (!state)
        return;

    state.stopped = true;
    clearInterval(state.rangePoll);
    state.rangeAbort?.abort();
    state.worker?.terminate();
    state.mediaSource?.removeEventListener("sourceopen", state.onSourceOpen);
    state.sourceBuffer?.removeEventListener("updateend", state.onUpdateEnd);
    state.video.removeEventListener("seeking", state.onSeeking);
    if (clearVideo) {
        state.video.pause();
        state.video.removeAttribute("src");
        state.video.load();
    }
    if (state.objectUrl)
        URL.revokeObjectURL(state.objectUrl);
}

function createFallbackSession(video, fileLength, extension, dotNetReference, startTime, shouldPlay) {
    const state = {
        video,
        fileLength,
        extension,
        dotNetReference,
        startTime,
        shouldPlay,
        phase: "opening the media source",
        initializing: true,
        stopped: false,
        outputQueue: [],
        outputPosition: 0,
        pendingOutputSequence: undefined,
        workerDone: false,
        rangeBusy: false,
        control: new Int32Array(new SharedArrayBuffer(Int32Array.BYTES_PER_ELEMENT * 5)),
        outputAck: new Int32Array(new SharedArrayBuffer(Int32Array.BYTES_PER_ELEMENT)),
        inputBuffer: new Uint8Array(new SharedArrayBuffer(INPUT_BUFFER_SIZE))
    };
    state.mediaSource = new MediaSource();
    state.objectUrl = URL.createObjectURL(state.mediaSource);
    state.onSourceOpen = () => openOutput(state);
    state.onUpdateEnd = () => appendNext(state);
    state.onSeeking = () => handleSeeking(state);
    activePlayback = state;

    state.mediaSource.addEventListener("sourceopen", state.onSourceOpen, { once: true });
    video.addEventListener("seeking", state.onSeeking);
    video.pause();
    video.src = state.objectUrl;
    video.load();
}

function openOutput(state) {
    if (state.stopped || activePlayback !== state)
        return;

    try {
        state.phase = "creating the media source buffer";
        state.sourceBuffer = state.mediaSource.addSourceBuffer(VIDEO_CODEC);
        state.sourceBuffer.mode = "segments";
        state.sourceBuffer.timestampOffset = state.startTime;
        state.sourceBuffer.addEventListener("updateend", state.onUpdateEnd);
        state.sourceBuffer.addEventListener("error", () => failSession(state, "MediaSource rejected a decoded fragment."));
        state.worker = new Worker(new URL("./ffmpegStreamWorker.js", import.meta.url));
        state.worker.onmessage = (event) => handleWorkerMessage(state, event.data);
        state.worker.onerror = (event) => failSession(state, event.message || "The video decoder worker failed.");
        state.worker.postMessage({
            type: "start",
            coreUrl: new URL("./ffmpeg/ffmpeg-core.js", import.meta.url).href,
            extension: state.extension,
            fileLength: state.fileLength,
            startTime: state.startTime,
            control: state.control.buffer,
            outputAck: state.outputAck.buffer,
            inputBuffer: state.inputBuffer.buffer
        });
        state.phase = "decoding and transcoding the torrent stream";
        state.initializing = false;
        state.rangePoll = setInterval(() => requestInputRange(state), 15);
    } catch (error) {
        failSession(state, error instanceof Error ? error.message : String(error));
    }
}

function handleWorkerMessage(state, message) {
    if (state.stopped || activePlayback !== state)
        return;

    if (message.type === "output") {
        if (message.position !== state.outputPosition) {
            failSession(state, `The decoder output jumped from byte ${state.outputPosition} to ${message.position}.`);
            return;
        }
        const chunk = new Uint8Array(message.buffer);
        state.outputPosition += chunk.byteLength;
        state.outputQueue.push({ chunk, sequence: message.sequence });
        appendNext(state);
    } else if (message.type === "duration") {
        state.duration = message.seconds;
        updateDuration(state);
    } else if (message.type === "done") {
        state.workerDone = true;
        endOutput(state);
    } else if (message.type === "error") {
        failSession(state, message.message || "The video could not be decoded.");
    } else if (message.type === "log") {
        console.warn("FFmpeg:", message.message);
    }
}

function requestInputRange(state) {
    if (state.stopped || state.rangeBusy || Atomics.load(state.control, INPUT_STATUS) !== 1)
        return;

    state.rangeBusy = true;
    const low = BigInt(Atomics.load(state.control, INPUT_OFFSET_LOW) >>> 0);
    const high = BigInt(Atomics.load(state.control, INPUT_OFFSET_HIGH) >>> 0);
    const start = Number((high << 32n) | low);
    const requestedLength = Atomics.load(state.control, INPUT_LENGTH);
    const end = Math.min(start + requestedLength, state.fileLength) - 1;
    state.rangeAbort = new AbortController();

    fetch("/stream", {
        headers: { Range: `bytes=${start}-${end}` },
        signal: state.rangeAbort.signal,
        cache: "no-store"
    }).then(async (response) => {
        if (response.status !== 206)
            throw new Error(`The torrent stream did not honor a byte range (HTTP ${response.status}).`);
        const contentRange = response.headers.get("Content-Range");
        if (!contentRange || !contentRange.startsWith(`bytes ${start}-`))
            throw new Error("The torrent stream returned an unexpected byte range.");

        const bytes = new Uint8Array(await response.arrayBuffer());
        if (bytes.byteLength > state.inputBuffer.byteLength)
            throw new Error("The decoder requested a range larger than its input buffer.");
        state.inputBuffer.set(bytes);
        Atomics.store(state.control, INPUT_RESULT_LENGTH, bytes.byteLength);
        Atomics.store(state.control, INPUT_STATUS, 2);
        Atomics.notify(state.control, INPUT_STATUS);
    }).catch((error) => {
        if (!state.stopped && error.name !== "AbortError") {
            state.rangeError = error.message || String(error);
            Atomics.store(state.control, INPUT_STATUS, 3);
            Atomics.notify(state.control, INPUT_STATUS);
        }
    }).finally(() => {
        state.rangeBusy = false;
        state.rangeAbort = undefined;
    });
}

function appendNext(state) {
    if (state.stopped || !state.sourceBuffer || state.sourceBuffer.updating)
        return;

    if (state.pendingOutputSequence !== undefined) {
        Atomics.store(state.outputAck, 0, state.pendingOutputSequence);
        Atomics.notify(state.outputAck, 0);
        state.pendingOutputSequence = undefined;
    }
    updateDuration(state);

    const chunk = state.outputQueue.shift();
    if (chunk) {
        try {
            state.phase = "appending a decoded fragment to MediaSource";
            state.pendingOutputSequence = chunk.sequence;
            state.sourceBuffer.appendBuffer(chunk.chunk);
            playIfRequested(state);
            if (state.startTime > 0 && !state.seekRestored && state.video.readyState >= HTMLMediaElement.HAVE_METADATA) {
                state.seekRestored = true;
                state.video.currentTime = state.startTime;
                playIfRequested(state);
            }
        } catch (error) {
            const message = error instanceof Error ? error.message : String(error);
            failSession(state, `${message} (media source ${state.mediaSource.readyState}, source buffer ${state.sourceBuffer.updating ? "updating" : "idle"}, ${state.outputPosition} output bytes)`);
        }
        return;
    }

    if (state.workerDone)
        endOutput(state);
}

function updateDuration(state) {
    if (!state.duration || !state.mediaSource || state.mediaSource.readyState !== "open" || state.sourceBuffer?.updating)
        return;
    let bufferedEnd = 0;
    if (state.sourceBuffer) {
        for (let index = 0; index < state.sourceBuffer.buffered.length; index++)
            bufferedEnd = Math.max(bufferedEnd, state.sourceBuffer.buffered.end(index));
    }
    try {
        state.mediaSource.duration = Math.max(state.duration, bufferedEnd);
    } catch {
        // MSE can reject duration updates while it is changing buffered ranges.
    }
}

function endOutput(state) {
    if (state.stopped || !state.workerDone || state.outputQueue.length > 0 || !state.sourceBuffer || state.sourceBuffer.updating)
        return;
    if (state.mediaSource.readyState === "open") {
        try {
            state.mediaSource.endOfStream();
        } catch {
            // A SourceBuffer update may have completed between the readiness check and endOfStream.
        }
    }
    state.initializing = false;
    playIfRequested(state);
}

function playIfRequested(state) {
    if (state.shouldPlay && !state.stopped)
        state.video.play().catch(() => { });
}

function handleSeeking(state) {
    if (state.initializing || state.stopped || activePlayback !== state || !state.worker)
        return;

    const target = state.video.currentTime;
    if (state.startTime > 0 && !state.seekRestored && target < state.startTime)
        return;
    for (let index = 0; index < state.video.buffered.length; index++) {
        if (target >= state.video.buffered.start(index) && target <= state.video.buffered.end(index))
            return;
    }

    const wasPlaying = !state.video.paused;
    const time = Math.max(0, target);
    stopFallback(false);
    createFallbackSession(state.video, state.fileLength, state.extension, state.dotNetReference, time, wasPlaying);
}

function failSession(state, message) {
    if (state.stopped || activePlayback !== state)
        return;
    const callback = state.dotNetReference;
    stopFallback(true);
    reportError(callback, `${state.phase}: ${message}`);
}

async function reportError(dotNetReference, message) {
    try {
        await dotNetReference?.invokeMethodAsync("ReportPlaybackFallbackErrorAsync", message);
    } catch {
        // The Blazor circuit may have disconnected while the worker was stopping.
    }
}

