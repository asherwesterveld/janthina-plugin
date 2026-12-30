using System.Collections.Concurrent;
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

    internal const int MaxSpeedDialCacheEntries = 32;
    internal static readonly TimeSpan SpeedDialCacheTtl = TimeSpan.FromMinutes(15);
    private static readonly ConcurrentDictionary<string, (SpeedDialResponse Response, DateTime CachedAtUtc)> _nextSpeedDialCache = new();
    private static readonly ConcurrentDictionary<string, byte> _prewarmInFlight = new();
    private static readonly SemaphoreSlim _prewarmConcurrency = new(2, 2);

    /// <summary>
    /// Normalizes a mood query to one of the supported presets so arbitrary
    /// query strings cannot create unbounded Speed Dial cache keys.
    /// </summary>
    public static string? NormalizeMood(string? mood)
    {
        if (string.IsNullOrWhiteSpace(mood)) return null;
        var trimmed = mood.Trim().ToLowerInvariant();
        return MoodQueries.ContainsKey(trimmed) || trimmed is "kids" or "christmas"
            ? trimmed
            : null;
    }

    internal static void ResetSpeedDialPrewarmCacheForTesting()
    {
        _nextSpeedDialCache.Clear();
        _prewarmInFlight.Clear();
    }

    internal static int SpeedDialPrewarmCacheCount => _nextSpeedDialCache.Count;

    private static void StoreSpeedDialPrewarm(string cacheKey, SpeedDialResponse response, DateTime nowUtc)
    {
        foreach (var kv in _nextSpeedDialCache)
        {
            if (nowUtc - kv.Value.CachedAtUtc > SpeedDialCacheTtl)
            {
                _nextSpeedDialCache.TryRemove(kv.Key, out _);
            }
        }
        while (_nextSpeedDialCache.Count >= MaxSpeedDialCacheEntries)
        {
            var oldestKey = _nextSpeedDialCache
                .OrderBy(kv => kv.Value.CachedAtUtc)
                .Select(kv => (string?)kv.Key)
                .FirstOrDefault();
            if (oldestKey is null || !_nextSpeedDialCache.TryRemove(oldestKey, out _))
            {
                break;
            }
        }
        _nextSpeedDialCache[cacheKey] = (response, nowUtc);
    }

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

    private static readonly Dictionary<string, string[]> MoodMetadataKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["energize"] = ["rock", "pop", "electronic", "dance", "edm", "punk", "funk", "disco", "indie", "power", "symphonic", "metal", "alternative", "upbeat", "energy", "energetic", "party"],
        ["chill"] = ["chill", "ambient", "acoustic", "folk", "lounge", "downtempo", "lo-fi", "lofi", "soft", "easy", "jazz", "soul", "r&b", "bossa", "indie", "ballad", "calm", "dream"],
        ["focus"] = ["instrumental", "ambient", "classical", "piano", "soundtrack", "score", "post-rock", "minimal", "electronic", "study", "focus", "synth", "new age", "orchestral"],
        ["workout"] = ["metal", "rock", "electronic", "edm", "dance", "hip-hop", "hip hop", "rap", "punk", "hard", "industrial", "dubstep", "trap", "gym", "workout", "power", "fast"],
        ["sad"] = ["ballad", "acoustic", "indie", "folk", "emo", "slow", "melanchol", "sad", "blues", "soul", "gothic", "dark", "alternative", "piano", "vocal"],
        ["late-night"] = ["downtempo", "ambient", "electronic", "trip-hop", "trip hop", "synthwave", "jazz", "r&b", "soul", "gothic", "dark", "nocturnal", "night", "chill", "lo-fi", "lofi"],
        ["kids-dance"] = ["dance", "pop", "party", "upbeat", "kids", "children", "disney", "fun", "happy"],
        ["kids-bedtime"] = ["lullaby", "sleep", "calm", "soft", "acoustic", "piano", "classical", "bedtime", "gentle", "quiet"]
    };

    private static double ComputeMoodMetadataScore(string moodKey, TrackCandidate c)
    {
        if (!MoodMetadataKeywords.TryGetValue(moodKey, out var keywords) || keywords.Length == 0)
        {
            return 0.0;
        }

        var matches = 0;
        foreach (var kw in keywords)
        {
            if (c.Genres.Any(g => !string.IsNullOrWhiteSpace(g) && g.Contains(kw, StringComparison.OrdinalIgnoreCase)) ||
                c.Tags.Any(t => !string.IsNullOrWhiteSpace(t) && t.Contains(kw, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(c.Album) && c.Album.Contains(kw, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(c.Title) && c.Title.Contains(kw, StringComparison.OrdinalIgnoreCase)))
            {
                matches++;
            }
        }

        return matches == 0 ? 0.0 : Math.Clamp(matches / 3.0, 0.25, 1.0);
    }

    private static double DeterministicMoodTieBreaker(string moodKey, Guid trackId)
    {
        var hash = HashCode.Combine(moodKey.ToLowerInvariant(), trackId);
        return ((uint)hash % 1000) / 1000.0;
    }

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

    internal RecommendationEngine(JanthinaStore store, Func<List<TrackCandidate>> load, IReadOnlyList<Guid>? moodHits = null)
        : this(store, null!, null!, null!, null!)
    {
        _loadLibrary = (_, _, _) => Task.FromResult(load());
        _moodHits = moodHits;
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
    private static readonly System.Text.RegularExpressions.Regex ChristmasTitlePattern = new(
        @"\b(christmas|xmas|x-mas|yuletide|grinch|santa\s+claus|jingle\s+bells?|silent\s+night|o\s+holy\s+night|frosty\s+the\s+snowman|rudolph|deck\s+the\s+halls|feliz\s+navidad|sleigh\s+ride|winter\s+wonderland|hark!?\s+the\s+herald|little\s+drummer\s+boy|away\s+in\s+a\s+manger|god\s+rest\s+ye|we\s+wish\s+you\s+a\s+merry|let\s+it\s+snow|silver\s+bells|carol\s+of\s+the\s+bells|holly\s+jolly|mistletoe)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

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
        string[]? holidayLibraryIds = null,
        IEnumerable<string>? artistTags = null,
        IEnumerable<string>? albumGenres = null,
        string? title = null,
        string? albumTitle = null)
    {
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Tier 4a: Artist-level inheritance — explicit `janthina:*` tags only
        // (ignores bare provider style tags like TheAudioDB "christmas"/"soundtrack").
        if (artistTags is not null)
        {
            foreach (var t in artistTags)
            {
                if (!string.IsNullOrWhiteSpace(t))
                {
                    var label = t.Trim().ToLowerInvariant();
                    if (label.StartsWith("janthina:", StringComparison.Ordinal))
                    {
                        label = label[9..].Trim();
                        if (label is "kids" or "christmas" or "halloween" or "soundtrack") tags.Add(label);
                    }
                }
            }
        }

        // Tier 4b: Album-level / general inherited tags (allows bare labels for release-level curation)
        if (inheritedTags is not null)
        {
            foreach (var t in inheritedTags)
            {
                if (!string.IsNullOrWhiteSpace(t))
                {
                    var label = t.Trim().ToLowerInvariant();
                    if (label.StartsWith("janthina:", StringComparison.Ordinal)) label = label[9..].Trim();
                    if (label is "kids" or "christmas" or "halloween" or "soundtrack") tags.Add(label);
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
        var effXmasGenres = christmasGenres ?? ["Christmas", "Christmas Music", "Holiday", "Holiday Music", "Xmas"];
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

        if (albumGenres is not null)
        {
            foreach (var g in albumGenres)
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
        var hasExplicitNotChristmas = false;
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
                else if (t == "janthina:not-christmas")
                {
                    hasExplicitNotChristmas = true;
                    tags.Remove("christmas");
                }
                else if (t.StartsWith("janthina:", StringComparison.Ordinal))
                {
                    var label = t["janthina:".Length..].Trim();
                    if (label is "kids" or "christmas" or "halloween" or "soundtrack")
                    {
                        tags.Add(label);
                    }
                }
                else if (t is "christmas" or "xmas" or "holiday")
                {
                    tags.Add("christmas");
                }
            }
        }

        if (!hasExplicitNotChristmas && !tags.Contains("christmas"))
        {
            if ((!string.IsNullOrWhiteSpace(title) && ChristmasTitlePattern.IsMatch(title))
                || (!string.IsNullOrWhiteSpace(albumTitle) && ChristmasTitlePattern.IsMatch(albumTitle)))
            {
                tags.Add("christmas");
            }
        }

        if (hasExplicitAdult)
        {
            tags.Remove("kids");
        }
        if (hasExplicitNotChristmas)
        {
            tags.Remove("christmas");
        }

        if (!tags.Contains("kids"))
        {
            tags.Add("adult");
        }

        return tags;
    }

    public static bool IsInSeasonalWindow(DateTime now, int startMonth, int startDay, int endMonth, int endDay,
        int utcOffsetMinutes = 0)
    {
        var local = now.AddMinutes(Math.Clamp(utcOffsetMinutes, -840, 840));
        var cur = local.Month * 100 + local.Day;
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

        // Project actual anniversaries, not day numbers. December plays a
        // week ago are recent plays, not evidence of an annual pattern.
        var years = nowUtc.Year - lp.Year;
        for (var n = Math.Max(1, years - 1); n <= years + 1 && lp.Year + n <= 9999; n++)
        {
            if (Math.Abs((lp.Date.AddYears(n) - nowUtc.Date).Days) <= 14) return 0.25;
        }
        return 0.0;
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
        int targetCount = 50,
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
        CancellationToken ct = default,
        int utcOffsetMinutes = 0,
        bool refresh = false)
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
        var xmasActive = IsInSeasonalWindow(now, sm, sd, em, ed, utcOffsetMinutes);
        var kidsQuota = Math.Clamp(kidsQuotaOverride ?? cfg.DefaultKidsSpeedDialQuota, 0, 4);
        var normMood = NormalizeMood(mood);
        var cacheKey = $"speeddial:{userId:N}:{normMood ?? "all"}:{kidsQuota}:{(xmasActive ? 1 : 0)}";

        void TriggerNextPrewarm()
        {
            if (debug) return;
            if (_nextSpeedDialCache.TryGetValue(cacheKey, out var cached) &&
                DateTime.UtcNow - cached.CachedAtUtc <= SpeedDialCacheTtl)
            {
                return;
            }
            if (!_prewarmConcurrency.Wait(0))
            {
                // Skip speculative background work when busy.
                return;
            }
            if (!_prewarmInFlight.TryAdd(cacheKey, 0))
            {
                _prewarmConcurrency.Release();
                return;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    var next = await BuildSpeedDialCoreAsync(
                        userId, normMood, kidsQuota, xmasActive, debug: false, refresh: true, CancellationToken.None, cacheKey).ConfigureAwait(false);
                    StoreSpeedDialPrewarm(cacheKey, next, DateTime.UtcNow);
                }
                catch
                {
                    // Best-effort background prewarm
                }
                finally
                {
                    _prewarmInFlight.TryRemove(cacheKey, out _);
                    _prewarmConcurrency.Release();
                }
            });
        }

        if (!debug && refresh && _nextSpeedDialCache.TryRemove(cacheKey, out var nextReady))
        {
            if (DateTime.UtcNow - nextReady.CachedAtUtc <= SpeedDialCacheTtl)
            {
                TriggerNextPrewarm();
                return nextReady.Response;
            }
        }

        var response = await BuildSpeedDialCoreAsync(
            userId, normMood, kidsQuota, xmasActive, debug, refresh, ct, cacheKey).ConfigureAwait(false);
        if (!debug && refresh)
        {
            TriggerNextPrewarm();
        }
        return response;
    }

    private async Task<SpeedDialResponse> BuildSpeedDialCoreAsync(
        Guid userId,
        string? normMood,
        int kidsQuota,
        bool xmasActive,
        bool debug,
        bool refresh,
        CancellationToken ct,
        string cacheKey)
    {
        var sw = Stopwatch.StartNew();
        var now = DateTime.UtcNow;
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var allCandidates = await LoadUserCandidatesAsync(userId, cfg, ct).ConfigureAwait(false);
        var poolById = BuildCandidateIndex(allCandidates);

        var impressions = await _store.GetRecentImpressionsAsync(userId, JanthinaStore.NowMs() - 24L * 3600 * 1000).ConfigureAwait(false);

        var dropped = new List<DebugDroppedCandidateDto>();
        var activePool = new List<TrackCandidate>();
        foreach (var c in allCandidates)
        {

            if (c.Tags.Contains("christmas") && !xmasActive)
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

        // The soft October calendar boost is already part of Context. This
        // separate, short-lived behavior signal must not ban off-season plays.
        double RecentHalloweenPlay(TrackCandidate track)
        {
            if (!track.Tags.Contains("halloween") || track.LastPlayedUtc is not DateTime last) return 0;
            var days = (now - last).TotalDays;
            return days is >= 0 and < 14 ? 0.15 * (1 - days / 14) : 0;
        }

        // 1. Add seasonal mixes when active
        if (xmasActive && (normMood is null || normMood == "christmas"))
        {
            var xmasMix = await BuildMixSummaryTileAsync(userId, "christmas", allCandidates, poolById, "HOLIDAY", "adult", cfg, ct, xmasActive, debug, refresh).ConfigureAwait(false);
            if (xmasMix is not null)
            {
                tiles.Add(xmasMix);
                usedMixTrackSets.Add(new HashSet<string>(xmasMix.TrackIds));
            }
        }

        // 2. Bounded Kids quota (0..4, default 2)
        var holidaySlots = tiles.Any(t => t.MixId == "christmas") ? 2 : 3;
        if (normMood is null && kidsQuota > 0)
        {
            var kidsCandidates = activePool.Where(c => c.Tags.Contains("kids"))
                .OrderByDescending(c => c.Affinity * 0.6 + c.Recency * 0.4 + RecentHalloweenPlay(c))
                .ToList();
            var kidsTile = await BuildMixSummaryTileAsync(userId, "kids-favorites", allCandidates, poolById, "KIDS", "kids", cfg, ct, xmasActive, debug, refresh).ConfigureAwait(false);
            if (kidsTile is not null)
            {
                tiles.Add(kidsTile);
                if (kidsTile.Tags.Contains("christmas")) holidaySlots--;
                usedMixTrackSets.Add(new HashSet<string>(kidsTile.TrackIds));
            }

            foreach (var kc in kidsCandidates)
            {
                if (tiles.Count(t => t.Lane == "kids") >= kidsQuota) break;
                if (kc.Tags.Contains("christmas") && holidaySlots == 0) continue;
                var artistKey = kc.PrimaryArtistId ?? kc.Artist;
                if (!usedArtists.Add(artistKey)) continue;
                if (kc.Tags.Contains("christmas")) holidaySlots--;
                tiles.Add(MakeTrackTile(kc, "kids"));
            }
        }

        // 3. Adult / mood mixes with Jaccard <= 0.35 dedup
        var mixIdsToTry = normMood switch
        {
            "kids" => new[] { "kids-favorites", "kids-dance", "kids-bedtime" },
            "christmas" when xmasActive => new[] { "kids-christmas" },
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
            var tile = await BuildMixSummaryTileAsync(userId, mixId, allCandidates, poolById, badge, lane, cfg, ct, xmasActive, debug, refresh).ConfigureAwait(false);
            if (tile is null) continue;

            var trackSet = new HashSet<string>(tile.TrackIds);
            if (usedMixTrackSets.Any(existing => JaccardOverlap(existing, trackSet) > 0.35))
            {
                if (debug) dropped.Add(new() { ItemId = tile.Id, Title = tile.Title, Artist = "Auto-Mix", Reason = "Jaccard > 35%" });
                continue;
            }

            if (normMood is null && tile.Tags.Contains("christmas"))
            {
                if (holidaySlots == 0) continue;
                holidaySlots--;
            }
            tile.Score = Math.Max(0.1, tile.Score - 0.15 * FatiguePenalty(tile.Id));
            tiles.Add(tile);
            usedMixTrackSets.Add(trackSet);
        }

        // 4. Direct adult anchors (max 1 tile per primaryArtistId)
        var refreshSeed = refresh ? Environment.TickCount : 0;
        var anchorPool = activePool
            .Where(c => normMood is null or "kids" or "christmas" || tiles.Any(t => t.TrackIds.Contains(c.Id.ToString("N"))))
            .Where(c => normMood == "kids" ? c.Tags.Contains("kids") : !c.Tags.Contains("kids"))
            .Select(c => (Track: c, Score: (0.40 * c.Affinity) + (0.25 * c.Recency) + (0.20 * c.Context)
                + RecentHalloweenPlay(c) - (0.15 * FatiguePenalty(c.Id.ToString("N")))
                + (refresh ? (((uint)HashCode.Combine(refreshSeed, c.Id) % 100) / 1000.0) : 0.0)))
            .OrderByDescending(x => x.Score)
            .ToList();

        foreach (var (track, score) in anchorPool)
        {
            if (tiles.Count >= 45) break;
            var holidayAnchor = normMood is null && track.Tags.Contains("christmas");
            if (holidayAnchor && holidaySlots == 0) continue;
            var artistKey = track.PrimaryArtistId ?? track.Artist;
            if (!usedArtists.Add(artistKey)) continue;
            if (holidayAnchor) holidaySlots--;
            var tile = MakeTrackTile(track, track.Tags.Contains("kids") ? "kids" : "adult");
            tile.Score = score;
            tiles.Add(tile);
        }

        sw.Stop();
        var lanes = tiles.Select(t => t.Lane).Distinct().ToList();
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
                    Lane = lanes.Count switch { 0 => "none", 1 => lanes[0], _ => "mixed" },
                    ActiveTags = lanes.Concat(tiles.SelectMany(t => t.Tags)).Distinct().ToList(),
                    GenerationTimeMs = sw.ElapsedMilliseconds,
                    FetchedCount = allCandidates.Count,
                    FilteredCount = activePool.Count,
                    SelectedCount = tiles.Count,
                    DroppedCandidates = dropped.Take(40).ToList()
                }
                : null
        };

        return response;
    }

    public async Task<MixHubResponse> BuildMixHubAsync(
        Guid userId,
        string? christmasWindow,
        CancellationToken ct = default,
        int utcOffsetMinutes = 0)
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var now = DateTime.UtcNow;
        var (sm, sd, em, ed) = ParseSeasonalWindow(
            christmasWindow,
            cfg.DefaultChristmasStartMonth,
            cfg.DefaultChristmasStartDay,
            cfg.DefaultChristmasEndMonth,
            cfg.DefaultChristmasEndDay);
        var xmasActive = IsInSeasonalWindow(now, sm, sd, em, ed, utcOffsetMinutes);
        var pool = await LoadUserCandidatesAsync(userId, cfg, ct).ConfigureAwait(false);
        var poolById = BuildCandidateIndex(pool);

        var sections = new List<MixHubSectionDto>();

        async Task AddSection(string id, string title, IEnumerable<(string MixId, string Badge, string Lane)> defs)
        {
            var cards = new List<MixCardDto>();
            foreach (var (mixId, badge, lane) in defs)
            {
                var tile = await BuildMixSummaryTileAsync(userId, mixId, pool, poolById, badge, lane, cfg, ct, xmasActive).ConfigureAwait(false);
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
            ("rediscovery", "MIX", "adult"),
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
        string? christmasWindow = null,
        int utcOffsetMinutes = 0,
        string? bias = null,
        IReadOnlyCollection<string>? sessionSkipIds = null,
        IReadOnlyCollection<string>? sessionSaveIds = null)
    {
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var pool = await LoadUserCandidatesAsync(userId, cfg, ct).ConfigureAwait(false);
        var (sm, sd, em, ed) = ParseSeasonalWindow(christmasWindow, cfg.DefaultChristmasStartMonth,
            cfg.DefaultChristmasStartDay, cfg.DefaultChristmasEndMonth, cfg.DefaultChristmasEndDay);
        var active = IsInSeasonalWindow(DateTime.UtcNow, sm, sd, em, ed, utcOffsetMinutes);
        // Explicitly seeded radio is the only off-season recommendation exception.
        if (!active && mixId.Trim().Contains("christmas", StringComparison.OrdinalIgnoreCase)) return null;
        return await SelectMixAsync(
            userId,
            mixId.Trim().ToLowerInvariant(),
            pool,
            cfg,
            refresh,
            debug,
            ct,
            active,
            bias: bias,
            sessionSkipIds: sessionSkipIds,
            sessionSaveIds: sessionSaveIds).ConfigureAwait(false);
    }

    /// <summary>
    /// Normalizes a mix bias preset to `familiar`, `balanced`, or `explore`.
    /// </summary>
    public static string NormalizeBias(string? bias) => bias?.Trim().ToLowerInvariant() switch
    {
        "familiar" => "familiar",
        "explore" => "explore",
        _ => "balanced"
    };

    public static double ApplyBiasAndSessionScore(
        double baseScore,
        double affinity,
        int plays,
        bool isFavorite,
        string normalizedBias,
        bool skippedThisSession,
        bool savedThisSession)
    {
        var score = baseScore;
        if (normalizedBias == "familiar")
        {
            score += (isFavorite ? 0.30 : 0.0) + Math.Min(0.45, plays * 0.05) + (0.20 * affinity);
        }
        else if (normalizedBias == "explore")
        {
            score += (plays == 0 ? 0.45 : plays <= 2 ? 0.20 : -Math.Min(0.35, plays * 0.03)) - (0.15 * affinity);
        }
        if (skippedThisSession) score -= 0.75;
        if (savedThisSession) score += 0.40;
        return score;
    }

    // A card and playback share one selection. Keep its explanation separate from the public response.
    private const int MixVersion = 5;
    private sealed record MixSnapshot(RecommendationMixResponse Mix, MixDebugReportDto Report, bool ChristmasActive, int Version);
    private readonly IReadOnlyList<Guid>? _moodHits;

    private async Task<RecommendationMixResponse?> SelectMixAsync(
        Guid userId, string key, List<TrackCandidate> allCandidates, PluginConfiguration cfg,
        bool refresh, bool debug, CancellationToken ct, bool xmasActive,
        IReadOnlyDictionary<Guid, TrackCandidate>? poolById = null,
        string? bias = null,
        IReadOnlyCollection<string>? sessionSkipIds = null,
        IReadOnlyCollection<string>? sessionSaveIds = null)
    {
        var normBias = NormalizeBias(bias);
        var skipSet = sessionSkipIds is { Count: > 0 }
            ? new HashSet<string>(sessionSkipIds, StringComparer.OrdinalIgnoreCase)
            : null;
        var saveSet = sessionSaveIds is { Count: > 0 }
            ? new HashSet<string>(sessionSaveIds, StringComparer.OrdinalIgnoreCase)
            : null;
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

        string? LaneRejection(TrackCandidate c)
        {
            if (isKidsMix != c.Tags.Contains("kids")) return $"Outside {lane} lane";
            if (isXmasMix && !c.Tags.Contains("christmas")) return "Christmas tag required";
            if (!isXmasMix && c.Tags.Contains("christmas"))
                return xmasActive ? "Christmas reserved for holiday mix" : "Christmas outside window";
            if (!isKidsMix && !isXmasMix && key != "focus" && c.Tags.Contains("soundtrack")) return "Soundtrack";
            return null;
        }

        var history = allCandidates.Where(c => LaneRejection(c) is null);
        var albums = key is "deep-cuts" or "discover" ? MixSelection.PlayedAlbums(history) : [];

        int OtherPlays(TrackCandidate c) => Math.Max(0,
            albums.GetValueOrDefault(c.AlbumId ?? Guid.Empty) - (c.Plays > 0 ? 1 : 0));

        string? Rejection(TrackCandidate c) => LaneRejection(c) ?? (key switch
        {
            "forgotten-favorites" when !c.IsFavorite && c.Plays < 8 => "Not a favorite or frequent play",
            "forgotten-favorites" when c.LastPlayedUtc > now.AddDays(-60) => "Played in the last 60 days",
            "rediscovery" when !c.IsFavorite && c.Plays < 3 => "Not a favorite or repeated play",
            "rediscovery" when c.LastPlayedUtc > now.AddDays(-45) => "Played in the last 45 days",
            "recently-added" when c.DateCreated < now.AddDays(-30) || c.DateCreated > now => "Outside last 30 days",
            "recently-added" when c.Plays > 3 => "More than three plays",
            "deep-cuts" or "discover" when c.Plays > 1 => "More than one play",
            "deep-cuts" when OtherPlays(c) < 2 => "Fewer than two other tracks played on album",
            "on-repeat" when c.Plays < 2 => "Fewer than two plays",
            "forgotten-favorites" or "recently-added" or "deep-cuts" or "discover" or "on-repeat"
                or "supermix" or "christmas" or "kids-favorites" or "kids-christmas" => null,
            _ => audioMuseQuery is null ? "Unknown mix" : null
        });

        Guid? previousFirst = null;
        var candidateIndex = poolById ?? BuildCandidateIndex(allCandidates);
        {
            var cached = await _store.GetCacheAsync(cacheKey).ConfigureAwait(false);
            if (cached.HasValue && JanthinaStore.NowMs() - cached.Value.UpdatedAt < 15 * 60 * 1000)
            {
                var snapshot = JsonSerializer.Deserialize<MixSnapshot>(cached.Value.PayloadJson, JsonOptions);
                if (snapshot?.Version == MixVersion && snapshot.Mix is { Items.Count: >= 10 } mix && mix.MixId == key
                    && snapshot.ChristmasActive == xmasActive && snapshot.Report?.FetchedCount == allCandidates.Count)
                {
                    if (refresh)
                    {
                        previousFirst = mix.Items[0].Id;
                    }
                    else
                    {
                        var allStillValid = true;
                        foreach (var item in mix.Items)
                        {
                            if (!candidateIndex.TryGetValue(item.Id, out var c) || Rejection(c) is not null)
                            {
                                allStillValid = false;
                                break;
                            }
                        }

                        if (allStillValid)
                        {
                            if (debug && snapshot.Report.DroppedCandidates.Count > 0)
                            {
                                snapshot.Report.DroppedCandidates.RemoveAll(d => !Guid.TryParse(d.ItemId, out var id) || !candidateIndex.ContainsKey(id));
                            }
                            mix.FromCache = true;
                            mix.Debug = debug ? snapshot.Report : null;
                            return mix;
                        }
                    }
                }
            }
        }

        var clapIds = new Dictionary<Guid, double>();
        var source = "jellyfin";
        var useMoodMetadataFallback = false;

        if (audioMuseQuery is not null)
        {
            IReadOnlyList<Guid> hits = [];
            if (_moodHits is not null)
            {
                hits = _moodHits;
            }
            else if (!string.IsNullOrWhiteSpace(cfg.AudioMuseBaseUrl) && _audioMuse is not null)
            {
                hits = await _audioMuse.SearchByTextAsync(
                    cfg.AudioMuseBaseUrl,
                    cfg.AudioMuseApiToken,
                    audioMuseQuery,
                    200,
                    TimeSpan.FromSeconds(5),
                    ct).ConfigureAwait(false);
            }

            if (hits.Count > 0)
            {
                source = "audiomuse+jellyfin";
                for (var i = 0; i < hits.Count; i++)
                {
                    clapIds.TryAdd(hits[i], 1.0 - (double)i / hits.Count);
                }
            }
            else
            {
                useMoodMetadataFallback = true;
                source = "jellyfin-mood-fallback";
            }
        }

        var dropped = new List<DebugDroppedCandidateDto>();
        void Drop(TrackCandidate c, string reason)
        {
            if (dropped.Count >= 40) return;
            dropped.Add(new DebugDroppedCandidateDto
            {
                ItemId = c.Id.ToString("N"), Title = c.Title, Artist = c.Artist, Reason = reason
            });
        }

        var genres = key is "discover" or "supermix" ? MixSelection.TopGenres(history) : [];
        var fallbackMoodMatches = new Dictionary<Guid, double>();
        var restrictToPositiveMoodMatches = false;
        var cachedRejections = new Dictionary<Guid, string?>();
        if (useMoodMetadataFallback)
        {
            var matchedCount = 0;
            foreach (var c in allCandidates)
            {
                var rej = Rejection(c);
                cachedRejections[c.Id] = rej;
                if (rej is not null) continue;
                var moodScore = ComputeMoodMetadataScore(key, c);
                fallbackMoodMatches[c.Id] = moodScore;
                if (moodScore > 0) matchedCount++;
            }
            restrictToPositiveMoodMatches = matchedCount >= 10;
        }

        var filtered = new List<MixSelection.Ranked>();
        foreach (var c in allCandidates)
        {
            var reason = useMoodMetadataFallback
                ? cachedRejections.GetValueOrDefault(c.Id)
                : Rejection(c);
            if (reason is null && audioMuseQuery is not null && !useMoodMetadataFallback && !clapIds.ContainsKey(c.Id))
            {
                reason = "Not in mood results";
            }
            else if (reason is null && useMoodMetadataFallback && restrictToPositiveMoodMatches && fallbackMoodMatches.GetValueOrDefault(c.Id) <= 0)
            {
                reason = "No mood keyword match";
            }
            if (reason is not null)
            {
                Drop(c, reason);
                continue;
            }

            var clap = clapIds.GetValueOrDefault(c.Id);
            var moodMatch = useMoodMetadataFallback ? fallbackMoodMatches.GetValueOrDefault(c.Id) : 0.0;
            var recent = c.LastPlayedUtc >= now.AddHours(-48);
            var track = c with { ClapSim = useMoodMetadataFallback ? moodMatch : clap };
            var (score, slice) = key switch
            {
                "forgotten-favorites" => (c.Affinity, "Rediscovery"),
                "rediscovery" => ((c.IsFavorite ? 0.5 : 0) + Math.Min(0.5, c.Plays * 0.05), "Rediscovery"),
                "recently-added" => (1 - (now - c.DateCreated).TotalDays / 30, "Recently Added"),
                "deep-cuts" => (0.7 * Math.Min(1, OtherPlays(c) / 5.0) + (c.Plays == 0 ? 0.3 : 0), "Deep Cut"),
                "discover" => ((c.Genres.Any(genres.Contains) ? 0.5 : 0) + (OtherPlays(c) == 0 ? 0.3 : 0)
                    + (c.Plays == 0 ? 0.2 : 0), "Discovery"),
                "on-repeat" => (0.35 * c.Affinity + 0.65 * (recent ? 1 : c.Recency), "On Repeat"),
                "kids-favorites" => (c.Affinity, "Kids Favorites"),
                "christmas" or "kids-christmas" => (0.8 * c.Affinity + 0.2 * c.Context, "Christmas"),
                "supermix" => (0.5 * c.Affinity + 0.25 * c.Recency + 0.15 * c.Context - (recent ? 0.1 : 0),
                    c.LastPlayedUtc >= now.AddDays(-30) && c.Affinity > 0.2 ? "Recent"
                    : c.IsFavorite ? "Favorites"
                    : c.Plays > 0 && c.LastPlayedUtc < now.AddDays(-30) && c.Genres.Any(genres.Contains)
                        ? "Rediscovery" : "Library"),
                _ when useMoodMetadataFallback => (
                    (0.55 * moodMatch) + (0.35 * c.Affinity) + (0.10 * DeterministicMoodTieBreaker(key, c.Id)) - (recent ? 0.08 : 0),
                    moodMatch > 0 ? "Mood Match" : "Discovery"),
                _ => (0.45 * clap + 0.45 * c.Affinity - (recent ? 0.1 : 0), c.Affinity > 0.2 ? "Core" : "Discovery")
            };
            var idStr = c.Id.ToString("N");
            var adjustedScore = ApplyBiasAndSessionScore(
                score,
                c.Affinity,
                c.Plays,
                c.IsFavorite,
                normBias,
                skipSet?.Contains(idStr) == true,
                saveSet?.Contains(idStr) == true);
            filtered.Add(new(track, adjustedScore, slice));
        }

        // An explicit refresh rotates a tied opener; enumeration order never breaks ties.
        var ranked = filtered.OrderByDescending(x => x.Score).ThenBy(x => x.Track.Id == previousFirst)
            .ThenBy(x => x.Track.Id).ToList();
        var picks = MixSelection.Pick(ranked, audioMuseQuery is not null, key == "supermix");
        var minPicks = key == "rediscovery" ? 8 : 10;
        if (picks.Count < minPicks) return null;
        var selected = picks.Select(r => r.Track).ToList();
        var selectedIds = selected.Select(t => t.Id).ToHashSet();
        foreach (var row in ranked)
        {
            if (dropped.Count >= 40) break;
            if (!selectedIds.Contains(row.Track.Id)) Drop(row.Track, picks.Count < 50 ? "Artist spacing" : "Outside final 50");
        }

        sw.Stop();
        var featuredArtists = selected
            .Select(t => t.Artist)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();
        var subtitle = featuredArtists.Count > 0 ? string.Join(", ", featuredArtists) : "Personalized mix";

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
            DroppedCandidates = dropped,
            IncludedTracks = picks.Select(r =>
            {
                var t = r.Track;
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
                    Slice = r.Slice
                };
            }).ToList()
        };
        if (debug) response.Debug = report;
        else await _store.SetCacheAsync(cacheKey, JsonSerializer.Serialize(new MixSnapshot(response, report, xmasActive, MixVersion), JsonOptions)).ConfigureAwait(false);
        return response;
    }

    private static double RadioMatch(TrackCandidate candidate, TrackCandidate anchor)
    {
        bool HasArtist(Guid id) => id != Guid.Empty &&
            (anchor.ArtistId == id || anchor.ArtistIds?.Contains(id) == true);
        var artist = (candidate.ArtistId is Guid id && HasArtist(id)) ||
            candidate.ArtistIds?.Any(HasArtist) == true ||
            ((candidate.ArtistId is null || anchor.ArtistId is null) &&
                !string.IsNullOrWhiteSpace(candidate.Artist) &&
                string.Equals(candidate.Artist.Trim(), anchor.Artist.Trim(), StringComparison.OrdinalIgnoreCase));
        var genre = candidate.Genres.Any(g => !string.IsNullOrWhiteSpace(g) &&
            anchor.Genres.Any(a => string.Equals(g.Trim(), a?.Trim(), StringComparison.OrdinalIgnoreCase)));
        return (artist ? 0.5 : 0) + (genre ? 0.5 : 0);
    }

    public async Task<RecommendationMixResponse> BuildRadioAsync(
        Guid userId,
        RadioRequestDto request,
        bool debug,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var now = DateTime.UtcNow;
        var cfg = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var allCandidates = await LoadUserCandidatesAsync(userId, cfg, ct).ConfigureAwait(false);


        var seed = allCandidates.FirstOrDefault(c => c.Id == request.SeedItemId);
        if (seed is null) return new RecommendationMixResponse { MixId = $"radio-{request.SeedItemId:N}", Name = "Radio" };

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

        return SelectRadio(allCandidates, seed, request, similarIds, debug, sw);
    }

    private static RecommendationMixResponse SelectRadio(
        List<TrackCandidate> allCandidates, TrackCandidate seed, RadioRequestDto request,
        HashSet<Guid> similarIds, bool debug, Stopwatch sw)
    {
        var seedTags = seed.Tags;
        var isKids = seedTags.Contains("kids");
        var isXmas = seedTags.Contains("christmas");
        var earlySkippedSet = request.EarlySkippedIds.ToHashSet();
        var dropped = new List<DebugDroppedCandidateDto>();
        void Drop(TrackCandidate track, string reason)
        {
            if (!debug || dropped.Count >= 20) return;
            dropped.Add(new DebugDroppedCandidateDto
            {
                ItemId = track.Id.ToString("N"), Title = track.Title, Artist = track.Artist, Reason = reason
            });
        }

        // Apply the seed's lane before considering session evidence, even in season.
        var recent = request.RecentCompletedIds.TakeLast(3).ToHashSet();
        var anchors = new List<TrackCandidate>();
        var eligible = new List<TrackCandidate>();
        foreach (var c in allCandidates)
        {
            if (c.Id == seed.Id || c.Tags.Contains("kids") != isKids ||
                c.Tags.Contains("christmas") != isXmas ||
                (c.Tags.Contains("soundtrack") && !seedTags.Contains("soundtrack"))) continue;
            if (earlySkippedSet.Contains(c.Id)) Drop(c, "Early skip");
            else if (recent.Contains(c.Id) && (similarIds.Contains(c.Id) || RadioMatch(c, seed) > 0))
            {
                anchors.Add(c);
                Drop(c, "Recent completion");
            }
            else eligible.Add(c);
        }

        var ranked = new List<(TrackCandidate Track, double Score, string Slice)>();
        foreach (var c in eligible)
        {
            // AudioMuse returns membership, not a continuous CLAP score.
            var similar = similarIds.Contains(c.Id);
            var seedMatch = similar ? 1.0 : RadioMatch(c, seed);
            var rolling = anchors.Count == 0 ? 0 : anchors.Average(a => RadioMatch(c, a));
            var relevance = anchors.Count == 0 ? seedMatch : 0.55 * seedMatch + 0.45 * rolling;
            var score = 0.8 * relevance + 0.2 * c.Affinity;
            var slice = rolling > 0 ? "Rolling Anchor" : seedMatch > 0 ? "Seed Match" :
                c.Affinity > 0 ? "Affinity" : "Library fallback";
            if (similar) slice = rolling > 0 ? "AudioMuse + Rolling Anchor" : "AudioMuse Seed Match";
            ranked.Add((c with { Context = relevance }, score, slice));
        }

        ranked = ranked.OrderByDescending(x => x.Score).ThenBy(x => x.Track.Id).ToList();
        var (selected, _, _) = SelectWithColdStartFloor(ranked, Math.Clamp(request.Limit, 10, 50), minTracks: 1);
        sw.Stop();

        return new RecommendationMixResponse
        {
            MixId = $"radio-{request.SeedItemId:N}",
            Name = $"{seed.Title} Radio",
            Lane = isKids ? "kids" : "adult",
            Badge = isKids ? "KIDS" : (isXmas ? "HOLIDAY" : "MIX"),
            Source = selected.Any(c => similarIds.Contains(c.Id)) ||
                anchors.Any(c => similarIds.Contains(c.Id) && RadioMatch(c, seed) == 0)
                ? "audiomuse+jellyfin" : "jellyfin",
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
                    Recipe = anchors.Count > 0 ? "RollingAnchorRadio" : "SeedRadio",
                    Lane = isKids ? "kids" : "adult",
                    ActiveTags = seedTags.ToList(),
                    GenerationTimeMs = sw.ElapsedMilliseconds,
                    FetchedCount = allCandidates.Count,
                    FilteredCount = ranked.Count,
                    SelectedCount = selected.Count,
                    IncludedTracks = selected.Select(t =>
                    {
                        var row = ranked.First(x => x.Track.Id == t.Id);
                        return new DebugTrackScoreDto
                        {
                            ItemId = t.Id.ToString("N"), Title = t.Title, Artist = t.Artist,
                            Score = row.Score, Slice = row.Slice, Affinity = t.Affinity, Context = t.Context
                        };
                    }).ToList(),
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

        var otherUsers = _userManager.GetUsers().Where(u => u.Id != userId).ToList();
        var earlySkips = await _store.GetEarlySkipCountsAsync(userId).ConfigureAwait(false);
        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true
        };
        var items = _libraryManager.GetItemList(query).OfType<Audio>().ToList();
        var now = DateTime.UtcNow;
        var isHalloweenBoost = now.Month == 10 || (now.Month == 11 && now.Day == 1);

        var kidsLibIds = ParseGuidSet(cfg.KidsLibraryIds);
        var holidayLibIds = ParseGuidSet(cfg.HolidayLibraryIds);
        var checkLibraryFolders = kidsLibIds.Count > 0 || holidayLibIds.Count > 0;
        var parentFolderFlags = checkLibraryFolders
            ? new Dictionary<Guid, (bool IsKids, bool IsHoliday)>()
            : null;

        Dictionary<Guid, int>? otherUserPlaysByTrack = null;
        Dictionary<Guid, int> GetOtherUserPlays()
        {
            if (otherUserPlaysByTrack is not null) return otherUserPlaysByTrack;
            otherUserPlaysByTrack = new Dictionary<Guid, int>();
            foreach (var other in otherUsers)
            {
                ct.ThrowIfCancellationRequested();
                var playedItems = _libraryManager.GetItemList(new InternalItemsQuery(other)
                {
                    IncludeItemTypes = [BaseItemKind.Audio],
                    IsPlayed = true,
                    Recursive = true
                });
                foreach (var playedItem in playedItems)
                {
                    if (playedItem is Audio playedAudio)
                    {
                        var count = _userDataManager.GetUserData(other, playedAudio)?.PlayCount ?? 0;
                        if (count > 0)
                        {
                            otherUserPlaysByTrack[playedAudio.Id] = otherUserPlaysByTrack.GetValueOrDefault(playedAudio.Id, 0) + count;
                        }
                    }
                }
            }
            return otherUserPlaysByTrack;
        }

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
            ct.ThrowIfCancellationRequested();
            var ud = _userDataManager.GetUserData(user, audio);
            var plays = ud?.PlayCount ?? 0;
            var isFav = ud?.IsFavorite ?? false;
            var lastPlayed = ud?.LastPlayedDate;
            var album = audio.AlbumEntity;

            List<string>? names = null;
            foreach (var rawName in (audio.Artists ?? []).Concat(audio.AlbumArtists ?? []))
            {
                if (string.IsNullOrWhiteSpace(rawName)) continue;
                names ??= [];
                if (!names.Contains(rawName, StringComparer.OrdinalIgnoreCase))
                {
                    names.Add(rawName);
                }
            }

            List<MusicArtist>? credits = null;
            List<string>? artistTags = null;
            Guid? primaryArtistGuid = null;
            if (names is not null)
            {
                foreach (var name in names)
                {
                    var resolved = ResolveArtist(name);
                    if (resolved is null) continue;
                    credits ??= [];
                    credits.Add(resolved);
                    primaryArtistGuid ??= string.Equals(name, names[0], StringComparison.OrdinalIgnoreCase)
                        ? resolved.Id
                        : null;
                    if (resolved.Tags is { Length: > 0 })
                    {
                        foreach (var t in resolved.Tags)
                        {
                            if (!string.IsNullOrWhiteSpace(t))
                            {
                                artistTags ??= [];
                                artistTags.Add(t);
                            }
                        }
                    }
                }
            }

            List<string>? albumInherited = null;
            if (album?.Tags is { Length: > 0 })
            {
                foreach (var t in album.Tags)
                {
                    if (!string.IsNullOrWhiteSpace(t))
                    {
                        albumInherited ??= [];
                        albumInherited.Add(t);
                    }
                }
            }

            if (checkLibraryFolders)
            {
                var parentId = audio.ParentId;
                (bool IsKids, bool IsHoliday) flags;
                if (parentId != Guid.Empty && parentFolderFlags!.TryGetValue(parentId, out var cachedFlags))
                {
                    flags = cachedFlags;
                }
                else
                {
                    var isKidsLib = false;
                    var isHolidayLib = false;
                    foreach (var library in _libraryManager.GetCollectionFolders(audio))
                    {
                        if (kidsLibIds.Contains(library.Id)) isKidsLib = true;
                        if (holidayLibIds.Contains(library.Id)) isHolidayLib = true;
                    }
                    flags = (isKidsLib, isHolidayLib);
                    if (parentId != Guid.Empty)
                    {
                        parentFolderFlags![parentId] = flags;
                    }
                }

                if (flags.IsKids)
                {
                    albumInherited ??= [];
                    albumInherited.Add("kids");
                }
                if (flags.IsHoliday)
                {
                    albumInherited ??= [];
                    albumInherited.Add("christmas");
                }
            }

            var tags = ResolveTags(audio.Tags, audio.Genres, null, albumInherited,
                cfg.KidsGenres, cfg.ChristmasGenres, cfg.HalloweenGenres, cfg.SoundtrackGenres,
                artistTags: artistTags,
                albumGenres: album?.Genres,
                title: audio.Name,
                albumTitle: audio.Album ?? album?.Name);
            var recency = ComputeRecencyScore(now, lastPlayed);
            var context = ComputeDayOfYearBoost(now, lastPlayed) + (isHalloweenBoost && tags.Contains("halloween") ? 0.15 : 0.0);
            var skipCount = earlySkips.GetValueOrDefault(audio.Id.ToString("N"), 0);
            var artist = names is { Count: > 0 } ? names[0] : string.Empty;
            var artistId = primaryArtistGuid;

            var otherPlays = 0.0;
            if (plays == 0 && otherUsers.Count > 0)
            {
                otherPlays = GetOtherUserPlays().GetValueOrDefault(audio.Id, 0);
            }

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
                HouseholdOtherUserPlays: otherPlays,
                Recency: recency,
                Context: Math.Clamp(context, 0.0, 1.0),
                ArtistIds: credits is null ? [] : credits.Select(a => a.Id).Distinct().ToArray()));
        }

        var normalized = NormalizeAffinityByLane(list);
        for (var i = 0; i < list.Count; i++)
        {
            list[i] = list[i] with { Affinity = normalized.GetValueOrDefault(list[i].Id, 0.0) };
        }

        return list;
    }

    private static HashSet<Guid> ParseGuidSet(string[] ids)
    {
        var set = new HashSet<Guid>();
        foreach (var raw in ids)
        {
            if (Guid.TryParse(raw, out var guid) && guid != Guid.Empty)
            {
                set.Add(guid);
            }
        }
        return set;
    }

    private static Dictionary<Guid, TrackCandidate> BuildCandidateIndex(IReadOnlyList<TrackCandidate> pool)
    {
        var byId = new Dictionary<Guid, TrackCandidate>(pool.Count);
        foreach (var t in pool)
        {
            byId.TryAdd(t.Id, t);
        }
        return byId;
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
        IReadOnlyDictionary<Guid, TrackCandidate> poolById,
        string badge,
        string lane,
        PluginConfiguration cfg,
        CancellationToken ct,
        bool xmasActive,
        bool debug = false,
        bool refresh = false)
    {
        var mix = await SelectMixAsync(userId, mixId, pool, cfg, refresh, debug, ct, xmasActive, poolById).ConfigureAwait(false);
        if (mix is null) return null;
        var resolved = new List<TrackCandidate>(mix.Items.Count);
        foreach (var item in mix.Items)
        {
            if (poolById.TryGetValue(item.Id, out var candidate))
            {
                resolved.Add(candidate);
            }
        }
        return MakeMixTile(mixId, mix.Name, badge, lane, resolved);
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
            .Take(5)
            .ToList();
        return new SpeedDialTileDto
        {
            Id = $"mix_{mixId}",
            TileType = "mix",
            MixId = mixId,
            Title = title,
            Subtitle = featured.Count > 0 ? string.Join(", ", featured) : "Personalized mix",
            Badge = badge,
            Lane = lane,
            Tags = tracks.SelectMany(t => t.Tags).Distinct().ToList(),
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
        "rediscovery" => "Rediscovery Mix",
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
