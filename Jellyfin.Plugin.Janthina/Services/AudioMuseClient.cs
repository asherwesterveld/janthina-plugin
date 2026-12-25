using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Janthina.Services;

/// <summary>
/// Lightweight client for AudioMuse-AI 3.x REST API (<c>/api/similar_tracks</c>)
/// supporting optional Bearer token authentication.
/// </summary>
public sealed class AudioMuseClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly ILogger<AudioMuseClient> _logger;

    public AudioMuseClient(ILogger<AudioMuseClient> logger, IHttpClientFactory? httpClientFactory = null)
    {
        _logger = logger;
        if (httpClientFactory is not null)
        {
            _http = httpClientFactory.CreateClient("Janthina");
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            _ownsHttp = true;
        }
    }

    public async Task<IReadOnlyList<Guid>> GetSimilarTrackIdsAsync(
        string baseUrl,
        string? apiToken,
        Guid seedItemId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return [];
        }

        var trimmed = baseUrl.Trim().TrimEnd('/');
        var url = $"{trimmed}/api/similar_tracks?item_id={seedItemId:N}&n={Math.Clamp(limit, 1, 100)}&eliminate_duplicates=true";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(apiToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiToken.Trim());
        }

        try
        {
            using var res = await _http.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                _logger.LogWarning("AudioMuse-AI returned HTTP {StatusCode} for {Url}", (int)res.StatusCode, url);
                return [];
            }

            var json = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseSimilarTrackIds(json);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "AudioMuse-AI request failed for {Url}", url);
            return [];
        }
    }

    /// <summary>
    /// Searches AudioMuse-AI via CLAP text search with a strict timeout for live endpoints.
    /// Falls back gracefully to an empty list if unreachable or unsupported.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> SearchByTextAsync(
        string baseUrl,
        string? apiToken,
        string query,
        int limit = 200,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var trimmed = baseUrl.Trim().TrimEnd('/');
        var encoded = Uri.EscapeDataString(query.Trim());
        var url = $"{trimmed}/api/search_by_text?query={encoded}&n={Math.Clamp(limit, 1, 250)}";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(apiToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiToken.Trim());
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(5));

        try
        {
            using var res = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                _logger.LogWarning("AudioMuse-AI text search returned HTTP {StatusCode} for {Url}", (int)res.StatusCode, url);
                return [];
            }

            var json = await res.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return ParseSimilarTrackIds(json);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("AudioMuse-AI text search timed out for query '{Query}'", query);
            return [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "AudioMuse-AI text search failed for {Url}", url);
            return [];
        }
    }

    public static List<Guid> ParseSimilarTrackIds(string json)
    {
        var result = new List<Guid>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement arrayEl;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                arrayEl = doc.RootElement;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (!TryGetArrayProperty(doc.RootElement, "similar_tracks", out arrayEl) &&
                    !TryGetArrayProperty(doc.RootElement, "tracks", out arrayEl) &&
                    !TryGetArrayProperty(doc.RootElement, "items", out arrayEl) &&
                    !TryGetArrayProperty(doc.RootElement, "results", out arrayEl))
                {
                    return result;
                }
            }
            else
            {
                return result;
            }

            var seen = new HashSet<Guid>();
            foreach (var item in arrayEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var rawId = GetStringProperty(item, "item_id")
                            ?? GetStringProperty(item, "song_id")
                            ?? GetStringProperty(item, "id");
                if (rawId is not null && Guid.TryParse(rawId, out var parsed) && seen.Add(parsed))
                {
                    result.Add(parsed);
                }
            }
        }
        catch (JsonException)
        {
            return result;
        }

        return result;
    }

    private static bool TryGetArrayProperty(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        value = default;
        return false;
    }

    private static string? GetStringProperty(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
