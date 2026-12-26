let input;
let dotNetReference;
let observer;

function handlePaste(event) {
    const text = event.clipboardData?.getData("text") ?? "";
    dotNetReference?.invokeMethodAsync("HandleMagnetPasteAsync", text).catch(() => {});
}

function bindMagnetInput() {
    const nextInput = document.getElementById("magnet-input");
    if (input === nextInput)
        return;

    input?.removeEventListener("paste", handlePaste);
    input = nextInput;
    input?.addEventListener("paste", handlePaste);
}

export function watchMagnetInput(reference) {
    dotNetReference = reference;
    bindMagnetInput();
    observer = new MutationObserver(bindMagnetInput);
    observer.observe(document.body, { childList: true, subtree: true });
}

export function stopWatchingMagnetInput() {
    observer?.disconnect();
    observer = undefined;
    input?.removeEventListener("paste", handlePaste);
    input = undefined;
    dotNetReference = undefined;
}
