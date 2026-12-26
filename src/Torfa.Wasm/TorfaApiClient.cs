using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Torfa;

namespace Torfa.Wasm;

public sealed class TorfaApiClient(HttpClient http)
{
    public async Task<TorrentSessionStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        await http.GetFromJsonAsync<TorrentSessionStatus>("status", cancellationToken)
        ?? TorrentSessionStatus.Stopped;

    public async Task<SystemMemoryStatus> GetMemoryUsageAsync(CancellationToken cancellationToken = default) =>
        await http.GetFromJsonAsync<SystemMemoryStatus>("system/memory", cancellationToken)
        ?? throw new InvalidOperationException("The API returned an empty memory response.");

    public async Task StartMagnetAsync(string magnet, CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsJsonAsync("start", new StartMagnetRequest(magnet), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task StartTorrentAsync(string fileName, Stream stream, CancellationToken cancellationToken = default)
    {
        using var content = new MultipartFormDataContent();
        content.Add(new StreamContent(stream), "torrent", fileName);
        using var response = await http.PostAsync("start", content, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task SelectFileAsync(int index, CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsJsonAsync("select", new SelectFileRequest(index), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsync("stop", content: null, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;

        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        string? message = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("error", out JsonElement error)
                && error.ValueKind == JsonValueKind.String)
                message = error.GetString();
            else if (document.RootElement.TryGetProperty("detail", out JsonElement detail)
                && detail.ValueKind == JsonValueKind.String)
                message = detail.GetString();
        }
        catch (JsonException)
        {
        }

        throw new InvalidOperationException(message ?? $"The API request failed with HTTP {(int)response.StatusCode}.");
    }
}
