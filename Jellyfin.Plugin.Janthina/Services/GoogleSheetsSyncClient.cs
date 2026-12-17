using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Janthina.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Janthina.Services;

/// <summary>
/// Two-way sync client for a Google Apps Script Web App backed by a Google Sheet.
/// </summary>
public sealed class GoogleSheetsSyncClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _http;
    private readonly ILogger<GoogleSheetsSyncClient> _logger;

    public GoogleSheetsSyncClient(ILogger<GoogleSheetsSyncClient> logger)
    {
        _logger = logger;
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
    }

    public async Task PushUpsertAsync(
        string? webhookUrl,
        string? secret,
        MediaRequestDto item,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(webhookUrl) || string.IsNullOrWhiteSpace(secret))
        {
            return;
        }

        var payload = JsonSerializer.Serialize(new
        {
            secret,
            action = "upsert",
            request = item
        }, JsonOpts);

        await PostJsonAsync(webhookUrl.Trim(), payload, cancellationToken).ConfigureAwait(false);
    }

    public async Task PushDeleteAsync(
        string? webhookUrl,
        string? secret,
        string id,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(webhookUrl) || string.IsNullOrWhiteSpace(secret))
        {
            return;
        }

        var payload = JsonSerializer.Serialize(new
        {
            secret,
            action = "delete",
            id
        }, JsonOpts);

        await PostJsonAsync(webhookUrl.Trim(), payload, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Dictionary<string, string>> PullStatusesAsync(
        string? webhookUrl,
        string? secret,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(webhookUrl) || string.IsNullOrWhiteSpace(secret))
        {
            return new Dictionary<string, string>();
        }

        var payload = JsonSerializer.Serialize(new
        {
            secret,
            action = "list"
        }, JsonOpts);

        try
        {
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var res = await _http.PostAsync(webhookUrl.Trim(), content, cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                _logger.LogWarning("Google Sheets list returned HTTP {StatusCode}", (int)res.StatusCode);
                return new Dictionary<string, string>();
            }

            var body = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseStatusMap(body);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Google Sheets list request failed");
            return new Dictionary<string, string>();
        }
    }

    public static Dictionary<string, string> ParseStatusMap(string json)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            if (doc.RootElement.TryGetProperty("statuses", out var statusesEl) &&
                statusesEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in statusesEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var val = prop.Value.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(val))
                        {
                            result[prop.Name] = val.ToLowerInvariant();
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            return result;
        }

        return result;
    }

    private async Task PostJsonAsync(string url, string json, CancellationToken cancellationToken)
    {
        try
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var res = await _http.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                _logger.LogWarning("Google Sheets webhook returned HTTP {StatusCode}", (int)res.StatusCode);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Google Sheets webhook POST failed");
        }
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
