using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using BlazorBlueprint.Components;
using MonoTorrent;
using Torfa.Components;
using Torfa.Core;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddBlazorBlueprintComponents();
builder.Services.Configure<TorrentSessionOptions>(builder.Configuration.GetSection(nameof(TorrentSessionOptions)));
builder.Services.AddSingleton<TorrentSession>();

var app = builder.Build();
app.Use(async (context, next) =>
{
    context.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
    context.Response.Headers["Cross-Origin-Embedder-Policy"] = "require-corp";
    await next();
});
app.UseStaticFiles();
app.UseAntiforgery();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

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

            await using Stream torrentStream = torrentFile.OpenReadStream();
            await session.StartTorrentAsync(torrentStream, ct);
        }
        else if (request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true)
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
            if (!document.RootElement.TryGetProperty("magnet", out JsonElement magnetElement)
                || magnetElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(magnetElement.GetString()))
                return Results.BadRequest(new { error = "JSON request body must include a non-empty 'magnet' string." });

            await session.StartMagnetAsync(magnetElement.GetString()!, ct);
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

app.MapPost("/select", async (int idx, TorrentSession session, CancellationToken ct) =>
{
    bool selected = await session.SelectFileAsync(idx, ct);
    if (!selected)
        return Results.BadRequest(new { error = "The requested file index is not available." });

    return Results.Ok(await session.GetStatusAsync(ct));
});

app.MapGet("/stream", async (HttpContext context, TorrentSession session) =>
{
    var selected = await session.OpenSelectedStreamAsync(context.RequestAborted);
    if (selected is null)
        return Results.Problem("No video file is selected. Start a torrent and wait for its metadata.", statusCode: StatusCodes.Status404NotFound);
    var stream = selected.Value.stream;
    var dest = selected.Value.dest;
    var ctProvider = new FileExtensionContentTypeProvider();
    ctProvider.Mappings[".3gp"] = "video/3gpp";
    ctProvider.Mappings[".avi"] = "video/x-msvideo";
    ctProvider.Mappings[".m4v"] = "video/mp4";
    ctProvider.Mappings[".mkv"] = "video/x-matroska";
    ctProvider.Mappings[".mov"] = "video/quicktime";
    ctProvider.Mappings[".mp4"] = "video/mp4";
    ctProvider.Mappings[".mpeg"] = "video/mpeg";
    ctProvider.Mappings[".mpg"] = "video/mpeg";
    ctProvider.Mappings[".ogv"] = "video/ogg";
    ctProvider.Mappings[".ts"] = "video/mp2t";
    ctProvider.Mappings[".webm"] = "video/webm";
    ctProvider.Mappings[".wmv"] = "video/x-ms-wmv";

    var contentType = ctProvider.TryGetContentType(dest, out var ct)
                        ? ct
                        : "application/octet-stream";
    return Results.File(stream, contentType, enableRangeProcessing: true);
});

app.MapPost("/stop", async (TorrentSession session, CancellationToken ct) =>
{
    await session.StopAsync(ct);
    return Results.Ok(await session.GetStatusAsync(ct));
});

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

await app.RunAsync();
