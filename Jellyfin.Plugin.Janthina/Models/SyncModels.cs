namespace Jellyfin.Plugin.Janthina.Models;

public sealed class FeatureFlags
{
    public bool PodcastSync { get; set; } = true;
    public bool SmartMixes { get; set; } = true;
    public bool PreferencesSync { get; set; } = true;
    public bool MediaRequests { get; set; } = true;
    public bool AudioMuse { get; set; }
    public bool MixBias { get; set; } = true;
    public bool ListeningStats { get; set; } = true;
}

public sealed class ListeningStatEntryDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int Plays { get; set; }
}

public sealed class ListeningStatsResponse
{
    public string Period { get; set; } = "month";
    public long PeriodStartMs { get; set; }
    public long EarliestEventMs { get; set; }
    public bool IsPartialPeriod { get; set; }
    public int TotalPlays { get; set; }
    public int EstimatedMinutes { get; set; }
    public List<ListeningStatEntryDto> TopTracks { get; set; } = [];
    public List<ListeningStatEntryDto> TopArtists { get; set; } = [];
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
    // Null means omitted. False and zero are edits, including completion resets.
    public bool? Played { get; set; }
    public int? InboxState { get; set; }
    public long? PositionMs { get; set; }
    public long? PlayedUpdatedAt { get; set; }
    public long? InboxUpdatedAt { get; set; }
    public long? PositionUpdatedAt { get; set; }
    public long UpdatedAt { get; set; }
}

public sealed class PodcastSyncRequest
{
    public int? CursorVersion { get; set; }
    public long SinceMs { get; set; }
    public List<PodcastSubscriptionDto> Subscriptions { get; set; } = [];
    public List<EpisodeStateDto> EpisodeStates { get; set; } = [];
}

public sealed class PodcastSyncResponse
{
    public const int CurrentVersion = 2;
    public int CursorVersion { get; set; } = CurrentVersion;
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

// --- Sprint 6: Recommendations, Mixes, Explainability & Telemetry ---

public sealed class SpeedDialTileDto
{
    public string Id { get; set; } = string.Empty;
    public string TileType { get; set; } = "mix"; // pinned | song | album | artist | playlist | mix
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string? Badge { get; set; } // MIX | MOOD | KIDS | HOLIDAY
    public string Lane { get; set; } = "adult"; // adult | kids
    public double Score { get; set; }
    public string? Endpoint { get; set; }
    public string? MixId { get; set; }
    public Guid? ArtworkItemId { get; set; }
    public List<Guid> PreviewArtworkIds { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    public List<string> TrackIds { get; set; } = [];
}

public sealed class SpeedDialResponse
{
    public string? ActiveMood { get; set; }
    public bool ChristmasActive { get; set; }
    public int KidsQuota { get; set; } = 2;
    public bool FromCache { get; set; }
    public bool DegradedFallback { get; set; }
    public long GeneratedAtMs { get; set; }
    public List<SpeedDialTileDto> Tiles { get; set; } = [];
    public MixDebugReportDto? Debug { get; set; }
}

public sealed class MixHubSectionDto
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public List<MixCardDto> Mixes { get; set; } = [];
}

public sealed class MixHubResponse
{
    public bool ChristmasActive { get; set; }
    public long GeneratedAtMs { get; set; }
    public List<MixHubSectionDto> Sections { get; set; } = [];
}

public sealed class RecommendationMixResponse
{
    public string MixId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string Lane { get; set; } = "adult";
    public string Badge { get; set; } = "MIX";
    public string Source { get; set; } = "jellyfin";
    public bool FromCache { get; set; }
    public long GeneratedAtMs { get; set; }
    public List<SmartMixItemDto> Items { get; set; } = [];
    public MixDebugReportDto? Debug { get; set; }
}

public sealed class RadioRequestDto
{
    public Guid SeedItemId { get; set; }
    public List<Guid> RecentCompletedIds { get; set; } = [];
    public List<Guid> EarlySkippedIds { get; set; } = [];
    public int Limit { get; set; } = 25;
}

public sealed class DebugTrackScoreDto
{
    public string ItemId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public double Score { get; set; }
    public double ClapSim { get; set; }
    public double Affinity { get; set; }
    public double Recency { get; set; }
    public double Context { get; set; }
    public string Slice { get; set; } = "Core";
}

public sealed class DebugDroppedCandidateDto
{
    public string ItemId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

public sealed class MixDebugReportDto
{
    public string Recipe { get; set; } = string.Empty;
    public string Lane { get; set; } = "adult";
    public List<string> ActiveTags { get; set; } = [];
    public string? AudioMuseQuery { get; set; }
    public long GenerationTimeMs { get; set; }
    public int FetchedCount { get; set; }
    public int FilteredCount { get; set; }
    public int SelectedCount { get; set; }
    public List<DebugTrackScoreDto> IncludedTracks { get; set; } = [];
    public List<DebugDroppedCandidateDto> DroppedCandidates { get; set; } = [];
}

public sealed class TelemetryEventDto
{
    public string EventType { get; set; } = string.Empty;
    public string? ItemId { get; set; }
    public string? PayloadJson { get; set; }
    public long CreatedAt { get; set; }
}

public sealed class TelemetryBatchRequest
{
    public List<TelemetryEventDto> Events { get; set; } = [];
}

public sealed class ExclusionRequestDto
{
    public string ItemKind { get; set; } = "song";
}

public sealed record ExclusionEntryDto(string ItemKind, string ItemId);

public sealed class ExclusionsResponse
{
    public List<ExclusionEntryDto> Items { get; set; } = [];
    public List<string> ItemIds { get; set; } = [];
}
