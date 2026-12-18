namespace Jellyfin.Plugin.Janthina.Models;

public sealed class FeatureFlags
{
    public bool PodcastSync { get; set; } = true;
    public bool SmartMixes { get; set; } = true;
    public bool PreferencesSync { get; set; } = true;
    public bool MediaRequests { get; set; } = true;
    public bool AudioMuse { get; set; }
}

public sealed class CapabilitiesResponse
{
    public string PluginName { get; set; } = "Janthina";
    public string Version { get; set; } = "0.1.0";
    [System.Text.Json.Serialization.JsonPropertyName("apiVersion")]
    public int ApiVersion { get; set; } = 1;
    public long ServerTimeMs { get; set; }
    public FeatureFlags Features { get; set; } = new();
}

public sealed class PodcastSubscriptionDto
{
    public string FeedUrl { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string? ArtworkUrl { get; set; }
    public string? Description { get; set; }
    public bool AutoDownload { get; set; }
    public bool AutoAddToInbox { get; set; } = true;
    public double DefaultSpeed { get; set; } = 1.0;
    public bool IsDeleted { get; set; }
    public long UpdatedAt { get; set; }
}

public sealed class EpisodeStateDto
{
    public string EpisodeId { get; set; } = string.Empty;
    public bool Played { get; set; }
    public int InboxState { get; set; }
    public long PositionMs { get; set; }
    public long UpdatedAt { get; set; }
}

public sealed class PodcastSyncRequest
{
    public long SinceMs { get; set; }
    public List<PodcastSubscriptionDto> Subscriptions { get; set; } = [];
    public List<EpisodeStateDto> EpisodeStates { get; set; } = [];
}

public sealed class PodcastSyncResponse
{
    public long ServerTimeMs { get; set; }
    public List<PodcastSubscriptionDto> Subscriptions { get; set; } = [];
    public List<EpisodeStateDto> EpisodeStates { get; set; } = [];
}

public sealed class UserPreferencesDto
{
    public string Json { get; set; } = "{}";
    public long UpdatedAt { get; set; }
}

public sealed class MediaRequestDto
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string? Album { get; set; }
    public string Kind { get; set; } = "music";
    public string? ExternalId { get; set; }
    public string? SourceUrl { get; set; }
    public string? Notes { get; set; }
    public string? Username { get; set; }
    public string Status { get; set; } = "pending";
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
}

public sealed class CreateMediaRequestDto
{
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string? Album { get; set; }
    public string Kind { get; set; } = "music";
    public string? ExternalId { get; set; }
    public string? SourceUrl { get; set; }
    public string? Notes { get; set; }
}

public sealed class UpdateMediaRequestDto
{
    public string? Title { get; set; }
    public string? Artist { get; set; }
    public string? Album { get; set; }
    public string? Kind { get; set; }
    public string? Notes { get; set; }
    public string? Status { get; set; }
}

public sealed class SmartMixItemDto
{
    public Guid Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string? Album { get; set; }
    public Guid? AlbumId { get; set; }
    public Guid? ArtistId { get; set; }
    public long? RunTimeTicks { get; set; }
}

public sealed class SmartMixResponse
{
    public string Name { get; set; } = string.Empty;
    public string MixType { get; set; } = string.Empty;
    public string Source { get; set; } = "jellyfin";
    public long GeneratedAtMs { get; set; }
    public List<SmartMixItemDto> Items { get; set; } = [];
}

public sealed class MixCardDto
{
    public string Id { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string Category { get; set; } = "core";
    public string AccentHex { get; set; } = "#5B4B8A";
    public Guid? ArtworkItemId { get; set; }
    public List<Guid> PreviewArtworkIds { get; set; } = [];
}

public sealed class FollowedArtistsDto
{
    public List<string> Artists { get; set; } = [];
    public long UpdatedAt { get; set; }
}
