using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MonoTorrent;
using Torfa;
using Torfa.Api.Core;

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<TorrentSessionOptions>(builder.Configuration.GetSection(nameof(TorrentSessionOptions)));
builder.Services.Configure<FfmpegOptions>(builder.Configuration.GetSection(nameof(FfmpegOptions)));
builder.Services.AddSingleton<TorrentSession>();
builder.Services.AddSingleton<FfmpegTranscoder>();

var app = builder.Build();
app.UseBlazorFrameworkFiles();
app.UseStaticFiles();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapGet("/system/memory", () =>
{
    using Process process = Process.GetCurrentProcess();
    return Results.Ok(new SystemMemoryStatus(process.WorkingSet64));
});

app.MapPost("/start", async (HttpRequest request, TorrentSession session, CancellationToken ct) =>
{
    try
    {
        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(ct);
            var torrentFile = form.Files.GetFile("torrent");
            if (torrentFile is null)
                return Results.BadRequest(new { error = "Multipart form data must include a 'torrent' file field." });
            if (torrentFile.Length == 0 || torrentFile.Length > TorrentSession.MaximumTorrentFileBytes)
                return Results.BadRequest(new { error = "The .torrent file must be between 1 byte and 16 MB." });

            await using var torrentStream = torrentFile.OpenReadStream();
            await session.StartTorrentAsync(torrentStream, ct);
        }
        else if (request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true)
        {
            var body = await request.ReadFromJsonAsync<StartMagnetRequest>(cancellationToken: ct);
            if (body is null || string.IsNullOrWhiteSpace(body.Magnet))
                return Results.BadRequest(new { error = "JSON request body must include a non-empty 'magnet' string." });

            await session.StartMagnetAsync(body.Magnet, ct);
        }
        else
        {
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        return Results.Accepted("/status", new { status = "starting", statusUrl = "/status" });
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
        throw;
    }
    catch (TorrentException)
    {
        return Results.BadRequest(new { error = TorrentSession.FriendlyStartError });
    }
    catch (InvalidDataException exception)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
    catch (FormatException exception)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
});

app.MapGet("/status", async (TorrentSession session, CancellationToken ct) =>
    Results.Ok(await session.GetStatusAsync(ct)));

app.MapGet("/files", async (TorrentSession session, CancellationToken ct) =>
    Results.Ok(await session.GetFilesAsync(ct)));

app.MapPost("/select", async (SelectFileRequest? body, TorrentSession session, CancellationToken ct) =>
{
    if (body is null || !await session.SelectFileAsync(body.Index, ct))
        return Results.BadRequest(new { error = "The requested file index is not available." });

    return Results.Ok(await session.GetStatusAsync(ct));
});

app.MapGet("/stream", async (HttpContext context, TorrentSession session) =>
{
    var selected = await session.OpenSelectedStreamAsync();
    if (selected is null)
        return Results.Problem("No video file is selected. Start a torrent and wait for its metadata.", statusCode: StatusCodes.Status404NotFound);

    var (stream, path) = selected.Value;
    var contentTypes = new FileExtensionContentTypeProvider();
    contentTypes.Mappings[".3gp"] = "video/3gpp";
    contentTypes.Mappings[".avi"] = "video/x-msvideo";
    contentTypes.Mappings[".m4v"] = "video/mp4";
    contentTypes.Mappings[".mkv"] = "video/x-matroska";
    contentTypes.Mappings[".mov"] = "video/quicktime";
    contentTypes.Mappings[".mp4"] = "video/mp4";
    contentTypes.Mappings[".mpeg"] = "video/mpeg";
    contentTypes.Mappings[".mpg"] = "video/mpeg";
    contentTypes.Mappings[".ogv"] = "video/ogg";
    contentTypes.Mappings[".ts"] = "video/mp2t";
    contentTypes.Mappings[".webm"] = "video/webm";
    contentTypes.Mappings[".wmv"] = "video/x-ms-wmv";
    var contentType = contentTypes.TryGetContentType(path, out var mappedType)
        ? mappedType
        : "application/octet-stream";

    return Results.File(stream, contentType, enableRangeProcessing: true);
});

app.MapGet("/transcode", async (HttpContext context, double? startTime, FfmpegTranscoder transcoder) =>
    await transcoder.StartAsync(context, startTime ?? 0));

app.MapPost("/stop", async (TorrentSession session, CancellationToken ct) =>
{
    await session.StopAsync(ct);
    return Results.Ok(await session.GetStatusAsync(ct));
});

app.MapFallbackToFile("index.html");

await app.RunAsync();
