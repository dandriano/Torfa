const MODE_FILE = 0x8000;
const INPUT_STATUS = 0;
const INPUT_OFFSET_LOW = 1;
const INPUT_OFFSET_HIGH = 2;
const INPUT_LENGTH = 3;
const INPUT_RESULT_LENGTH = 4;
const INPUT_BUFFER_SIZE = 1024 * 1024;

let core;
let control;
let inputBytes;
let outputAck;
let outputSequence = 0;
let ffmpegLogMessages = [];
let fileLength;
let cancelled = false;

self.onmessage = async ({ data }) => {
    if (data.type === "cancel") {
        cancelled = true;
        return;
    }

    if (data.type !== "start")
        return;

    control = new Int32Array(data.control);
    inputBytes = new Uint8Array(data.inputBuffer);
    outputAck = new Int32Array(data.outputAck);
    fileLength = data.fileLength;

    try {
        await loadCore(data.coreUrl);
        if (cancelled)
            return;

        installInputFile(data.extension);
        installOutputFile();
        ffmpegLogMessages = [];

        const args = [
            "-hide_banner", "-loglevel", "info",
            ...(data.startTime > 0 ? ["-ss", String(data.startTime)] : []),
            "-i", `/torfa-source${data.extension}`,
            "-map", "0:v:0", "-an",
            "-vf", "scale=960:-2", "-c:v", "libvpx", "-deadline", "realtime", "-cpu-used", "8", "-pix_fmt", "yuv420p",
            "-force_key_frames", "expr:gte(t,n_forced*1)",
            "-f", "webm", "-live", "1", "/torfa-output.webm"
        ];

        core.setTimeout(-1);
        core.exec(...args);
        const exitCode = core.ret;
        core.reset();
        if (!cancelled && exitCode !== 0)
            throw new Error(`FFmpeg exited with code ${exitCode}: ${ffmpegLogMessages.slice(-12).join(" | ")}`);
        if (!cancelled)
            self.postMessage({ type: "done" });
    } catch (error) {
        if (!cancelled)
            self.postMessage({ type: "error", message: error instanceof Error ? `${error.message}\n${error.stack || ""}` : String(error) });
    }
};

async function loadCore(coreUrl) {
    importScripts(coreUrl);
    const wasmUrl = coreUrl.replace(/\.js(?:\?.*)?$/, ".wasm");
    const config = {
        mainScriptUrlOrBlob: `${coreUrl}#${btoa(JSON.stringify({ wasmURL: wasmUrl }))}`,
        printErr: (message) => self.postMessage({ type: "log", message: String(message) })
    };
    core = await self.createFFmpegCore(config);
    core.setLogger(({ type, message }) => {
        ffmpegLogMessages.push(String(message));
        const match = String(message).match(/Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)/);
        if (match) {
            const seconds = Number(match[1]) * 3600 + Number(match[2]) * 60 + Number(match[3]);
            if (Number.isFinite(seconds) && seconds > 0)
                self.postMessage({ type: "duration", seconds });
        } else if (/error|invalid|failed/i.test(String(message))) {
            self.postMessage({ type: "log", message: String(message) });
        }
    });
}

function installInputFile(extension) {
    const fileName = `torfa-source${extension}`;
    const node = core.FS.filesystems.MEMFS.createNode(core.FS.root, fileName, MODE_FILE | 0o444, 0);
    node.usedBytes = fileLength;
    node.stream_ops = {
        open(stream) {
            stream.seekable = true;
        },
        close() { },
        llseek(stream, offset, whence) {
            let position;
            if (whence === 0)
                position = offset;
            else if (whence === 1)
                position = stream.position + offset;
            else if (whence === 2)
                position = fileLength + offset;
            else
                throw new core.FS.ErrnoError(22);

            if (position < 0)
                throw new core.FS.ErrnoError(22);
            return position;
        },
        read(_stream, buffer, offset, length, position) {
            if (position >= fileLength || length === 0)
                return 0;

            const count = Math.min(length, INPUT_BUFFER_SIZE, fileLength - position);
            const widePosition = BigInt(position);
            Atomics.store(control, INPUT_OFFSET_LOW, Number(BigInt.asIntN(32, widePosition)));
            Atomics.store(control, INPUT_OFFSET_HIGH, Number(BigInt.asIntN(32, widePosition >> 32n)));
            Atomics.store(control, INPUT_LENGTH, count);
            Atomics.store(control, INPUT_RESULT_LENGTH, 0);
            Atomics.store(control, INPUT_STATUS, 1);
            Atomics.notify(control, INPUT_STATUS);

            while (Atomics.load(control, INPUT_STATUS) === 1) {
                Atomics.wait(control, INPUT_STATUS, 1);
            }

            if (Atomics.load(control, INPUT_STATUS) === 3)
                throw new core.FS.ErrnoError(5);

            const resultLength = Atomics.load(control, INPUT_RESULT_LENGTH);
            if (resultLength <= 0)
                return 0;

            buffer.set(inputBytes.subarray(0, resultLength), offset);
            Atomics.store(control, INPUT_STATUS, 0);
            return resultLength;
        }
    };
}

function installOutputFile() {
    const outputName = "torfa-output.webm";
    const node = core.FS.filesystems.MEMFS.createNode(core.FS.root, outputName, MODE_FILE | 0o666, 0);
    node.contents = new Uint8Array(0);
    node.usedBytes = 0;
    node.stream_ops = {
        open(stream) {
            stream.seekable = false;
        },
        close() { },
        llseek() { throw new core.FS.ErrnoError(29); },
        write(_stream, buffer, offset, length, position) {
            if (length === 0)
                return 0;
            if (cancelled)
                throw new core.FS.ErrnoError(125);

            const chunk = buffer.slice(offset, offset + length);
            const sequence = ++outputSequence;
            Atomics.store(outputAck, 0, sequence - 1);
            self.postMessage({ type: "output", sequence, position, buffer: chunk.buffer }, [chunk.buffer]);
            while (Atomics.load(outputAck, 0) !== sequence) {
                Atomics.wait(outputAck, 0, sequence - 1);
            }
            node.usedBytes = Math.max(node.usedBytes, position + length);
            return length;
        }
    };
}
