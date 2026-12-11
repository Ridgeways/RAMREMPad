using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

internal static class TrialOpenRouterReasoning
{
    private const string ModelsUrl = "https://openrouter.ai/api/v1/models";
    private static readonly string[] GatewayEfforts = { "max", "xhigh", "high", "medium", "low", "minimal", "none" };
    private static readonly HttpClient Transport = new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    })
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 8 * 1024 * 1024
    };

    private sealed record Snapshot(IReadOnlyDictionary<string, string[]> Catalog, DateTimeOffset ExpiresAt);

    private static readonly object CacheLock = new object();
    private static Task<Snapshot> cached;

    internal static async Task<string[]> GetEffortsAsync(string model, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(model)) return null;

        Task<Snapshot> pending;
        lock (CacheLock)
        {
            if (cached == null || (cached.IsCompletedSuccessfully && cached.Result.ExpiresAt <= DateTimeOffset.UtcNow))
                cached = RefreshAsync();
            pending = cached;
        }

        // Cancelling an individual lookup leaves the shared catalog refresh available to other callers.
        Snapshot snapshot = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        return snapshot.Catalog != null && snapshot.Catalog.TryGetValue(model.Trim(), out var efforts)
            ? efforts.ToArray() : null;
    }

    private static async Task<Snapshot> RefreshAsync()
    {
        var catalog = await FetchCatalogAsync(Transport, CancellationToken.None).ConfigureAwait(false);
        int cacheMinutes = catalog == null ? 1 : 15;
        return new Snapshot(catalog, DateTimeOffset.UtcNow.AddMinutes(cacheMinutes));
    }

    internal static async Task<IReadOnlyDictionary<string, string[]>> FetchCatalogAsync(HttpClient transport,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await transport.GetAsync(ModelsUrl, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseCatalog(body);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException) { return null; }
    }

    internal static IReadOnlyDictionary<string, string[]> ParseCatalog(string json)
    {
        using var document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array) return null;

        var catalog = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var model in data.EnumerateArray())
        {
            if (model.ValueKind != JsonValueKind.Object || !model.TryGetProperty("id", out var id) ||
                id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString())) continue;
            catalog[id.GetString()] = ParseEfforts(model);
        }
        return catalog;
    }

    private static string[] ParseEfforts(JsonElement model)
    {
        // OpenRouter documents an omitted field as no selector, and null as all gateway levels.
        if (!model.TryGetProperty("reasoning", out var reasoning) || reasoning.ValueKind != JsonValueKind.Object ||
            !reasoning.TryGetProperty("supported_efforts", out var levels)) return Array.Empty<string>();

        bool mandatory = reasoning.TryGetProperty("mandatory", out var required) && required.ValueKind == JsonValueKind.True;
        IEnumerable<string> efforts = levels.ValueKind switch
        {
            JsonValueKind.Null => GatewayEfforts,
            JsonValueKind.Array => levels.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString()).Where(level => GatewayEfforts.Contains(level, StringComparer.Ordinal)),
            _ => Array.Empty<string>()
        };
        return efforts.Where(level => !mandatory || level != "none").Distinct(StringComparer.Ordinal).ToArray();
    }
}
