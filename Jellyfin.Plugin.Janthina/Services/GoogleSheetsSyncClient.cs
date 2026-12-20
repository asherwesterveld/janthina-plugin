using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Janthina.Data;
using Jellyfin.Plugin.Janthina.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Janthina.Services;

/// <summary>Transport for the versioned Google Apps Script request bridge.</summary>
public sealed class GoogleSheetsSyncClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _http;
    private readonly ILogger<GoogleSheetsSyncClient> _logger;

    public GoogleSheetsSyncClient(ILogger<GoogleSheetsSyncClient> logger, HttpMessageHandler? handler = null)
    {
        _logger = logger;
        _http = new HttpClient(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(12) };
    }

    public static bool IsConfigured(string? url, string? secret) =>
        !string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(secret);

    // The singleton client orders controller writes, manual sync and maintenance.
    private readonly SemaphoreSlim _sync = new(1, 1);

    public async Task SyncAsync(JanthinaStore store, string? url, string? secret,
        CancellationToken ct = default, string? requestId = null, Func<Guid, string?>? username = null)
    {
        if (!IsConfigured(url, secret)) return;
        await _sync.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var id in await store.GetPendingSheetDeletesAsync(requestId).ConfigureAwait(false))
            {
                if (await PushDeleteAsync(url, secret, id, ct).ConfigureAwait(false))
                {
                    await store.AcknowledgeSheetDeleteAsync(id).ConfigureAwait(false);
                }
            }

            var rows = await store.GetSheetRequestsAsync(requestId).ConfigureAwait(false);
            var acknowledged = new List<SheetRequest>();
            foreach (var row in rows)
            {
                var current = row;
                if (username != null && row.UserId != Guid.Empty && string.IsNullOrWhiteSpace(row.Request.Username)
                    && username(row.UserId) is { Length: > 0 } name)
                {
                    await store.BackfillRequestUsernameAsync(row.Request.Id, name).ConfigureAwait(false);
                    var refreshed = await store.GetSheetRequestsAsync(row.Request.Id).ConfigureAwait(false);
                    if (refreshed.Count == 0) continue;
                    current = refreshed[0];
                }

                if (!current.Pending)
                {
                    acknowledged.Add(current);
                    continue;
                }

                if (await PushUpsertAsync(url, secret, current, ct).ConfigureAwait(false))
                {
                    await store.AcknowledgeSheetRequestAsync(current.Request.Id, current.Revision).ConfigureAwait(false);
                    acknowledged.Add(current);
                }
            }

            // An ordinary request mutation may only push its own row, never trigger a global pull.
            if (requestId != null || (rows.Count > 0 && acknowledged.Count == 0)) return;
            var statuses = await PullStatusesAsync(url, secret, ct).ConfigureAwait(false);
            if (statuses == null) return;
            await store.ApplySheetStatusUpdatesAsync(statuses).ConfigureAwait(false);
            foreach (var row in acknowledged)
            {
                if (!row.Pending && !statuses.ContainsKey(row.Request.Id))
                {
                    await PushUpsertAsync(url, secret, row, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _sync.Release();
        }
    }

    public async Task<bool> PushUpsertAsync(string? url, string? secret, SheetRequest row, CancellationToken ct = default)
    {
        using var reply = await PostJsonAsync(url, secret, new
        {
            secret,
            action = "sync-upsert",
            item = row.Request,
            row.Revision,
            row.StatusRevision,
            row.EditRevision
        }, ct).ConfigureAwait(false);
        return reply is not null;
    }

    public async Task<bool> PushDeleteAsync(string? url, string? secret, string id, CancellationToken ct = default)
    {
        using var reply = await PostJsonAsync(url, secret, new { secret, action = "sync-delete", id }, ct).ConfigureAwait(false);
        return reply is not null;
    }

    // null denotes a failed or incompatible response; an empty map is a successful empty Sheet.
    public async Task<Dictionary<string, SheetStatus>?> PullStatusesAsync(string? url, string? secret, CancellationToken ct = default)
    {
        using var reply = await PostJsonAsync(url, secret, new { secret, action = "sync-list" }, ct).ConfigureAwait(false);
        if (reply is null || !reply.RootElement.TryGetProperty("statuses", out var statuses) || statuses.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var result = new Dictionary<string, SheetStatus>(StringComparer.Ordinal);
        foreach (var entry in statuses.EnumerateObject())
        {
            var row = entry.Value;
            if (row.ValueKind != JsonValueKind.Object
                || !row.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String
                || !row.TryGetProperty("revision", out var revision) || revision.ValueKind != JsonValueKind.Number
                || !revision.TryGetInt64(out var r) || r < 1
                || !row.TryGetProperty("editRevision", out var editRevision) || editRevision.ValueKind != JsonValueKind.Number
                || !editRevision.TryGetInt64(out var e) || e < 0
                || !result.TryAdd(entry.Name, new SheetStatus(status.GetString()!, r, e)))
            {
                _logger.LogWarning("Google Sheets list returned an invalid revision or duplicate request ID");
                return null;
            }
        }

        return result;
    }

    private async Task<JsonDocument?> PostJsonAsync(string? url, string? secret, object payload, CancellationToken ct)
    {
        if (!IsConfigured(url, secret))
        {
            return null;
        }

        try
        {
            using var content = new StringContent(JsonSerializer.Serialize(payload, JsonOpts), Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(url!.Trim(), content, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Google Sheets webhook returned HTTP {StatusCode}", (int)response.StatusCode);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var reply = JsonDocument.Parse(body);
            if (reply.RootElement.ValueKind == JsonValueKind.Object
                && reply.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
                && !reply.RootElement.TryGetProperty("error", out _))
            {
                return reply;
            }

            reply.Dispose();
            _logger.LogWarning("Google Sheets webhook did not acknowledge the versioned request");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Google Sheets webhook timed out");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or UriFormatException)
        {
            _logger.LogWarning("Google Sheets webhook failed ({ErrorType})", ex.GetType().Name);
        }

        return null;
    }

    public void Dispose()
    {
        _http.Dispose();
        _sync.Dispose();
    }
}
