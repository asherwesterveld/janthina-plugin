using System.Diagnostics;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Janthina.Configuration;
using Jellyfin.Plugin.Janthina.Data;
using Jellyfin.Plugin.Janthina.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Jellyfin.Plugin.Janthina.Tests")]

namespace Jellyfin.Plugin.Janthina.Services;

/// <summary>
/// Sprint 6 per-user recommendation engine implementing:
/// - 4-tier multi-label tag resolution (adult / kids / christmas / halloween / soundtrack)
/// - Two-tier seasonality (explicit Christmas window + Day-of-Year +/-14d boost)
/// - Per-lane independent affinity normalization
/// - Cold-start 10-track minimum floor with graceful spacing/bleed relaxation
/// - Speed Dial 4-factor ranking, Kids quota, seasonal borrowing, Jaccard dedup
/// - Stale-while-revalidate caching & ?debug=true explainability payloads
/// </summary>
public sealed class RecommendationEngine
{
    public sealed record TrackCandidate(
        Guid Id,
        string Title,
        string Artist,
        string? PrimaryArtistId,
        string? Album,
        Guid? AlbumId,
        Guid? ArtistId,
        long? RunTimeTicks,
        DateTime DateCreated,
        string[] Genres,
        HashSet<string> Tags,
        int Plays,
        bool IsFavorite,
        DateTime? LastPlayedUtc,
        int EarlySkips,
        double HouseholdOtherUserPlays,
        double ClapSim = 0.0,
        double Affinity = 0.0,
        double Recency = 0.0,
        double Context = 0.0,
        Guid[]? ArtistIds = null);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly Dictionary<string, string> MoodQueries = new(StringComparer.OrdinalIgnoreCase)
    {
        ["energize"] = "energetic upbeat driving high energy music",
        ["chill"] = "chill relaxed mellow atmospheric calm music",
        ["focus"] = "instrumental ambient focus study concentration music",
        ["workout"] = "fast intense workout gym pump up music",
        ["sad"] = "sad melancholic emotional slow introspective music",
        ["late-night"] = "moody nocturnal late night downtempo music"
    };

    private readonly JanthinaStore _store;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly AudioMuseClient _audioMuse;

    public RecommendationEngine(
        JanthinaStore store,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        AudioMuseClient audioMuse)
    {
        _store = store;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _audioMuse = audioMuse;
        _loadLibrary = LoadLibraryAsync;
    }

    private readonly Func<Guid, PluginConfiguration, CancellationToken, Task<List<TrackCandidate>>> _loadLibrary;

    internal RecommendationEngine(JanthinaStore store, Func<List<TrackCandidate>> load)
        : this(store, null!, null!, null!, null!)
    {
        _loadLibrary = (_, _, _) => Task.FromResult(load());
    }

    // =========================================================================
    // Pure Static Helpers (Unit-Testable)
    // =========================================================================

    /// <summary>
    /// 4-tier tag precedence:
    /// 1) Explicit item tag `janthina:*`
    /// 2) Genre mapping (configurable)
    /// 3) Designated Library ID
    /// 4) Inherited Artist/Album tags
    /// Defaults to implicit `adult` if `kids` is absent.
    /// </summary>
    public static HashSet<string> ResolveTags(
        IEnumerable<string>? itemTags,
        IEnumerable<string>? itemGenres,
        string? libraryId,
        IEnumerable<string>? inheritedTags,
        string[]? kidsGenres = null,
        string[]? christmasGenres = null,
        string[]? halloweenGenres = null,
        string[]? soundtrackGenres = null,
        string[]? kidsLibraryIds = null,
        string[]? holidayLibraryIds = null)
    {
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Tier 4: Inherited Artist/Album tags
        if (inheritedTags is not null)
        {
            foreach (var t in inheritedTags)
            {
                if (!string.IsNullOrWhiteSpace(t))
                {
                    tags.Add(t.Trim().ToLowerInvariant());
                }
            }
        }

        // Tier 3: Designated Library ID
        if (!string.IsNullOrWhiteSpace(libraryId))
        {
            if (kidsLibraryIds is not null && kidsLibraryIds.Any(id => string.Equals(id?.Trim(), libraryId.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                tags.Add("kids");
            }

            if (holidayLibraryIds is not null && holidayLibraryIds.Any(id => string.Equals(id?.Trim(), libraryId.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                tags.Add("christmas");
            }
        }

        // Tier 2: Genre mapping
        var effKidsGenres = kidsGenres ?? ["Kids", "Children's", "Lullaby", "Disney", "Family"];
        var effXmasGenres = christmasGenres ?? ["Christmas", "Holiday", "Xmas"];
        var effHalloGenres = halloweenGenres ?? ["Halloween"];
        var effOstGenres = soundtrackGenres ?? ["Soundtrack", "Score", "Video Game", "Musical"];

        if (itemGenres is not null)
        {
            foreach (var g in itemGenres)
            {
                if (string.IsNullOrWhiteSpace(g)) continue;
                var gt = g.Trim();
                if (effKidsGenres.Any(k => string.Equals(k, gt, StringComparison.OrdinalIgnoreCase))) tags.Add("kids");
                if (effXmasGenres.Any(k => string.Equals(k, gt, StringComparison.OrdinalIgnoreCase))) tags.Add("christmas");
                if (effHalloGenres.Any(k => string.Equals(k, gt, StringComparison.OrdinalIgnoreCase))) tags.Add("halloween");
                if (effOstGenres.Any(k => string.Equals(k, gt, StringComparison.OrdinalIgnoreCase))) tags.Add("soundtrack");
            }
        }

        // Tier 1: Explicit item tag overrides
        var hasExplicitAdult = false;
        if (itemTags is not null)
        {
            foreach (var raw in itemTags)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var t = raw.Trim().ToLowerInvariant();
                if (t == "janthina:adult")
                {
                    hasExplicitAdult = true;
                    tags.Add("adult");
                }
                else if (t.StartsWith("janthina:", StringComparison.Ordinal))
                {
                    var label = t["janthina:".Length..].Trim();
                    if (label.Length > 0)
                    {
                        tags.Add(label);
                    }
                }
            }
        }

        if (hasExplicitAdult)
        {
            tags.Remove("kids");
        }

        if (!tags.Contains("kids"))
        {
            tags.Add("adult");
        }

        return tags;
    }

    public static bool IsInSeasonalWindow(DateTime now, int startMonth, int startDay, int endMonth, int endDay)
    {
        var cur = now.Month * 100 + now.Day;
        var start = Math.Clamp(startMonth, 1, 12) * 100 + Math.Clamp(startDay, 1, 31);
        var end = Math.Clamp(endMonth, 1, 12) * 100 + Math.Clamp(endDay, 1, 31);

        if (start <= end)
        {
            return cur >= start && cur <= end;
        }

        // Wraps across New Year (e.g. Nov 15 - Jan 6)
        return cur >= start || cur <= end;
    }

    public static (int StartM, int StartD, int EndM, int EndD) ParseSeasonalWindow(
        string? raw,
        int defaultStartM,
        int defaultStartD,
        int defaultEndM,
        int defaultEndD)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (defaultStartM, defaultStartD, defaultEndM, defaultEndD);
        }

        var parts = raw.Split('-', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && parts[0].Length == 4 && parts[1].Length == 4 &&
            int.TryParse(parts[0][..2], out var sm) && int.TryParse(parts[0][2..], out var sd) &&
            int.TryParse(parts[1][..2], out var em) && int.TryParse(parts[1][2..], out var ed))
        {
            return (sm, sd, em, ed);
        }

        return (defaultStartM, defaultStartD, defaultEndM, defaultEndD);
    }

    public static double ComputeDayOfYearBoost(DateTime nowUtc, DateTime? lastPlayedUtc)
    {
        if (!lastPlayedUtc.HasValue) return 0.0;
        var lp = lastPlayedUtc.Value;
        if (lp.Year >= nowUtc.Year) return 0.0;

        var diff = Math.Abs(nowUtc.DayOfYear - lp.DayOfYear);
        var wrappedDiff = Math.Min(diff, 365 - diff);
        return wrappedDiff <= 14 ? 0.25 : 0.0;
    }

    public static double ComputeRawAffinity(int plays, bool isFavorite, int earlySkips)
    {
        return (1.0 * plays) + (isFavorite ? 3.0 : 0.0) - (2.5 * earlySkips);
    }

    /// <summary>
    /// Normalizes affinity scores independently to [0, 1] per lane (`adult` vs `kids`).
    /// </summary>
    public static Dictionary<Guid, double> NormalizeAffinityByLane(IReadOnlyList<TrackCandidate> candidates)
    {
        var result = new Dictionary<Guid, double>(candidates.Count);
        foreach (var lane in new[] { "adult", "kids" })
        {
            var laneItems = candidates
                .Where(c => lane == "kids" ? c.Tags.Contains("kids") : !c.Tags.Contains("kids"))
                .ToList();
            if (laneItems.Count == 0) continue;

            var raws = laneItems.Select(c => ComputeRawAffinity(c.Plays, c.IsFavorite, c.EarlySkips)).ToList();
            var min = Math.Min(0.0, raws.Min());
            var max = Math.Max(1.0, raws.Max());
            var range = max - min;

            for (var i = 0; i < laneItems.Count; i++)
            {
                var norm = range > 0.0001 ? Math.Clamp((raws[i] - min) / range, 0.0, 1.0) : 0.0;
                result[laneItems[i].Id] = norm;
            }
        }

        return result;
    }

    public static double JaccardOverlap(ISet<string> a, ISet<string> b)
    {
        if (a.Count == 0 && b.Count == 0) return 0.0;
        var intersection = a.Count(b.Contains);
        var union = a.Count + b.Count - intersection;
        return union <= 0 ? 0.0 : (double)intersection / union;
    }

    /// <summary>
    /// Selects up to `targetCount` tracks enforcing a 10-track cold-start floor:
    /// Relaxes artist spacing (4 -> 2 -> 1), then cross-household bleed cap (15%).
    /// Returns empty if still fewer than 10 tracks.
    /// </summary>
    public static (List<TrackCandidate> Selected, int RelaxedSpacing, bool RelaxedBleed) SelectWithColdStartFloor(
        IReadOnlyList<(TrackCandidate Track, double Score, string Slice)> ranked,
        int targetCount = 25,
        int minTracks = 10,
        double maxCrossHouseholdBleedRatio = 0.15)
    {
        foreach (var spacing in new[] { 4, 2, 1 })
        {
            var picked = PickTracks(ranked, targetCount, spacing, enforceBleedCap: true, maxCrossHouseholdBleedRatio);
            if (picked.Count >= minTracks)
            {
                return (picked, spacing, false);
            }
        }

        var relaxed = PickTracks(ranked, targetCount, 1, enforceBleedCap: false, 1.0);
        if (relaxed.Count >= minTracks)
        {
            return (relaxed, 1, true);
        }

        return ([], 1, true);
    }

    private static List<TrackCandidate> PickTracks(
        IReadOnlyList<(TrackCandidate Track, double Score, string Slice)> ranked,
        int targetCount,
        int artistSpacing,
        bool enforceBleedCap,
        double maxBleedRatio)
    {
        var selected = new List<TrackCandidate>();
        var usedIds = new HashSet<Guid>();
        var bleedLimit = Math.Max(1, (int)Math.Ceiling(targetCount * maxBleedRatio));
        var bleedCount = 0;

        foreach (var (track, _, _) in ranked)
        {
            if (selected.Count >= targetCount) break;
            if (usedIds.Contains(track.Id)) continue;

            var isBleed = track.Plays == 0 && track.HouseholdOtherUserPlays >= 3;
            if (enforceBleedCap && isBleed && bleedCount >= bleedLimit) continue;

            var tooClose = false;
            var checkStart = Math.Max(0, selected.Count - artistSpacing);
            for (var i = checkStart; i < selected.Count; i++)
            {
                if (string.Equals(selected[i].Artist, track.Artist, StringComparison.OrdinalIgnoreCase))
                {
                    tooClose = true;
                    break;
                }
            }

            if (tooClose) continue;

            selected.Add(track);
            usedIds.Add(track.Id);
            if (isBleed) bleedCount++;
        }

        return selected;
    }

    // =========================================================================
    // Live Engine Endpoints
    // =========================================================================

    public async Task<SpeedDialResponse> BuildSpeedDialAsync(
        Guid userId,
        string? mood,
        int? kidsQuotaOverride,
        string? christmasWindow,
        bool debug,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var now = DateTime.UtcNow;
        var (sm, sd, em, ed) = ParseSeasonalWindow(
            christmasWindow,
            cfg.DefaultChristmasStartMonth,
            cfg.DefaultChristmasStartDay,
            cfg.DefaultChristmasEndMonth,
            cfg.DefaultChristmasEndDay);
        var xmasActive = IsInSeasonalWindow(now, sm, sd, em, ed);
        var kidsQuota = Math.Clamp(kidsQuotaOverride ?? cfg.DefaultKidsSpeedDialQuota, 0, 4);
        var normMood = string.IsNullOrWhiteSpace(mood) ? null : mood.Trim().ToLowerInvariant();
        var cacheKey = $"speeddial:{userId:N}:{normMood ?? "all"}:{kidsQuota}:{(xmasActive ? 1 : 0)}";

        var allCandidates = await LoadUserCandidatesAsync(userId, cfg, ct).ConfigureAwait(false);

        var impressions = await _store.GetRecentImpressionsAsync(userId, JanthinaStore.NowMs() - 24L * 3600 * 1000).ConfigureAwait(false);

        var dropped = new List<DebugDroppedCandidateDto>();
        var activePool = new List<TrackCandidate>();
        foreach (var c in allCandidates)
        {

            if (c.Tags.Contains("christmas") && !xmasActive && normMood != "christmas")
            {
                if (debug) dropped.Add(new() { ItemId = c.Id.ToString("N"), Title = c.Title, Artist = c.Artist, Reason = "Tag: christmas (out of window)" });
                continue;
            }

            if (normMood == "kids" && !c.Tags.Contains("kids")) continue;
            if (normMood == "christmas" && !c.Tags.Contains("christmas")) continue;

            activePool.Add(c);
        }

        // Build candidate tiles: mixes + direct anchors
        var tiles = new List<SpeedDialTileDto>();
        var usedMixTrackSets = new List<HashSet<string>>();
        var usedArtists = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        double FatiguePenalty(string tileId)
        {
            var count = impressions.GetValueOrDefault(tileId, 0);
            return Math.Min(1.0, count / 5.0);
        }

        // 1. Add seasonal mixes when active
        if (xmasActive && (normMood is null || normMood == "christmas"))
        {
            var xmasMix = await BuildMixSummaryTileAsync(userId, "christmas", allCandidates, "HOLIDAY", "adult", cfg, ct, xmasActive, debug).ConfigureAwait(false);
            if (xmasMix is not null)
            {
                tiles.Add(xmasMix);
                usedMixTrackSets.Add(new HashSet<string>(xmasMix.TrackIds));
            }
        }

        // 2. Bounded Kids quota (0..4, default 2)
        if (normMood is null && kidsQuota > 0)
        {
            var kidsCandidates = activePool.Where(c => c.Tags.Contains("kids"))
                .OrderByDescending(c => c.Affinity * 0.6 + c.Recency * 0.4)
                .ToList();
            var kidsTile = await BuildMixSummaryTileAsync(userId, "kids-favorites", allCandidates, "KIDS", "kids", cfg, ct, xmasActive, debug).ConfigureAwait(false);
            if (kidsTile is not null)
            {
                tiles.Add(kidsTile);
                usedMixTrackSets.Add(new HashSet<string>(kidsTile.TrackIds));
            }

            foreach (var kc in kidsCandidates)
            {
                if (tiles.Count(t => t.Lane == "kids") >= kidsQuota) break;
                var artistKey = kc.PrimaryArtistId ?? kc.Artist;
                if (!usedArtists.Add(artistKey)) continue;
                tiles.Add(MakeTrackTile(kc, "kids"));
            }
        }

        // 3. Adult / mood mixes with Jaccard <= 0.35 dedup
        var mixIdsToTry = normMood switch
        {
            "kids" => new[] { "kids-favorites", "kids-dance", "kids-bedtime" },
            "christmas" => new[] { "christmas", "kids-christmas" },
            not null when MoodQueries.ContainsKey(normMood) => [normMood],
            null => ["supermix", "discover", "forgotten-favorites", "recently-added", "deep-cuts", "chill", "energize"],
            _ => []
        };

        foreach (var mixId in mixIdsToTry)
        {
            var badge = MoodQueries.ContainsKey(mixId) ? "MOOD"
                : mixId.StartsWith("kids-", StringComparison.Ordinal) ? "KIDS"
                : mixId.Contains("christmas", StringComparison.Ordinal) ? "HOLIDAY"
                : "MIX";
            var lane = mixId.StartsWith("kids-", StringComparison.Ordinal) ? "kids" : "adult";
            var tile = await BuildMixSummaryTileAsync(userId, mixId, allCandidates, badge, lane, cfg, ct, xmasActive, debug).ConfigureAwait(false);
            if (tile is null) continue;

            var trackSet = new HashSet<string>(tile.TrackIds);
            if (usedMixTrackSets.Any(existing => JaccardOverlap(existing, trackSet) > 0.35))
            {
                if (debug) dropped.Add(new() { ItemId = tile.Id, Title = tile.Title, Artist = "Auto-Mix", Reason = "Jaccard > 35%" });
                continue;
            }

            tile.Score = Math.Max(0.1, tile.Score - 0.15 * FatiguePenalty(tile.Id));
            tiles.Add(tile);
            usedMixTrackSets.Add(trackSet);
        }

        // 4. Direct adult anchors (max 1 tile per primaryArtistId)
        var anchorPool = activePool
            .Where(c => normMood is null or "kids" or "christmas" || tiles.Any(t => t.TrackIds.Contains(c.Id.ToString("N"))))
            .Where(c => normMood == "kids" ? c.Tags.Contains("kids") : !c.Tags.Contains("kids"))
            .Select(c => (Track: c, Score: (0.40 * c.Affinity) + (0.25 * c.Recency) + (0.20 * c.Context) - (0.15 * FatiguePenalty(c.Id.ToString("N")))))
            .OrderByDescending(x => x.Score)
            .ToList();

        foreach (var (track, score) in anchorPool)
        {
            if (tiles.Count >= 18) break;
            var artistKey = track.PrimaryArtistId ?? track.Artist;
            if (!usedArtists.Add(artistKey)) continue;
            var tile = MakeTrackTile(track, track.Tags.Contains("kids") ? "kids" : "adult");
            tile.Score = score;
            tiles.Add(tile);
        }

        sw.Stop();
        var response = new SpeedDialResponse
        {
            ActiveMood = normMood,
            ChristmasActive = xmasActive,
            KidsQuota = kidsQuota,
            GeneratedAtMs = JanthinaStore.NowMs(),
            Tiles = tiles,
            Debug = debug
                ? new MixDebugReportDto
                {
                    Recipe = normMood is null ? "SpeedDial" : $"SpeedDial:{normMood}",
                    Lane = normMood == "kids" ? "kids" : "adult",
                    ActiveTags = xmasActive ? ["adult", "christmas"] : ["adult"],
                    GenerationTimeMs = sw.ElapsedMilliseconds,
                    FetchedCount = allCandidates.Count,
                    FilteredCount = activePool.Count,
                    SelectedCount = tiles.Count,
                    DroppedCandidates = dropped.Take(40).ToList()
                }
                : null
        };

        if (!debug) await _store.SetCacheAsync(cacheKey, JsonSerializer.Serialize(response, JsonOptions)).ConfigureAwait(false);
        return response;
    }

    public async Task<MixHubResponse> BuildMixHubAsync(
        Guid userId,
        string? christmasWindow,
        CancellationToken ct = default)
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var now = DateTime.UtcNow;
        var (sm, sd, em, ed) = ParseSeasonalWindow(
            christmasWindow,
            cfg.DefaultChristmasStartMonth,
            cfg.DefaultChristmasStartDay,
            cfg.DefaultChristmasEndMonth,
            cfg.DefaultChristmasEndDay);
        var xmasActive = IsInSeasonalWindow(now, sm, sd, em, ed);
        var pool = await LoadUserCandidatesAsync(userId, cfg, ct).ConfigureAwait(false);

        var sections = new List<MixHubSectionDto>();

        async Task AddSection(string id, string title, IEnumerable<(string MixId, string Badge, string Lane)> defs)
        {
            var cards = new List<MixCardDto>();
            foreach (var (mixId, badge, lane) in defs)
            {
                var tile = await BuildMixSummaryTileAsync(userId, mixId, pool, badge, lane, cfg, ct, xmasActive).ConfigureAwait(false);
                if (tile is null) continue;
                cards.Add(new MixCardDto
                {
                    Id = tile.MixId ?? mixId,
                    Endpoint = $"Recommendations/Mix/{mixId}",
                    Title = tile.Title,
                    Subtitle = tile.Subtitle,
                    Category = id,
                    ArtworkItemId = tile.ArtworkItemId,
                    PreviewArtworkIds = tile.PreviewArtworkIds
                });
            }

            if (cards.Count > 0)
            {
                sections.Add(new MixHubSectionDto { Id = id, Title = title, Mixes = cards });
            }
        }

        await AddSection("mood", "By Mood",
        [
            ("energize", "MOOD", "adult"),
            ("chill", "MOOD", "adult"),
            ("focus", "MOOD", "adult"),
            ("workout", "MOOD", "adult"),
            ("sad", "MOOD", "adult"),
            ("late-night", "MOOD", "adult")
        ]).ConfigureAwait(false);

        await AddSection("library", "From Your Library",
        [
            ("supermix", "MIX", "adult"),
            ("discover", "MIX", "adult"),
            ("forgotten-favorites", "MIX", "adult"),
            ("recently-added", "MIX", "adult"),
            ("deep-cuts", "MIX", "adult"),
            ("on-repeat", "MIX", "adult")
        ]).ConfigureAwait(false);

        await AddSection("kids", "Kids",
        [
            ("kids-favorites", "KIDS", "kids"),
            ("kids-dance", "KIDS", "kids"),
            ("kids-bedtime", "KIDS", "kids")
        ]).ConfigureAwait(false);

        if (xmasActive)
        {
            await AddSection("seasonal", "Seasonal",
            [
                ("christmas", "HOLIDAY", "adult"),
                ("kids-christmas", "HOLIDAY", "kids")
            ]).ConfigureAwait(false);
        }

        return new MixHubResponse
        {
            ChristmasActive = xmasActive,
            GeneratedAtMs = JanthinaStore.NowMs(),
            Sections = sections
        };
    }

    public async Task<RecommendationMixResponse?> BuildMixAsync(
        Guid userId,
        string mixId,
        bool refresh,
        bool debug,
        CancellationToken ct = default,
        string? christmasWindow = null)
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var pool = await LoadUserCandidatesAsync(userId, cfg, ct).ConfigureAwait(false);
        var (sm, sd, em, ed) = ParseSeasonalWindow(christmasWindow, cfg.DefaultChristmasStartMonth,
            cfg.DefaultChristmasStartDay, cfg.DefaultChristmasEndMonth, cfg.DefaultChristmasEndDay);
        var active = IsInSeasonalWindow(DateTime.UtcNow, sm, sd, em, ed);
        return await SelectMixAsync(userId, mixId.Trim().ToLowerInvariant(), pool, cfg, refresh, debug, ct, active).ConfigureAwait(false);
    }

    // A card and playback share one selection. Keep its explanation separate from the public response.
    private sealed record MixSnapshot(RecommendationMixResponse Mix, MixDebugReportDto Report, bool ChristmasActive);

    private async Task<RecommendationMixResponse?> SelectMixAsync(
        Guid userId, string key, List<TrackCandidate> allCandidates, PluginConfiguration cfg,
        bool refresh, bool debug, CancellationToken ct, bool xmasActive)
    {
        var sw = Stopwatch.StartNew();
        var cacheKey = $"mix:{userId:N}:{key}";
        var now = DateTime.UtcNow;


        var isKidsMix = key.StartsWith("kids-", StringComparison.Ordinal);
        var isXmasMix = key.Contains("christmas", StringComparison.Ordinal);
        var lane = isKidsMix ? "kids" : "adult";
        var badge = MoodQueries.ContainsKey(key) ? "MOOD"
            : isKidsMix ? "KIDS"
            : isXmasMix ? "HOLIDAY"
            : "MIX";
        string? audioMuseQuery = key switch
        {
            "kids-dance" => "energetic upbeat kids dance music",
            "kids-bedtime" => "quiet gentle sleepy lullaby music",
            _ => MoodQueries.GetValueOrDefault(key)
        };
        if (audioMuseQuery is not null && string.IsNullOrWhiteSpace(cfg.AudioMuseBaseUrl)) return null;

        bool Eligible(TrackCandidate c)
        {
            if (isKidsMix != c.Tags.Contains("kids")) return false;
            if (isXmasMix ? !c.Tags.Contains("christmas") : c.Tags.Contains("christmas") && !xmasActive) return false;
            if (!isKidsMix && !isXmasMix && key != "focus" && c.Tags.Contains("soundtrack")) return false;
            return key switch
            {
                "forgotten-favorites" => (c.IsFavorite || c.Plays >= 8) && (c.LastPlayedUtc is null || c.LastPlayedUtc <= now.AddDays(-60)),
                "recently-added" => c.DateCreated >= now.AddDays(-30) && c.Plays <= 3,
                "deep-cuts" or "discover" => c.Plays <= 1,
                "on-repeat" => c.Plays >= 2,
                "supermix" or "christmas" or "kids-favorites" or "kids-christmas" => true,
                _ => audioMuseQuery is not null
            };
        }

        if (!refresh)
        {
            var cached = await _store.GetCacheAsync(cacheKey).ConfigureAwait(false);
            if (cached.HasValue && JanthinaStore.NowMs() - cached.Value.UpdatedAt < 15 * 60 * 1000)
            {
                var snapshot = JsonSerializer.Deserialize<MixSnapshot>(cached.Value.PayloadJson, JsonOptions);
                if (snapshot?.Mix is { Items.Count: >= 10 } mix && mix.MixId == key
                    && snapshot.ChristmasActive == xmasActive && snapshot.Report?.FetchedCount == allCandidates.Count)
                {
                    var remaining = mix.Items.Select(i => i.Id).ToHashSet();
                    foreach (var c in allCandidates)
                    {
                        if (remaining.Contains(c.Id) && Eligible(c)) remaining.Remove(c.Id);
                    }
                    if (remaining.Count == 0)
                    {
                        mix.FromCache = true;
                        mix.Debug = debug ? snapshot.Report : null;
                        return mix;
                    }
                }
            }
        }

        var clapIds = new Dictionary<Guid, double>();
        var source = "jellyfin";

        if (audioMuseQuery is not null && !string.IsNullOrWhiteSpace(cfg.AudioMuseBaseUrl))
        {
            var hits = await _audioMuse.SearchByTextAsync(
                cfg.AudioMuseBaseUrl,
                cfg.AudioMuseApiToken,
                audioMuseQuery,
                200,
                TimeSpan.FromSeconds(2),
                ct).ConfigureAwait(false);
            if (hits.Count > 0)
            {
                source = "audiomuse+jellyfin";
                for (var i = 0; i < hits.Count; i++)
                {
                    clapIds[hits[i]] = 1.0 - ((double)i / Math.Max(1, hits.Count));
                }
            }
        }

        var filtered = new List<(TrackCandidate Track, double Score, string Slice)>();
        var fortyEightHoursAgo = now.AddHours(-48);


        foreach (var c in allCandidates)
        {
            if (!Eligible(c) || (audioMuseQuery is not null && !clapIds.ContainsKey(c.Id))) continue;
            var clap = clapIds.GetValueOrDefault(c.Id, 0.0);
            var playedRecently48h = c.LastPlayedUtc.HasValue && c.LastPlayedUtc.Value >= fortyEightHoursAgo ? 1.0 : 0.0;
            double score;
            string slice = c.Affinity > 0.2 ? "Core" : "Discovery";

            switch (key)
            {
                case "forgotten-favorites":
                    score = c.Affinity;
                    slice = "Rediscovery";
                    break;
                case "recently-added":
                    score = 0.7 + (0.3 * c.Recency);
                    slice = "Recent";
                    break;
                case "deep-cuts":
                    score = 0.5 + (0.5 * c.Context);
                    slice = "Deep Cut";
                    break;
                case "on-repeat":
                    score = (0.6 * c.Affinity) + (0.4 * c.Recency);
                    slice = "On Repeat";
                    break;
                case "discover":
                    score = (0.65 * clap) + (0.35 * c.Context);
                    slice = "Discovery";
                    break;
                default:
                    if (audioMuseQuery is not null)
                    {
                        score = (0.45 * clap) + (0.45 * c.Affinity) - (0.10 * playedRecently48h);
                    }
                    else
                    {
                        score = (0.40 * c.Affinity) + (0.25 * c.Recency) + (0.20 * c.Context) - (0.10 * playedRecently48h);
                    }
                    break;
            }

            filtered.Add((c with { ClapSim = clap }, score, slice));
        }

        var ranked = filtered.OrderByDescending(x => x.Score).ToList();
        var (selected, _, _) = SelectWithColdStartFloor(ranked, targetCount: 25, minTracks: 10);
        if (selected.Count < 10)
        {
            return null;
        }

        sw.Stop();
        var featuredArtists = selected
            .Select(t => t.Artist)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToList();
        var subtitle = featuredArtists.Count > 0 ? $"Featuring {string.Join(", ", featuredArtists)}" : "Personalized mix";

        var response = new RecommendationMixResponse
        {
            MixId = key,
            Name = FormatMixName(key),
            Subtitle = subtitle,
            Lane = lane,
            Badge = badge,
            Source = source,
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = selected.Select(t => new SmartMixItemDto
            {
                Id = t.Id,
                Title = t.Title,
                Artist = t.Artist,
                Album = t.Album,
                AlbumId = t.AlbumId,
                ArtistId = t.ArtistId,
                RunTimeTicks = t.RunTimeTicks
            }).ToList(),
        };
        var report = new MixDebugReportDto
        {
            Recipe = FormatMixName(key),
            Lane = lane,
            ActiveTags = isXmasMix ? [lane, "christmas"] : [lane],
            AudioMuseQuery = audioMuseQuery,
            GenerationTimeMs = sw.ElapsedMilliseconds,
            FetchedCount = allCandidates.Count,
            FilteredCount = filtered.Count,
            SelectedCount = selected.Count,
            IncludedTracks = selected.Select(t =>
            {
                var r = ranked.FirstOrDefault(x => x.Track.Id == t.Id);
                return new DebugTrackScoreDto
                {
                    ItemId = t.Id.ToString("N"),
                    Title = t.Title,
                    Artist = t.Artist,
                    Score = Math.Round(r.Score, 3),
                    ClapSim = Math.Round(t.ClapSim, 3),
                    Affinity = Math.Round(t.Affinity, 3),
                    Recency = Math.Round(t.Recency, 3),
                    Context = Math.Round(t.Context, 3),
                    Slice = r.Slice ?? "Core"
                };
            }).ToList()
        };
        if (debug) response.Debug = report;
        else await _store.SetCacheAsync(cacheKey, JsonSerializer.Serialize(new MixSnapshot(response, report, xmasActive), JsonOptions)).ConfigureAwait(false);
        return response;
    }

    public async Task<RecommendationMixResponse> BuildRadioAsync(
        Guid userId,
        RadioRequestDto request,
        bool debug,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var allCandidates = await LoadUserCandidatesAsync(userId, cfg, ct).ConfigureAwait(false);


        var seed = allCandidates.FirstOrDefault(c => c.Id == request.SeedItemId);
        if (seed is null) return new RecommendationMixResponse { MixId = $"radio-{request.SeedItemId:N}", Name = "Radio" };
        var seedTags = seed.Tags;
        var isKids = seedTags.Contains("kids");
        var isXmas = seedTags.Contains("christmas");
        var earlySkippedSet = request.EarlySkippedIds.ToHashSet();

        var similarIds = new HashSet<Guid>();
        if (!string.IsNullOrWhiteSpace(cfg.AudioMuseBaseUrl))
        {
            var sim = await _audioMuse.GetSimilarTrackIdsAsync(
                cfg.AudioMuseBaseUrl,
                cfg.AudioMuseApiToken,
                request.SeedItemId,
                60,
                ct).ConfigureAwait(false);
            foreach (var id in sim) similarIds.Add(id);
        }

        var dropped = new List<DebugDroppedCandidateDto>();
        var ranked = new List<(TrackCandidate Track, double Score, string Slice)>();
        foreach (var c in allCandidates)
        {
            if (c.Id == request.SeedItemId) continue;
            if (c.Tags.Contains("soundtrack") && !seedTags.Contains("soundtrack")) continue;
            if (earlySkippedSet.Contains(c.Id)) continue;
            if (isKids && !c.Tags.Contains("kids")) continue;
            if (!isKids && c.Tags.Contains("kids")) continue;
            if (isXmas && !c.Tags.Contains("christmas")) continue;
            if (!isXmas && c.Tags.Contains("christmas")) continue;

            var simBoost = similarIds.Contains(c.Id) ? 0.55 : 0.0;
            var score = simBoost + (0.45 * c.Affinity);
            ranked.Add((c, score, simBoost > 0 ? "Seed Match" : "Rolling Anchor"));
        }

        ranked = ranked.OrderByDescending(x => x.Score).ToList();
        var (selected, _, _) = SelectWithColdStartFloor(ranked, Math.Clamp(request.Limit, 10, 50), minTracks: 1);
        sw.Stop();

        return new RecommendationMixResponse
        {
            MixId = $"radio-{request.SeedItemId:N}",
            Name = $"{seed.Title} Radio",
            Lane = isKids ? "kids" : "adult",
            Badge = isKids ? "KIDS" : (isXmas ? "HOLIDAY" : "MIX"),
            Source = similarIds.Count > 0 ? "audiomuse+jellyfin" : "jellyfin",
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = selected.Select(t => new SmartMixItemDto
            {
                Id = t.Id,
                Title = t.Title,
                Artist = t.Artist,
                Album = t.Album,
                AlbumId = t.AlbumId,
                ArtistId = t.ArtistId,
                RunTimeTicks = t.RunTimeTicks
            }).ToList(),
            Debug = debug
                ? new MixDebugReportDto
                {
                    Recipe = "RollingAnchorRadio",
                    Lane = isKids ? "kids" : "adult",
                    ActiveTags = seedTags.ToList(),
                    GenerationTimeMs = sw.ElapsedMilliseconds,
                    FetchedCount = allCandidates.Count,
                    FilteredCount = ranked.Count,
                    SelectedCount = selected.Count,
                    DroppedCandidates = dropped
                }
                : null
        };
    }

    // =========================================================================
    // Internal Helpers
    // =========================================================================

    private async Task<List<TrackCandidate>> LoadUserCandidatesAsync(
        Guid userId,
        PluginConfiguration cfg,
        CancellationToken ct)
    {
        var candidates = await _loadLibrary(userId, cfg, ct).ConfigureAwait(false);
        var excluded = await _store.GetTypedExclusionsAsync(userId).ConfigureAwait(false);
        var disliked = await _store.GetDislikedTrackIdsAsync(userId).ConfigureAwait(false);
        bool HiddenArtist(Guid id) => excluded.Contains(("artist", id.ToString("N")));
        candidates.RemoveAll(c => disliked.Contains(c.Id.ToString("N")) || disliked.Contains(c.Id.ToString("D"))
            || excluded.Contains(("song", c.Id.ToString("N")))
            || (c.AlbumId is Guid album && excluded.Contains(("album", album.ToString("N"))))
            || (c.ArtistId is Guid artist && HiddenArtist(artist))
            || c.ArtistIds?.Any(HiddenArtist) == true);
        return candidates;
    }

    private async Task<List<TrackCandidate>> LoadLibraryAsync(Guid userId, PluginConfiguration cfg, CancellationToken ct)
    {
        var user = _userManager.GetUserById(userId);
        if (user is null) return [];

        var earlySkips = await _store.GetEarlySkipCountsAsync(userId).ConfigureAwait(false);
        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true
        };
        var items = _libraryManager.GetItemList(query).OfType<Audio>().ToList();
        var now = DateTime.UtcNow;
        var isHalloweenBoost = now.Month == 10 || (now.Month == 11 && now.Day == 1);

        var artists = new Dictionary<string, MusicArtist?>(StringComparer.OrdinalIgnoreCase);
        MusicArtist? ResolveArtist(string name)
        {
            if (!artists.TryGetValue(name, out var artist))
            {
                artist = _libraryManager.GetArtist(name);
                artists.Add(name, artist);
            }
            return artist;
        }
        var list = new List<TrackCandidate>(items.Count);
        foreach (var audio in items)
        {
            var ud = _userDataManager.GetUserData(user, audio);
            var plays = ud?.PlayCount ?? 0;
            var isFav = ud?.IsFavorite ?? false;
            var lastPlayed = ud?.LastPlayedDate;
            ct.ThrowIfCancellationRequested();
            var album = audio.AlbumEntity;
            var names = (audio.Artists ?? []).Concat(audio.AlbumArtists ?? [])
                .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var credits = names.Select(ResolveArtist).OfType<MusicArtist>().ToList();
            var inherited = credits.SelectMany(a => a.Tags ?? []).Concat(album?.Tags ?? [])
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.StartsWith("janthina:", StringComparison.OrdinalIgnoreCase) ? t[9..] : t)
                .ToList();
            if (cfg.KidsLibraryIds.Length > 0 || cfg.HolidayLibraryIds.Length > 0)
            {
                foreach (var library in _libraryManager.GetCollectionFolders(audio))
                {
                    if (cfg.KidsLibraryIds.Any(id => Guid.TryParse(id, out var guid) && guid == library.Id)) inherited.Add("kids");
                    if (cfg.HolidayLibraryIds.Any(id => Guid.TryParse(id, out var guid) && guid == library.Id)) inherited.Add("christmas");
                }
            }
            var tags = ResolveTags(audio.Tags, audio.Genres, null, inherited,
                cfg.KidsGenres, cfg.ChristmasGenres, cfg.HalloweenGenres, cfg.SoundtrackGenres);
            var recency = ComputeRecencyScore(now, lastPlayed);
            var context = ComputeDayOfYearBoost(now, lastPlayed) + (isHalloweenBoost && tags.Contains("halloween") ? 0.15 : 0.0);
            var skipCount = earlySkips.GetValueOrDefault(audio.Id.ToString("N"), 0);
            var artist = names.FirstOrDefault() ?? string.Empty;
            var artistId = names.Count == 0 ? null : ResolveArtist(artist)?.Id;

            list.Add(new TrackCandidate(
                Id: audio.Id,
                Title: audio.Name ?? string.Empty,
                Artist: artist,
                PrimaryArtistId: artistId?.ToString("N") ?? artist.ToLowerInvariant(),
                Album: audio.Album,
                AlbumId: album?.Id,
                ArtistId: artistId,
                RunTimeTicks: audio.RunTimeTicks,
                DateCreated: audio.DateCreated,
                Genres: audio.Genres ?? [],
                Tags: tags,
                Plays: plays,
                IsFavorite: isFav,
                LastPlayedUtc: lastPlayed,
                EarlySkips: skipCount,
                HouseholdOtherUserPlays: 0,
                Recency: recency,
                Context: Math.Clamp(context, 0.0, 1.0),
                ArtistIds: credits.Select(a => a.Id).Distinct().ToArray()));
        }

        var normalized = NormalizeAffinityByLane(list);
        for (var i = 0; i < list.Count; i++)
        {
            list[i] = list[i] with { Affinity = normalized.GetValueOrDefault(list[i].Id, 0.0) };
        }

        return list;
    }

    private static double ComputeRecencyScore(DateTime nowUtc, DateTime? lastPlayedUtc)
    {
        if (!lastPlayedUtc.HasValue) return 0.1;
        var hours = (nowUtc - lastPlayedUtc.Value).TotalHours;
        if (hours < 3) return 0.4;
        var days = hours / 24.0;
        if (days <= 14) return 1.0;
        return Math.Max(0.1, Math.Exp(-(days - 14) / 30.0));
    }

    private async Task<SpeedDialTileDto?> BuildMixSummaryTileAsync(
        Guid userId,
        string mixId,
        List<TrackCandidate> pool,
        string badge,
        string lane,
        PluginConfiguration cfg,
        CancellationToken ct,
        bool xmasActive,
        bool debug = false)
    {
        var mix = await SelectMixAsync(userId, mixId, pool, cfg, false, debug, ct, xmasActive).ConfigureAwait(false);
        if (mix is null) return null;
        var ids = mix.Items.Select(t => t.Id).ToHashSet();
        var byId = pool.Where(t => ids.Contains(t.Id)).ToDictionary(t => t.Id);
        return MakeMixTile(mixId, mix.Name, badge, lane, mix.Items.Select(t => byId[t.Id]).ToList());
    }

    private static SpeedDialTileDto MakeMixTile(
        string mixId,
        string title,
        string badge,
        string lane,
        List<TrackCandidate> tracks)
    {
        var featured = tracks.Select(t => t.Artist)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToList();
        return new SpeedDialTileDto
        {
            Id = $"mix_{mixId}",
            TileType = "mix",
            MixId = mixId,
            Title = title,
            Subtitle = featured.Count > 0 ? $"Featuring {string.Join(", ", featured)}" : "Personalized mix",
            Badge = badge,
            Lane = lane,
            Score = tracks.Average(t => t.Affinity),
            Endpoint = $"Recommendations/Mix/{mixId}",
            ArtworkItemId = tracks.FirstOrDefault()?.Id,
            PreviewArtworkIds = tracks.Select(t => t.AlbumId ?? t.Id).Distinct().Take(4).ToList(),
            TrackIds = tracks.Select(t => t.Id.ToString("N")).ToList()
        };
    }

    private static SpeedDialTileDto MakeTrackTile(TrackCandidate c, string lane) => new()
    {
        Id = c.Id.ToString("N"),
        TileType = "song",
        Title = c.Title,
        Subtitle = c.Artist,
        Lane = lane,
        ArtworkItemId = c.AlbumId ?? c.Id,
        Tags = c.Tags.ToList(),
        TrackIds = [c.Id.ToString("N")]
    };

    private static string FormatMixName(string mixId) => mixId switch
    {
        "supermix" => "My Mix",
        "discover" => "Discover Mix",
        "forgotten-favorites" => "Forgotten Favorites",
        "recently-added" => "Recently Added",
        "deep-cuts" => "Deep Cuts",
        "on-repeat" => "On Repeat",
        "energize" => "Energize",
        "chill" => "Chill",
        "focus" => "Focus",
        "workout" => "Workout",
        "sad" => "Sad",
        "late-night" => "Late Night",
        "kids-favorites" => "Kids Favorites",
        "kids-dance" => "Kids Dance Party",
        "kids-bedtime" => "Bedtime & Lullabies",
        "christmas" => "Christmas Mix",
        "kids-christmas" => "Kids Christmas Mix",
        _ => mixId
    };
}
