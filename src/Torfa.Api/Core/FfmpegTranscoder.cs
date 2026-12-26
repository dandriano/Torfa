using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Torfa.Api.Core;

public sealed class FfmpegTranscoder(IOptions<FfmpegOptions> options, ILogger<FfmpegTranscoder> logger)
{
    private const string OutputContentType = "video/webm";
    private readonly SemaphoreSlim _transcodeGate = new SemaphoreSlim(1, 1);

    public async Task<IResult> StartAsync(HttpContext context, double startTime)
    {
        if (!double.IsFinite(startTime) || startTime < 0 || startTime > 24 * 60 * 60)
            return Results.BadRequest(new { error = "The requested playback position is invalid." });

        await _transcodeGate.WaitAsync(context.RequestAborted);
        Process process;
        try
        {
            process = StartProcess(context, startTime);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            _transcodeGate.Release();
            logger.LogError(exception, "Could not start the FFmpeg transcoder.");
            return Results.Problem(
                "The server could not start FFmpeg. Install FFmpeg or set FfmpegOptions:ExecutablePath.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        catch
        {
            _transcodeGate.Release();
            throw;
        }

        context.Response.Headers.CacheControl = "no-store";
        return Results.Stream(
            output => CopyOutputAsync(process, output, context.RequestAborted),
            OutputContentType);
    }

    private Process StartProcess(HttpContext context, double startTime)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = options.Value.ExecutablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        Add(startInfo, "-nostdin");
        Add(startInfo, "-hide_banner");
        Add(startInfo, "-loglevel");
        Add(startInfo, "warning");
        if (startTime > 0)
        {
            Add(startInfo, "-ss");
            Add(startInfo, startTime.ToString("0.###", CultureInfo.InvariantCulture));
        }

        Add(startInfo, "-threads");
        Add(startInfo, "1");
        Add(startInfo, "-i");
        Add(startInfo, BuildStreamUrl(context));
        Add(startInfo, "-map");
        Add(startInfo, "0:v:0");
        Add(startInfo, "-map");
        Add(startInfo, "0:a:0?");
        Add(startInfo, "-filter_threads");
        Add(startInfo, "1");
        Add(startInfo, "-vf");
        Add(startInfo, "scale=960:-2");
        Add(startInfo, "-c:v");
        Add(startInfo, "libvpx");
        Add(startInfo, "-threads:v");
        Add(startInfo, "1");
        Add(startInfo, "-deadline");
        Add(startInfo, "realtime");
        Add(startInfo, "-cpu-used");
        Add(startInfo, "8");
        Add(startInfo, "-pix_fmt");
        Add(startInfo, "yuv420p");
        Add(startInfo, "-c:a");
        Add(startInfo, "libopus");
        Add(startInfo, "-threads:a");
        Add(startInfo, "1");
        Add(startInfo, "-b:a");
        Add(startInfo, "96k");
        Add(startInfo, "-ac");
        Add(startInfo, "2");
        Add(startInfo, "-force_key_frames");
        Add(startInfo, "expr:gte(t,n_forced*1)");
        Add(startInfo, "-f");
        Add(startInfo, "webm");
        Add(startInfo, "-live");
        Add(startInfo, "1");
        Add(startInfo, "pipe:1");

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("FFmpeg did not start.");
        }

        logger.LogInformation("Started FFmpeg transcoding at {StartTime} seconds.", startTime);
        return process;
    }

    private string BuildStreamUrl(HttpContext context)
    {
        var configuredBaseUrl = options.Value.InputBaseUrl;
        if (!string.IsNullOrWhiteSpace(configuredBaseUrl))
        {
            var baseUri = new Uri(configuredBaseUrl, UriKind.Absolute);
            return new UriBuilder(baseUri.Scheme, baseUri.Host, baseUri.Port, StreamPath(context)).Uri.ToString();
        }

        var address = context.Connection.LocalIpAddress ?? IPAddress.Loopback;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            address = IPAddress.Loopback;

        var scheme = context.Request.IsHttps ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        return new UriBuilder(scheme, address.ToString(), context.Connection.LocalPort, StreamPath(context)).Uri.ToString();
    }

    private static string StreamPath(HttpContext context) => $"{context.Request.PathBase.ToString().TrimEnd('/')}/stream";

    private static void Add(ProcessStartInfo startInfo, string argument) => startInfo.ArgumentList.Add(argument);

    private async Task CopyOutputAsync(
        Process process,
        Stream output,
        CancellationToken requestAborted)
    {
        var stderr = new StringBuilder();
        var stderrTask = DrainStandardErrorAsync(process, stderr, requestAborted);

        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(output, 64 * 1024, requestAborted);
            await process.WaitForExitAsync(requestAborted);
            await stderrTask;

            if (process.ExitCode != 0)
                logger.LogWarning("FFmpeg exited with code {ExitCode}: {FfmpegOutput}", process.ExitCode, stderr);
            else
                logger.LogInformation("FFmpeg transcoding completed.");
        }
        catch (OperationCanceledException) when (requestAborted.IsCancellationRequested)
        {
            // The browser stopped, changed files, or restarted decoding for a seek.
        }
        catch (IOException exception) when (requestAborted.IsCancellationRequested)
        {
            logger.LogDebug(exception, "The transcoded media response was closed by the client.");
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            try
            {
                await process.WaitForExitAsync(CancellationToken.None);
            }
            catch (InvalidOperationException)
            {
            }

            try
            {
                await stderrTask;
            }
            catch (OperationCanceledException)
            {
            }

            process.Dispose();
            _transcodeGate.Release();
        }
    }

    private static async Task DrainStandardErrorAsync(Process process, StringBuilder buffer, CancellationToken cancellationToken)
    {
        while (await process.StandardError.ReadLineAsync(cancellationToken) is { } line)
        {
            lock (buffer)
            {
                if (buffer.Length > 16_000)
                    buffer.Clear();
                buffer.AppendLine(line);
            }
        }
    }
}
