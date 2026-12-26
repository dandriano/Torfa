const VIDEO_CODEC = 'video/webm; codecs="vp8, opus"';

let activePlayback;

export async function startFallback(video, fileLength, _extension, dotNetReference) {
    stopFallback(false);

    if (!("MediaSource" in globalThis) || !MediaSource.isTypeSupported(VIDEO_CODEC)) {
        await reportError(dotNetReference, "This browser cannot play the server-transcoded video format.");
        return;
    }
    if (!Number.isSafeInteger(fileLength) || fileLength <= 0) {
        await reportError(dotNetReference, "The selected video's size is not available.");
        return;
    }

    createFallbackSession(video, dotNetReference, 0, video.autoplay || !video.paused);
}

export function stopFallback(clearVideo = true) {
    const state = activePlayback;
    activePlayback = undefined;
    if (!state)
        return;

    state.stopped = true;
    state.requestAbort?.abort();
    state.reader?.cancel().catch(() => { });
    state.mediaSource?.removeEventListener("sourceopen", state.onSourceOpen);
    state.sourceBuffer?.removeEventListener("updateend", state.onUpdateEnd);
    state.sourceBuffer?.removeEventListener("error", state.onSourceBufferError);
    state.video.removeEventListener("seeking", state.onSeeking);
    if (clearVideo) {
        state.video.pause();
        state.video.removeAttribute("src");
        state.video.load();
    }
    if (state.objectUrl)
        URL.revokeObjectURL(state.objectUrl);
}

function createFallbackSession(video, dotNetReference, startTime, shouldPlay) {
    const state = {
        video,
        dotNetReference,
        startTime,
        shouldPlay,
        phase: "opening the media source",
        initializing: true,
        stopped: false,
        reading: false,
        requestAbort: undefined,
        reader: undefined
    };
    state.mediaSource = new MediaSource();
    state.objectUrl = URL.createObjectURL(state.mediaSource);
    state.onSourceOpen = () => openOutput(state);
    state.onUpdateEnd = () => {
        restoreSeekPosition(state);
        readNextOutput(state);
    };
    state.onSourceBufferError = () => failSession(state, "MediaSource rejected a transcoded fragment.");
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
        state.mediaSource.duration = Infinity;
        state.sourceBuffer = state.mediaSource.addSourceBuffer(VIDEO_CODEC);
        state.sourceBuffer.mode = "segments";
        state.sourceBuffer.timestampOffset = state.startTime;
        state.sourceBuffer.addEventListener("updateend", state.onUpdateEnd);
        state.sourceBuffer.addEventListener("error", state.onSourceBufferError);
        state.requestAbort = new AbortController();
        const url = new URL("/transcode", window.location.href);
        if (state.startTime > 0)
            url.searchParams.set("startTime", String(state.startTime));

        state.phase = "waiting for server-side transcoding";
        state.initializing = false;
        fetch(url, { signal: state.requestAbort.signal, cache: "no-store" })
            .then(async (response) => {
                if (!response.ok) {
                    const body = await response.text();
                    throw new Error(readErrorMessage(body) || `The transcoder returned HTTP ${response.status}.`);
                }
                if (!response.body)
                    throw new Error("The browser did not provide a streaming response body.");

                state.reader = response.body.getReader();
                state.phase = "receiving server-transcoded media";
                readNextOutput(state);
            })
            .catch((error) => {
                if (!state.stopped && error.name !== "AbortError")
                    failSession(state, error.message || String(error));
            });
    } catch (error) {
        failSession(state, error instanceof Error ? error.message : String(error));
    }
}

function readErrorMessage(body) {
    try {
        const value = JSON.parse(body);
        return value.error || value.detail;
    } catch {
        return body.trim();
    }
}

async function readNextOutput(state) {
    if (state.stopped || activePlayback !== state || state.reading || state.sourceBuffer?.updating || !state.reader)
        return;

    state.reading = true;
    try {
        state.phase = "receiving server-transcoded media";
        const { value, done } = await state.reader.read();
        state.reading = false;
        if (state.stopped || activePlayback !== state)
            return;
        if (done) {
            endOutput(state);
            return;
        }

        state.phase = "appending a transcoded fragment to MediaSource";
        state.sourceBuffer.appendBuffer(value);
        playIfRequested(state);
    } catch (error) {
        state.reading = false;
        if (!state.stopped && error.name !== "AbortError")
            failSession(state, error instanceof Error ? error.message : String(error));
    }
}

function restoreSeekPosition(state) {
    if (state.startTime <= 0 || state.seekRestored || state.video.readyState < HTMLMediaElement.HAVE_METADATA)
        return;

    for (let index = 0; index < state.sourceBuffer.buffered.length; index++) {
        if (state.startTime >= state.sourceBuffer.buffered.start(index)
            && state.startTime <= state.sourceBuffer.buffered.end(index)) {
            state.seekRestored = true;
            state.video.currentTime = state.startTime;
            playIfRequested(state);
            return;
        }
    }
}

function endOutput(state) {
    if (state.stopped || !state.sourceBuffer || state.sourceBuffer.updating || state.mediaSource.readyState !== "open")
        return;

    let bufferedEnd = state.startTime;
    for (let index = 0; index < state.sourceBuffer.buffered.length; index++)
        bufferedEnd = Math.max(bufferedEnd, state.sourceBuffer.buffered.end(index));

    try {
        state.mediaSource.duration = bufferedEnd;
        state.mediaSource.endOfStream();
    } catch {
        // A SourceBuffer update may have completed between the readiness check and endOfStream.
    }
    playIfRequested(state);
}

function playIfRequested(state) {
    if (state.shouldPlay && !state.stopped && state.video.paused)
        state.video.play().catch(() => { });
}

function handleSeeking(state) {
    if (state.initializing || state.stopped || activePlayback !== state)
        return;

    const target = state.video.currentTime;
    if (state.startTime > 0 && !state.seekRestored && target < state.startTime)
        return;
    for (let index = 0; index < state.video.buffered.length; index++) {
        if (target >= state.video.buffered.start(index) && target <= state.video.buffered.end(index))
            return;
    }

    const wasPlaying = !state.video.paused;
    stopFallback(false);
    createFallbackSession(state.video, state.dotNetReference, Math.max(0, target), wasPlaying);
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
        // The UI may have navigated away while the request was stopping.
    }
}
