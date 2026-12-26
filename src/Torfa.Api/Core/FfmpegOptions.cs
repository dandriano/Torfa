namespace Torfa.Api.Core;

public sealed class FfmpegOptions
{
    public string ExecutablePath { get; set; } = "ffmpeg";

    // Set this when the API is reachable through HTTPS or a reverse proxy and its
    // socket-local address cannot be used by the FFmpeg process.
    public string? InputBaseUrl { get; set; }
}
