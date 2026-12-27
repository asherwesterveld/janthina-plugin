using System.Collections.Concurrent;
using System.Net.Mime;
using System.Security.Claims;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Janthina.Data;
using Jellyfin.Plugin.Janthina.Models;
using Jellyfin.Plugin.Janthina.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Janthina.Api;

[ApiController]
[Route("Janthina")]
[Authorize]
[Produces(MediaTypeNames.Application.Json)]
public class JanthinaController : ControllerBase
{
    private static readonly ConcurrentDictionary<Guid, (DateTime ExpiresUtc, List<MixCardDto> Cards)> MixCatalogCache = new();
    private static readonly TimeSpan MixCatalogTtl = TimeSpan.FromMinutes(30);
    private static readonly SemaphoreSlim SheetSyncLock = new(1, 1);

    private readonly JanthinaStore _store;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly AudioMuseClient _audioMuse;
    private readonly GoogleSheetsSyncClient _sheets;
    private readonly RecommendationEngine _recommendations;

    public JanthinaController(
        JanthinaStore store,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        AudioMuseClient audioMuse,
        GoogleSheetsSyncClient sheets,
        RecommendationEngine recommendations)
    {
        _store = store;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _audioMuse = audioMuse;
        _sheets = sheets;
        _recommendations = recommendations;
    }

    private static bool TryParseNonEmptyGuid(string? raw, out Guid parsed)
    {
        if (!string.IsNullOrWhiteSpace(raw) && Guid.TryParse(raw, out parsed) && parsed != Guid.Empty)
        {
            return true;
        }

        parsed = Guid.Empty;
        return false;
    }

    private bool TryGetUserId(out Guid userId)
    {
        var raw = User.FindFirstValue("Jellyfin-UserId")
                  ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        return TryParseNonEmptyGuid(raw, out userId);
    }

    private bool TryResolveMixContext(
        out Guid userId,
        out Jellyfin.Database.Implementations.Entities.User? user,
        out ActionResult? errorResult,
        bool requireUser = true)
    {
        if (!SmartMixesEnabled)
        {
            userId = Guid.Empty;
            user = null;
            errorResult = FeatureDisabled("Smart mixes are disabled by the server administrator.");
            return false;
        }

        if (!TryGetUserId(out userId))
        {
            user = null;
            errorResult = Unauthorized();
            return false;
        }

        if (requireUser)
        {
            user = _userManager.GetUserById(userId);
            if (user is null)
            {
                errorResult = Unauthorized();
                return false;
            }
        }
        else
        {
            user = null;
        }

        errorResult = null;
        return true;
    }

    private static Configuration.PluginConfiguration? CurrentConfig => Plugin.Instance?.Configuration;

    private static bool PodcastSyncEnabled => CurrentConfig?.EnablePodcastSync ?? true;
    private static bool SmartMixesEnabled => CurrentConfig?.EnableSmartMixes ?? true;
    private static bool PreferencesSyncEnabled => CurrentConfig?.EnablePreferencesSync ?? true;
    private static bool MediaRequestsEnabled => CurrentConfig?.EnableMediaRequests ?? true;

    private ObjectResult FeatureDisabled(string message) => StatusCode(503, new { error = message });

    [HttpGet("capabilities")]
    public ActionResult<CapabilitiesResponse> GetCapabilities()
    {
        var cfg = Plugin.Instance?.Configuration;
        return Ok(new CapabilitiesResponse
        {
            PluginName = "Janthina",
            Version = Plugin.Instance?.Version.ToString(3) ?? "0.1.1",
            ApiVersion = 1,
            ServerTimeMs = JanthinaStore.NowMs(),
            Features = new FeatureFlags
            {
                PodcastSync = cfg?.EnablePodcastSync ?? true,
                SmartMixes = cfg?.EnableSmartMixes ?? true,
                PreferencesSync = cfg?.EnablePreferencesSync ?? true,
                MediaRequests = cfg?.EnableMediaRequests ?? true,
                AudioMuse = !string.IsNullOrWhiteSpace(cfg?.AudioMuseBaseUrl),
                MixBias = cfg?.EnableSmartMixes ?? true,
                ListeningStats = true
            }
        });
    }

    [HttpGet("podcasts/sync")]
    public async Task<ActionResult<PodcastSyncResponse>> GetPodcastSync([FromQuery] long since = 0)
    {
        if (!PodcastSyncEnabled) return StatusCode(503, new { error = "Podcast sync is disabled." });
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        return Ok(await _store.GetPodcastSyncAsync(userId, since).ConfigureAwait(false));
    }

    [HttpPost("podcasts/sync/v2")]
    public async Task<ActionResult<PodcastSyncResponse>> PostPodcastSync([FromBody] PodcastSyncRequest request)
    {
        if (!PodcastSyncEnabled) return StatusCode(503, new { error = "Podcast sync is disabled." });
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        // Never reinterpret a legacy whole-row timestamp as per-field clocks.
        if (request.CursorVersion != PodcastSyncResponse.CurrentVersion)
        {
            return BadRequest("Podcast sync requires the matching Janthina client.");
        }

        return Ok(await _store.MergePodcastSyncAsync(userId, request).ConfigureAwait(false));
    }

    [HttpGet("preferences")]
    public async Task<ActionResult<UserPreferencesDto>> GetPreferences()
    {
        if (!PreferencesSyncEnabled) return StatusCode(503, new { error = "Preferences sync is disabled." });
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var prefs = await _store.GetPreferencesAsync(userId).ConfigureAwait(false);
        return Ok(prefs ?? new UserPreferencesDto { Json = "{}", UpdatedAt = 0 });
    }

    [HttpPut("preferences")]
    public async Task<ActionResult<UserPreferencesDto>> PutPreferences([FromBody] UserPreferencesDto dto)
    {
        if (!PreferencesSyncEnabled) return StatusCode(503, new { error = "Preferences sync is disabled." });
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        return Ok(await _store.UpsertPreferencesAsync(userId, dto).ConfigureAwait(false));
    }

    [HttpGet("requests")]
    public async Task<ActionResult<List<MediaRequestDto>>> GetRequests()
    {
        if (!MediaRequestsEnabled) return FeatureDisabled("Media requests are disabled by the server administrator.");
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        return Ok(await _store.GetMediaRequestsAsync(userId).ConfigureAwait(false));
    }

    [HttpPost("requests")]
    public async Task<ActionResult<MediaRequestDto>> CreateRequest([FromBody] CreateMediaRequestDto dto)
    {
        if (!MediaRequestsEnabled) return FeatureDisabled("Media requests are disabled by the server administrator.");
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(dto.Title) || dto.Title.Length > 300)
        {
            return BadRequest("Title is required and must be 300 characters or fewer.");
        }

        var username = _userManager.GetUserById(userId)?.Username;
        var created = await _store.CreateMediaRequestAsync(userId, dto, username).ConfigureAwait(false);
        await PullAndPushSheetAsync(HttpContext.RequestAborted, created.Id).ConfigureAwait(false);
        return Created($"Janthina/requests/{created.Id}", created);
    }

    [HttpPut("requests/{id}")]
    public async Task<ActionResult<MediaRequestDto>> UpdateRequest(
        [FromRoute] string id,
        [FromBody] UpdateMediaRequestDto dto)
    {
        if (!MediaRequestsEnabled) return FeatureDisabled("Media requests are disabled by the server administrator.");
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var updated = await _store.UpdateMediaRequestAsync(userId, id, dto).ConfigureAwait(false);
        if (updated is null)
        {
            return NotFound();
        }

        await PullAndPushSheetAsync(HttpContext.RequestAborted, updated.Id).ConfigureAwait(false);
        return Ok(updated);
    }

    [HttpDelete("requests/{id}")]
    public async Task<IActionResult> DeleteRequest([FromRoute] string id)
    {
        if (!MediaRequestsEnabled) return FeatureDisabled("Media requests are disabled by the server administrator.");
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var deleted = await _store.DeleteMediaRequestAsync(userId, id).ConfigureAwait(false);
        if (!deleted)
        {
            return NotFound();
        }

        await PullAndPushSheetAsync(HttpContext.RequestAborted, id).ConfigureAwait(false);
        return NoContent();
    }

    [HttpPost("requests/sync-sheet")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult<List<MediaRequestDto>>> SyncRequestsWithSheet()
    {
        if (!MediaRequestsEnabled) return FeatureDisabled("Media requests are disabled by the server administrator.");
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        await PullAndPushSheetAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        return Ok(await _store.GetMediaRequestsAsync(userId).ConfigureAwait(false));
    }

    [HttpGet("admin/requests")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult<List<MediaRequestDto>>> GetAdminRequests([FromQuery] bool sync = false)
    {
        if (sync)
        {
            await PullAndPushSheetAsync(HttpContext.RequestAborted).ConfigureAwait(false);
        }

        return Ok(await _store.GetAllMediaRequestsAsync().ConfigureAwait(false));
    }

    [HttpPut("admin/requests/{id}")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<ActionResult<MediaRequestDto>> UpdateAdminRequest(
        [FromRoute] string id,
        [FromBody] UpdateMediaRequestDto dto)
    {
        if (!string.IsNullOrWhiteSpace(dto.Status))
        {
            var normalized = dto.Status.Trim().ToLowerInvariant();
            if (normalized is not ("pending" or "fulfilled" or "rejected"))
            {
                return BadRequest("Status must be pending, fulfilled, or rejected.");
            }
        }

        var updated = await _store.UpdateMediaRequestAsync(Guid.Empty, id, dto, isAdmin: true).ConfigureAwait(false);
        if (updated is null)
        {
            return NotFound();
        }

        await PullAndPushSheetAsync(HttpContext.RequestAborted, updated.Id).ConfigureAwait(false);
        return Ok(updated);
    }

    [HttpDelete("admin/requests/{id}")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> DeleteAdminRequest([FromRoute] string id)
    {
        var deleted = await _store.DeleteMediaRequestAsync(Guid.Empty, id, isAdmin: true).ConfigureAwait(false);
        if (!deleted)
        {
            return NotFound();
        }

        await PullAndPushSheetAsync(HttpContext.RequestAborted, id).ConfigureAwait(false);
        return NoContent();
    }

    private async Task PullAndPushSheetAsync(CancellationToken ct, string? requestId = null)
    {
        await SheetSyncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cfg = CurrentConfig;
            await _sheets.SyncAsync(_store, cfg?.GoogleSheetsWebhookUrl, cfg?.GoogleSheetsWebhookSecret,
                ct, requestId, uid => _userManager.GetUserById(uid)?.Username).ConfigureAwait(false);
        }
        finally
        {
            SheetSyncLock.Release();
        }
    }

    [HttpGet("artists/followed")]
    public async Task<ActionResult<FollowedArtistsDto>> GetFollowedArtists()
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var dto = await _store.GetFollowedArtistsAsync(userId).ConfigureAwait(false);
        return Ok(dto ?? new FollowedArtistsDto());
    }

    [HttpPut("artists/followed")]
    public async Task<ActionResult<FollowedArtistsDto>> PutFollowedArtists([FromBody] FollowedArtistsDto dto)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        return Ok(await _store.UpsertFollowedArtistsAsync(userId, dto).ConfigureAwait(false));
    }

    [HttpGet("mixes/catalog")]
    public ActionResult<List<MixCardDto>> GetMixCatalog([FromQuery] bool refresh = false)
    {
        if (!TryResolveMixContext(out var userId, out var user, out var errorResult))
        {
            return errorResult!;
        }

        if (!refresh &&
            MixCatalogCache.TryGetValue(userId, out var cached) &&
            cached.ExpiresUtc > DateTime.UtcNow)
        {
            return Ok(cached.Cards);
        }

        var cards = new List<MixCardDto>
        {
            new()
            {
                Id = "supermix",
                Endpoint = "supermix",
                Title = "My Mix",
                Subtitle = "Favorites, top plays & discovery",
                Category = "core",
                AccentHex = "#5B4B8A"
            },
            new()
            {
                Id = "on-repeat",
                Endpoint = "on-repeat",
                Title = "On Repeat",
                Subtitle = "Songs you've been playing lately",
                Category = "core",
                AccentHex = "#8A3B5E"
            },
            new()
            {
                Id = "explore",
                Endpoint = "explore",
                Title = "Explore Mix",
                Subtitle = "Unheard tracks matching your taste",
                Category = "core",
                AccentHex = "#2E6F65"
            },
            new()
            {
                Id = "forgotten-favorites",
                Endpoint = "forgotten-favorites",
                Title = "Forgotten Favorites",
                Subtitle = "Loved & past heavy-rotation tracks",
                Category = "core",
                AccentHex = "#3A6B7C"
            },
            new()
            {
                Id = "recently-discovered",
                Endpoint = "recently-discovered",
                Title = "Recently Discovered",
                Subtitle = "Fresh additions with few plays",
                Category = "core",
                AccentHex = "#7B4F3B"
            }
        };

        var topTracks = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.PlayCount, SortOrder.Descending)],
            Limit = 120
        }).OfType<Audio>().ToList();

        var recentAdded = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.DateCreated, SortOrder.Descending)],
            Limit = 30
        }).OfType<Audio>().ToList();

        var favTracks = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            IsFavorite = true,
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = 30
        }).OfType<Audio>().ToList();

        static List<Guid> ExtractPreviewIds(IEnumerable<Audio> tracks, int max = 4)
        {
            var ids = new List<Guid>(max);
            var seenIds = new HashSet<Guid>();
            var seenAlbums = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in tracks)
            {
                var artId = a.AlbumEntity?.Id ?? (a.ParentId != Guid.Empty ? a.ParentId : a.Id);
                var albumKey = (a.Album ?? string.Empty).Trim();
                if (!seenIds.Add(artId))
                {
                    continue;
                }
                if (!string.IsNullOrEmpty(albumKey) && !seenAlbums.Add(albumKey))
                {
                    continue;
                }

                ids.Add(artId);
                if (ids.Count >= max)
                {
                    break;
                }
            }

            return ids;
        }

        var supermixPreviews = ExtractPreviewIds(InterleaveTracks(favTracks, topTracks, recentAdded).Concat(recentAdded).Concat(topTracks));
        var onRepeatPreviews = ExtractPreviewIds(topTracks.Concat(recentAdded));
        var explorePreviews = ExtractPreviewIds(recentAdded.Where(a => (_userDataManager.GetUserData(user!, a)?.PlayCount ?? 0) == 0).Concat(recentAdded).Concat(topTracks));
        var forgottenPreviews = ExtractPreviewIds(favTracks.Concat(topTracks).Concat(recentAdded));
        var recentPreviews = ExtractPreviewIds(recentAdded.Concat(topTracks));

        cards[0].PreviewArtworkIds = supermixPreviews;
        cards[1].PreviewArtworkIds = onRepeatPreviews;
        cards[2].PreviewArtworkIds = explorePreviews;
        cards[3].PreviewArtworkIds = forgottenPreviews;
        cards[4].PreviewArtworkIds = recentPreviews;

        var artistScores = new Dictionary<string, (int Count, Guid? ArtistId, Guid? ArtId)>(StringComparer.OrdinalIgnoreCase);
        var artistLookupCache = new Dictionary<string, MusicArtist?>(StringComparer.OrdinalIgnoreCase);
        var genreCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var decadeCounts = new Dictionary<int, int>();

        foreach (var t in topTracks)
        {
            var plays = Math.Max(1, _userDataManager.GetUserData(user!, t)?.PlayCount ?? 1);
            var artistName = (t.Artists ?? []).FirstOrDefault() ?? (t.AlbumArtists ?? []).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(artistName))
            {
                if (!artistLookupCache.TryGetValue(artistName, out var artistObj))
                {
                    artistObj = _libraryManager.GetArtist(artistName);
                    artistLookupCache[artistName] = artistObj;
                }
                var existing = artistScores.GetValueOrDefault(artistName);
                var artId = artistObj?.Id ?? t.AlbumEntity?.Id ?? (t.ParentId != Guid.Empty ? t.ParentId : t.Id);
                artistScores[artistName] = (
                    existing.Count + plays,
                    existing.ArtistId ?? artistObj?.Id,
                    existing.ArtId ?? artId);
            }

            foreach (var g in t.Genres ?? [])
            {
                if (!string.IsNullOrWhiteSpace(g))
                {
                    genreCounts[g] = genreCounts.GetValueOrDefault(g, 0) + plays;
                }
            }

            if (t.ProductionYear is >= 1950 and <= 2039)
            {
                var decade = t.ProductionYear.Value / 10 * 10;
                decadeCounts[decade] = decadeCounts.GetValueOrDefault(decade, 0) + plays;
            }
        }

        List<Guid> BuildCategoryPreviews(List<Audio> seedTracks, InternalItemsQuery fallbackQuery)
        {
            var previews = ExtractPreviewIds(seedTracks);
            if (previews.Count < 4)
            {
                var more = _libraryManager.GetItemList(fallbackQuery).OfType<Audio>();
                previews = ExtractPreviewIds(seedTracks.Concat(more));
            }
            return previews;
        }

        foreach (var kv in artistScores.OrderByDescending(x => x.Value.Count).Where(x => x.Value.ArtistId != null).Take(2))
        {
            var artistId = kv.Value.ArtistId!.Value;
            var seedTracks = topTracks
                .Where(t => ((t.Artists ?? []).FirstOrDefault() ?? (t.AlbumArtists ?? []).FirstOrDefault()) == kv.Key)
                .ToList();
            var previews = BuildCategoryPreviews(seedTracks, new InternalItemsQuery(user!)
            {
                IncludeItemTypes = [BaseItemKind.Audio],
                Recursive = true,
                ArtistIds = [artistId],
                OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
                Limit = 40
            });

            cards.Add(new MixCardDto
            {
                Id = $"artist-{artistId:N}",
                Endpoint = $"artist?artistId={artistId:D}",
                Title = $"{kv.Key} Mix",
                Subtitle = "Artist + similar sounds",
                Category = "artist",
                AccentHex = "#4B5D8A",
                ArtworkItemId = kv.Value.ArtId,
                PreviewArtworkIds = previews
            });
        }

        foreach (var kv in genreCounts.OrderByDescending(x => x.Value).Take(2))
        {
            var seedTracks = topTracks
                .Where(t => (t.Genres ?? []).Contains(kv.Key, StringComparer.OrdinalIgnoreCase))
                .ToList();
            var previews = BuildCategoryPreviews(seedTracks, new InternalItemsQuery(user!)
            {
                IncludeItemTypes = [BaseItemKind.Audio],
                Recursive = true,
                Genres = [kv.Key],
                OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
                Limit = 40
            });

            cards.Add(new MixCardDto
            {
                Id = $"genre-{kv.Key}",
                Endpoint = $"genre?genre={Uri.EscapeDataString(kv.Key)}",
                Title = $"{kv.Key} Mix",
                Subtitle = "Top & fresh genre picks",
                Category = "genre",
                AccentHex = "#6B4E71",
                PreviewArtworkIds = previews
            });
        }

        foreach (var kv in decadeCounts.OrderByDescending(x => x.Value).Take(2))
        {
            var seedTracks = topTracks
                .Where(t => t.ProductionYear is >= 1950 and <= 2039 && (t.ProductionYear.Value / 10 * 10) == kv.Key)
                .ToList();
            var previews = BuildCategoryPreviews(seedTracks, new InternalItemsQuery(user!)
            {
                IncludeItemTypes = [BaseItemKind.Audio],
                Recursive = true,
                Years = Enumerable.Range(kv.Key, 10).ToArray(),
                OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
                Limit = 40
            });

            cards.Add(new MixCardDto
            {
                Id = $"decade-{kv.Key}",
                Endpoint = $"decade?decade={kv.Key}",
                Title = $"{kv.Key}s Mix",
                Subtitle = $"Favorites from the {kv.Key}s",
                Category = "decade",
                AccentHex = "#7A5C3E",
                PreviewArtworkIds = previews
            });
        }

        var cfg = CurrentConfig ?? new Configuration.PluginConfiguration();
        if (RecommendationEngine.IsInSeasonalWindow(
            DateTime.UtcNow,
            cfg.DefaultChristmasStartMonth,
            cfg.DefaultChristmasStartDay,
            cfg.DefaultChristmasEndMonth,
            cfg.DefaultChristmasEndDay))
        {
            var christmasTracks = GetChristmasTracks(user!);
            if (christmasTracks.Count > 0)
            {
                cards.Insert(1, new MixCardDto
                {
                    Id = "christmas",
                    Endpoint = "christmas",
                    Title = "Christmas Mix",
                    Subtitle = "Holiday favorites & festive tracks",
                    Category = "seasonal",
                    AccentHex = "#8B1E2D",
                    PreviewArtworkIds = ExtractPreviewIds(christmasTracks)
                });
            }
        }

        MixCatalogCache[userId] = (DateTime.UtcNow.Add(MixCatalogTtl), cards);
        return Ok(cards);
    }

    private List<Audio> GetChristmasTracks(Jellyfin.Database.Implementations.Entities.User user)
    {
        var byGenre = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            Genres = ["Christmas", "Holiday", "Festive", "Seasonal"],
            Limit = 200
        }).OfType<Audio>();

        var bySearch = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            SearchTerm = "Christmas",
            Limit = 100
        }).OfType<Audio>();

        var seen = new HashSet<Guid>();
        var results = new List<Audio>();
        foreach (var a in byGenre.Concat(bySearch))
        {
            if (seen.Add(a.Id))
            {
                results.Add(a);
            }
        }

        return results;
    }

    [HttpGet("mixes/christmas")]
    public async Task<ActionResult<SmartMixResponse>> GetChristmasMix([FromQuery] int limit = 50)
    {
        if (!TryResolveMixContext(out var userId, out var user, out var errorResult))
        {
            return errorResult!;
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var candidates = GetChristmasTracks(user!)
            .OrderByDescending(a => _userDataManager.GetUserData(user!, a)?.IsFavorite == true ? 1 : 0)
            .ThenByDescending(a => _userDataManager.GetUserData(user!, a)?.PlayCount ?? 0);

        var items = SpreadTracks(candidates, safeLimit, maxPerArtist: 4, maxPerAlbum: 4, excludedIds: disliked);
        return Ok(BuildSmartMixResponse("Christmas Mix", "christmas", "jellyfin", items));
    }

    [HttpGet("dislikes")]
    public async Task<ActionResult<object>> GetDislikes()
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var ids = await _store.GetDislikedTrackIdsAsync(userId).ConfigureAwait(false);
        return Ok(new { itemIds = ids.ToArray() });
    }

    [HttpPost("dislikes/{itemId}")]
    public async Task<ActionResult> AddDislike(string itemId)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        if (!TryParseNonEmptyGuid(itemId, out var parsedId))
        {
            return BadRequest(new { error = "itemId must be a valid non-empty GUID." });
        }

        await _store.SetDislikedTrackAsync(userId, parsedId.ToString("N"), disliked: true).ConfigureAwait(false);
        MixCatalogCache.TryRemove(userId, out _);
        return NoContent();
    }

    [HttpDelete("dislikes/{itemId}")]
    public async Task<ActionResult> RemoveDislike(string itemId)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        if (!TryParseNonEmptyGuid(itemId, out var parsedId))
        {
            return BadRequest(new { error = "itemId must be a valid non-empty GUID." });
        }

        await _store.SetDislikedTrackAsync(userId, parsedId.ToString("N"), disliked: false).ConfigureAwait(false);
        MixCatalogCache.TryRemove(userId, out _);
        return NoContent();
    }

    [HttpGet("mixes/supermix")]
    public async Task<ActionResult<SmartMixResponse>> GetSupermix([FromQuery] int limit = 50)
    {
        if (!TryResolveMixContext(out var userId, out var user, out var errorResult))
        {
            return errorResult!;
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var favs = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            IsFavorite = true,
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit * 2
        }).OfType<Audio>();

        var topPlayed = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.PlayCount, SortOrder.Descending), (ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit * 2
        }).OfType<Audio>();

        var discovery = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit * 2
        }).OfType<Audio>();

        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var blended = InterleaveTracks(favs, topPlayed, discovery);
        var items = SpreadTracks(blended, safeLimit, maxPerArtist: 3, maxPerAlbum: 3, excludedIds: disliked);
        return Ok(BuildSmartMixResponse("My Mix", "supermix", "jellyfin", items));
    }

    [HttpGet("mixes/forgotten-favorites")]
    public async Task<ActionResult<SmartMixResponse>> GetForgottenFavorites([FromQuery] int limit = 40)
    {
        if (!TryResolveMixContext(out var userId, out var user, out var errorResult))
        {
            return errorResult!;
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var cutoff = DateTime.UtcNow.AddDays(-30);

        var favs = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            IsFavorite = true,
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = 300
        }).OfType<Audio>();

        var pastHeavy = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.PlayCount, SortOrder.Descending)],
            Limit = 500
        }).OfType<Audio>()
        .Where(a => (_userDataManager.GetUserData(user!, a)?.PlayCount ?? 0) >= 3);

        var candidates = InterleaveTwo(favs, pastHeavy)
            .Where(a =>
            {
                var data = _userDataManager.GetUserData(user!, a);
                return data?.LastPlayedDate == null || data.LastPlayedDate < cutoff;
            });

        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var items = SpreadTracks(candidates, safeLimit, maxPerArtist: 3, maxPerAlbum: 3, excludedIds: disliked);
        return Ok(BuildSmartMixResponse("Forgotten Favorites", "forgotten-favorites", "jellyfin", items));
    }

    [HttpGet("mixes/on-repeat")]
    public async Task<ActionResult<SmartMixResponse>> GetOnRepeat([FromQuery] int limit = 40)
    {
        if (!TryResolveMixContext(out var userId, out var user, out var errorResult))
        {
            return errorResult!;
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var allTop = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.PlayCount, SortOrder.Descending)],
            Limit = 500
        }).OfType<Audio>().ToList();

        var recentCutoff = DateTime.UtcNow.AddDays(-21);
        var candidates = allTop.Where(a =>
        {
            var data = _userDataManager.GetUserData(user!, a);
            return (data?.PlayCount ?? 0) >= 2 && data?.LastPlayedDate >= recentCutoff;
        }).ToList();

        if (candidates.Count < 10)
        {
            var widerCutoff = DateTime.UtcNow.AddDays(-60);
            candidates = allTop.Where(a =>
            {
                var data = _userDataManager.GetUserData(user!, a);
                return (data?.PlayCount ?? 0) >= 2 && data?.LastPlayedDate >= widerCutoff;
            }).ToList();
        }

        if (candidates.Count == 0)
        {
            candidates = allTop.Where(a => (_userDataManager.GetUserData(user!, a)?.PlayCount ?? 0) >= 1).ToList();
        }

        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var items = SpreadTracks(candidates, safeLimit, maxPerArtist: 4, maxPerAlbum: 3, excludedIds: disliked);
        return Ok(BuildSmartMixResponse("On Repeat", "on-repeat", "jellyfin", items));
    }

    [HttpGet("mixes/recently-discovered")]
    public async Task<ActionResult<SmartMixResponse>> GetRecentlyDiscovered([FromQuery] int limit = 40)
    {
        if (!TryResolveMixContext(out var userId, out var user, out var errorResult))
        {
            return errorResult!;
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var recent = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.DateCreated, SortOrder.Descending)],
            Limit = safeLimit * 5
        }).OfType<Audio>().ToList();

        var lowPlay = recent.Where(a =>
        {
            var data = _userDataManager.GetUserData(user!, a);
            return (data?.PlayCount ?? 0) <= 2;
        });

        var candidates = lowPlay.Concat(recent);
        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var items = SpreadTracks(candidates, safeLimit, maxPerArtist: 3, maxPerAlbum: 3, excludedIds: disliked);
        return Ok(BuildSmartMixResponse("Recently Discovered", "recently-discovered", "jellyfin", items));
    }

    [HttpGet("mixes/explore")]
    public async Task<ActionResult<SmartMixResponse>> GetExploreMix([FromQuery] int limit = 40)
    {
        if (!TryResolveMixContext(out var userId, out var user, out var errorResult))
        {
            return errorResult!;
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var recentSeeds = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
            Limit = 10
        }).OfType<Audio>();

        var favSeeds = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            IsFavorite = true,
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = 10
        }).OfType<Audio>();

        var seeds = InterleaveTwo(recentSeeds, favSeeds).DistinctBy(a => a.Id).Take(5).ToList();
        var seedIds = seeds.Select(s => s.Id).ToHashSet();
        var staleCutoff = DateTime.UtcNow.AddDays(-60);

        bool IsUnheardOrStale(Audio a)
        {
            var data = _userDataManager.GetUserData(user!, a);
            return data == null || data.PlayCount == 0 || data.LastPlayedDate == null || data.LastPlayedDate < staleCutoff;
        }

        var cfg = Plugin.Instance?.Configuration;
        var audioMuseCandidates = new List<Audio>();
        if (!string.IsNullOrWhiteSpace(cfg?.AudioMuseBaseUrl) && seeds.Count > 0)
        {
            var tasks = seeds.Select(s => _audioMuse.GetSimilarTrackIdsAsync(
                cfg.AudioMuseBaseUrl,
                cfg.AudioMuseApiToken,
                s.Id,
                15,
                HttpContext.RequestAborted));
            var batches = await Task.WhenAll(tasks).ConfigureAwait(false);
            foreach (var id in batches.SelectMany(b => b))
            {
                if (seedIds.Contains(id))
                {
                    continue;
                }

                if (_libraryManager.GetItemById(id) is Audio audio && audio.IsVisible(user!) && IsUnheardOrStale(audio))
                {
                    audioMuseCandidates.Add(audio);
                }
            }
        }

        var seedGenres = seeds.SelectMany(s => s.Genres).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToArray();
        var genreCandidates = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            Genres = seedGenres,
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit * 4
        }).OfType<Audio>()
        .Where(a => !seedIds.Contains(a.Id) && IsUnheardOrStale(a));

        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var amSpread = SpreadTracks(audioMuseCandidates, safeLimit, maxPerArtist: 3, maxPerAlbum: 2, excludedIds: disliked);
        var source = amSpread.Count >= 10 ? "audiomuse" : (amSpread.Count > 0 ? "hybrid" : "jellyfin");
        var combined = SpreadTracks(amSpread.Concat(genreCandidates), safeLimit, maxPerArtist: 3, maxPerAlbum: 2, excludedIds: disliked);

        return Ok(BuildSmartMixResponse("Explore Mix", "explore", source, combined));
    }

    [HttpGet("mixes/artist")]
    public async Task<ActionResult<SmartMixResponse>> GetArtistMix(
        [FromQuery] Guid artistId,
        [FromQuery] int limit = 40)
    {
        if (!TryResolveMixContext(out var userId, out var user, out var errorResult))
        {
            return errorResult!;
        }

        var artistItem = _libraryManager.GetItemById(artistId);
        if (artistItem is null || !artistItem.IsVisible(user!))
        {
            return NotFound("Artist not found.");
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var artistTracks = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            ArtistIds = [artistId],
            OrderBy = [(ItemSortBy.PlayCount, SortOrder.Descending), (ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit
        }).OfType<Audio>().ToList();

        var similarTracks = new List<Audio>();
        var cfg = Plugin.Instance?.Configuration;
        if (!string.IsNullOrWhiteSpace(cfg?.AudioMuseBaseUrl) && artistTracks.Count > 0)
        {
            var tasks = artistTracks.Take(2).Select(t => _audioMuse.GetSimilarTrackIdsAsync(
                cfg.AudioMuseBaseUrl,
                cfg.AudioMuseApiToken,
                t.Id,
                20,
                HttpContext.RequestAborted));
            var batches = await Task.WhenAll(tasks).ConfigureAwait(false);
            foreach (var id in batches.SelectMany(b => b))
            {
                if (_libraryManager.GetItemById(id) is Audio audio && audio.IsVisible(user!))
                {
                    similarTracks.Add(audio);
                }
            }
        }

        var genrePad = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            Genres = artistItem.Genres,
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit * 2
        }).OfType<Audio>();

        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var source = similarTracks.Count >= 5 ? "audiomuse" : (similarTracks.Count > 0 ? "hybrid" : "jellyfin");
        var blended = InterleaveTwo(artistTracks.Take(12), similarTracks.Concat(genrePad));
        var spread = SpreadTracks(blended, safeLimit, maxPerArtist: 8, maxPerAlbum: 3, excludedIds: disliked);

        return Ok(BuildSmartMixResponse($"{artistItem.Name} Mix", "artist", source, spread));
    }

    [HttpGet("mixes/genre")]
    public async Task<ActionResult<SmartMixResponse>> GetGenreMix(
        [FromQuery] string genre,
        [FromQuery] int limit = 40)
    {
        if (!TryResolveMixContext(out var userId, out var user, out var errorResult, requireUser: false))
        {
            return errorResult!;
        }

        if (string.IsNullOrWhiteSpace(genre))
        {
            return BadRequest("genre is required.");
        }

        user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return Unauthorized();
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var tracks = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            Genres = [genre.Trim()],
            OrderBy = [(ItemSortBy.PlayCount, SortOrder.Descending), (ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit * 3
        }).OfType<Audio>();

        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var spread = SpreadTracks(tracks, safeLimit, maxPerArtist: 3, maxPerAlbum: 3, excludedIds: disliked);
        return Ok(BuildSmartMixResponse($"{genre.Trim()} Mix", "genre", "jellyfin", spread));
    }

    [HttpGet("mixes/decade")]
    public async Task<ActionResult<SmartMixResponse>> GetDecadeMix(
        [FromQuery] int decade,
        [FromQuery] int limit = 40)
    {
        if (!TryResolveMixContext(out var userId, out var user, out var errorResult, requireUser: false))
        {
            return errorResult!;
        }

        if (decade < 1800 || decade > 2999)
        {
            return BadRequest(new { error = "Decade must be between 1800 and 2999." });
        }

        user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return Unauthorized();
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var years = Enumerable.Range(decade, 10).ToArray();
        var tracks = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            Years = years,
            OrderBy = [(ItemSortBy.PlayCount, SortOrder.Descending), (ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit * 3
        }).OfType<Audio>();

        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var spread = SpreadTracks(tracks, safeLimit, maxPerArtist: 3, maxPerAlbum: 3, excludedIds: disliked);
        return Ok(BuildSmartMixResponse($"{decade}s Mix", "decade", "jellyfin", spread));
    }

    [HttpGet("mixes/instant")]
    public async Task<ActionResult<SmartMixResponse>> GetInstantMix(
        [FromQuery] Guid seedItemId,
        [FromQuery] int limit = 40)
    {
        if (!TryResolveMixContext(out var userId, out var user, out var errorResult))
        {
            return errorResult!;
        }

        var seed = _libraryManager.GetItemById(seedItemId);
        if (seed is null || !seed.IsVisible(user!))
        {
            return NotFound("Seed item not found.");
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var cfg = Plugin.Instance?.Configuration;
        var audioMuseTracks = new List<Audio>();
        var seenIds = new HashSet<Guid> { seedItemId };

        if (!string.IsNullOrWhiteSpace(cfg?.AudioMuseBaseUrl))
        {
            var similarIds = await _audioMuse.GetSimilarTrackIdsAsync(
                cfg.AudioMuseBaseUrl,
                cfg.AudioMuseApiToken,
                seedItemId,
                safeLimit,
                HttpContext.RequestAborted).ConfigureAwait(false);

            foreach (var id in similarIds)
            {
                if (!seenIds.Add(id))
                {
                    continue;
                }

                if (_libraryManager.GetItemById(id) is Audio audio && audio.IsVisible(user!))
                {
                    audioMuseTracks.Add(audio);
                }
            }
        }

        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        if (audioMuseTracks.Count >= 5)
        {
            var amItems = audioMuseTracks
                .Where(a => !disliked.Contains(a.Id.ToString("N")))
                .Take(safeLimit);
            return Ok(BuildSmartMixResponse($"Mix based on {seed.Name}", "instant", "audiomuse", amItems));
        }

        var genreMatches = _libraryManager.GetItemList(new InternalItemsQuery(user!)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            Genres = seed.Genres,
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit * 2
        })
        .OfType<Audio>()
        .Where(a => seenIds.Add(a.Id) && !disliked.Contains(a.Id.ToString("N")));

        var jfSpread = SpreadTracks(genreMatches, safeLimit - audioMuseTracks.Count, maxPerArtist: 3, maxPerAlbum: 3);
        var combined = audioMuseTracks
            .Where(a => !disliked.Contains(a.Id.ToString("N")))
            .Concat(jfSpread)
            .Take(safeLimit);
        var source = audioMuseTracks.Count > 0 ? "hybrid" : "jellyfin";

        return Ok(BuildSmartMixResponse($"Mix based on {seed.Name}", "instant", source, combined));
    }

    private static IEnumerable<Audio> InterleaveTwo(IEnumerable<Audio> a, IEnumerable<Audio> b)
    {
        using var ea = a.GetEnumerator();
        using var eb = b.GetEnumerator();
        var hasAny = true;
        while (hasAny)
        {
            hasAny = false;
            if (ea.MoveNext())
            {
                hasAny = true;
                yield return ea.Current;
            }
            if (eb.MoveNext())
            {
                hasAny = true;
                yield return eb.Current;
            }
        }
    }

    private static IEnumerable<Audio> InterleaveTracks(
        IEnumerable<Audio> a,
        IEnumerable<Audio> b,
        IEnumerable<Audio> c)
    {
        using var ea = a.GetEnumerator();
        using var eb = b.GetEnumerator();
        using var ec = c.GetEnumerator();
        var hasAny = true;
        while (hasAny)
        {
            hasAny = false;
            if (ea.MoveNext())
            {
                hasAny = true;
                yield return ea.Current;
            }
            if (eb.MoveNext())
            {
                hasAny = true;
                yield return eb.Current;
            }
            if (ec.MoveNext())
            {
                hasAny = true;
                yield return ec.Current;
            }
        }
    }

    private static List<Audio> SpreadTracks(
        IEnumerable<Audio> candidates,
        int limit,
        int maxPerArtist = 3,
        int maxPerAlbum = 3,
        HashSet<string>? excludedIds = null)
    {
        var result = new List<Audio>(limit);
        var seenTracks = new HashSet<Guid>();
        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var albumCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var track in candidates)
        {
            if (result.Count >= limit)
            {
                break;
            }

            if (excludedIds is not null && excludedIds.Contains(track.Id.ToString("N")))
            {
                continue;
            }

            if (!seenTracks.Add(track.Id))
            {
                continue;
            }

            var artistKey = track.Artists.FirstOrDefault() ?? track.AlbumArtists.FirstOrDefault() ?? string.Empty;
            if (!string.IsNullOrEmpty(artistKey) && artistCounts.GetValueOrDefault(artistKey, 0) >= maxPerArtist)
            {
                continue;
            }

            var albumKey = track.AlbumEntity?.Id.ToString("N") ?? track.Album ?? string.Empty;
            if (!string.IsNullOrEmpty(albumKey) && albumCounts.GetValueOrDefault(albumKey, 0) >= maxPerAlbum)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(artistKey))
            {
                artistCounts[artistKey] = artistCounts.GetValueOrDefault(artistKey, 0) + 1;
            }

            if (!string.IsNullOrEmpty(albumKey))
            {
                albumCounts[albumKey] = albumCounts.GetValueOrDefault(albumKey, 0) + 1;
            }

            result.Add(track);
        }

        return result;
    }

    private static SmartMixItemDto MapMixItemDto(Audio audio) => new()
    {
        Id = audio.Id,
        Title = audio.Name,
        Artist = audio.Artists.FirstOrDefault() ?? audio.AlbumArtists.FirstOrDefault() ?? string.Empty,
        Album = audio.Album,
        AlbumId = audio.AlbumEntity?.Id,
        RunTimeTicks = audio.RunTimeTicks
    };

    private static SmartMixResponse BuildSmartMixResponse(
        string name,
        string mixType,
        string source,
        IEnumerable<Audio> tracks) => new()
    {
        Name = name,
        MixType = mixType,
        Source = source,
        GeneratedAtMs = JanthinaStore.NowMs(),
        Items = tracks.Select(MapMixItemDto).ToList()
    };

    // =========================================================================
    // Sprint 6: Recommendations, Mixes, Explainability, Exclusions & Telemetry
    // =========================================================================

    [HttpGet("Recommendations/SpeedDial")]
    public async Task<ActionResult<SpeedDialResponse>> GetSpeedDial(
        [FromQuery] string? mood = null,
        [FromQuery] int? kidsQuota = null,
        [FromQuery] string? christmasWindow = null,
        [FromQuery] bool debug = false,
        [FromQuery] int utcOffsetMinutes = 0,
        [FromQuery] bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveMixContext(out var userId, out _, out var errorResult, requireUser: false))
        {
            return errorResult!;
        }

        var response = await _recommendations
            .BuildSpeedDialAsync(userId, mood, kidsQuota, christmasWindow, debug, cancellationToken, utcOffsetMinutes, refresh)
            .ConfigureAwait(false);
        return Ok(response);
    }

    [HttpGet("Recommendations/Hub")]
    public async Task<ActionResult<MixHubResponse>> GetMixHub(
        [FromQuery] string? christmasWindow = null,
        [FromQuery] int utcOffsetMinutes = 0,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveMixContext(out var userId, out _, out var errorResult, requireUser: false))
        {
            return errorResult!;
        }

        var response = await _recommendations
            .BuildMixHubAsync(userId, christmasWindow, cancellationToken, utcOffsetMinutes)
            .ConfigureAwait(false);
        return Ok(response);
    }

    [HttpGet("Recommendations/Mix/{mixId}")]
    public async Task<ActionResult<RecommendationMixResponse>> GetRecommendationMix(
        [FromRoute] string mixId,
        [FromQuery] string? christmasWindow = null,
        [FromQuery] bool refresh = false,
        [FromQuery] bool debug = false,
        [FromQuery] int utcOffsetMinutes = 0,
        [FromQuery] string? bias = null,
        [FromQuery] string? skipIds = null,
        [FromQuery] string? saveIds = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveMixContext(out var userId, out _, out var errorResult, requireUser: false))
        {
            return errorResult!;
        }

        static string[]? ParseCsvIds(string? raw) =>
            string.IsNullOrWhiteSpace(raw)
                ? null
                : raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Take(50)
                    .ToArray();

        var response = await _recommendations
            .BuildMixAsync(
                userId,
                mixId,
                refresh,
                debug,
                cancellationToken,
                christmasWindow,
                utcOffsetMinutes,
                bias: bias,
                sessionSkipIds: ParseCsvIds(skipIds),
                sessionSaveIds: ParseCsvIds(saveIds))
            .ConfigureAwait(false);
        if (response is null)
        {
            return NotFound();
        }

        return Ok(response);
    }

    [HttpGet("Stats")]
    public async Task<ActionResult<ListeningStatsResponse>> GetListeningStats(
        [FromQuery] string? period = "month",
        CancellationToken cancellationToken = default)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var nowUtc = DateTime.UtcNow;
        var normPeriod = period?.Trim().ToLowerInvariant() switch
        {
            "year" => "year",
            "all" => "all",
            _ => "month"
        };
        var periodStartUtc = normPeriod switch
        {
            "year" => nowUtc.AddDays(-365),
            "all" => DateTime.UnixEpoch,
            _ => nowUtc.AddDays(-30)
        };
        var sinceMs = new DateTimeOffset(periodStartUtc).ToUnixTimeMilliseconds();
        var (totalPlays, earliestMs, trackPlays) = await _store
            .GetListeningStatsEventsAsync(userId, sinceMs, cancellationToken)
            .ConfigureAwait(false);

        var topTracks = new List<ListeningStatEntryDto>();
        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (itemId, count) in trackPlays.OrderByDescending(kv => kv.Value).Take(50))
        {
            var title = itemId;
            var artist = string.Empty;
            if (Guid.TryParse(itemId, out var guid) && _libraryManager.GetItemById(guid) is BaseItem item)
            {
                title = item.Name ?? itemId;
                if (item is Audio audio && audio.Artists is { Count: > 0 })
                {
                    artist = audio.Artists[0];
                }
            }
            if (topTracks.Count < 10)
            {
                topTracks.Add(new ListeningStatEntryDto { Id = itemId, Name = title, Plays = count });
            }
            if (!string.IsNullOrWhiteSpace(artist))
            {
                artistCounts[artist] = artistCounts.GetValueOrDefault(artist) + count;
            }
        }

        var topArtists = artistCounts
            .OrderByDescending(kv => kv.Value)
            .Take(10)
            .Select(kv => new ListeningStatEntryDto { Id = kv.Key, Name = kv.Key, Plays = kv.Value })
            .ToList();

        return Ok(new ListeningStatsResponse
        {
            Period = normPeriod,
            PeriodStartMs = sinceMs,
            EarliestEventMs = earliestMs,
            IsPartialPeriod = normPeriod != "all" && (earliestMs == 0 || earliestMs > sinceMs + 86_400_000L),
            TotalPlays = totalPlays,
            EstimatedMinutes = (int)Math.Round(totalPlays * 3.5),
            TopTracks = topTracks,
            TopArtists = topArtists
        });
    }

    [HttpPost("Recommendations/Radio")]
    public async Task<ActionResult<RecommendationMixResponse>> BuildRadio(
        [FromBody] RadioRequestDto request,
        [FromQuery] bool debug = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveMixContext(out var userId, out _, out var errorResult, requireUser: false))
        {
            return errorResult!;
        }

        var response = await _recommendations
            .BuildRadioAsync(userId, request, debug, cancellationToken)
            .ConfigureAwait(false);
        return Ok(response);
    }

    [HttpPost("Telemetry/Events")]
    public async Task<IActionResult> PostTelemetryEvents([FromBody] TelemetryBatchRequest request)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        if (request?.Events is null || request.Events.Count == 0)
        {
            return Ok(new { accepted = 0 });
        }

        var mapped = request.Events
            .Where(e => !string.IsNullOrWhiteSpace(e.EventType))
            .Select(e => (e.EventType.Trim(), e.ItemId, e.PayloadJson, e.CreatedAt))
            .ToList();
        await _store.InsertTelemetryEventsAsync(userId, mapped).ConfigureAwait(false);
        return Ok(new { accepted = mapped.Count });
    }

    [HttpGet("Exclusions")]
    public async Task<ActionResult<ExclusionsResponse>> GetExclusions()
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var entries = await _store.GetTypedExclusionsAsync(userId).ConfigureAwait(false);
        return Ok(new ExclusionsResponse
        {
            Items = entries.Select(e => new ExclusionEntryDto(e.Kind, e.Id)).ToList(),
            ItemIds = entries.Select(e => e.Id).Distinct().ToList()
        });
    }

    [HttpPost("Exclusions/{itemId}")]
    public async Task<IActionResult> AddExclusion(
        [FromRoute] string itemId,
        [FromBody] ExclusionRequestDto? request = null)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var kind = JanthinaStore.ExclusionKind(request?.ItemKind ?? "song");
        if (!TryParseNonEmptyGuid(itemId, out var id) || kind == null)
        {
            return BadRequest();
        }

        await _store.SetExcludedAsync(userId, itemId, true, kind).ConfigureAwait(false);
        MixCatalogCache.TryRemove(userId, out _);
        return Ok(new { itemId = id.ToString("N"), itemKind = kind, excluded = true });
    }

    [HttpDelete("Exclusions/{itemId}")]
    public async Task<IActionResult> RemoveExclusion([FromRoute] string itemId, [FromQuery] string? itemKind = null)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var kind = JanthinaStore.ExclusionKind(itemKind);
        if (!TryParseNonEmptyGuid(itemId, out var id) || (itemKind != null && kind == null))
        {
            return BadRequest();
        }

        await _store.SetExcludedAsync(userId, itemId, false, kind).ConfigureAwait(false);
        MixCatalogCache.TryRemove(userId, out _);
        return Ok(new { itemId = id.ToString("N"), itemKind = kind, excluded = false });
    }

    // =========================================================================
    // P6.5: Admin Plugin Configuration API
    // =========================================================================

    private static object SerializeAdminConfig(Configuration.PluginConfiguration cfg) => new
    {
        enablePodcastSync = cfg.EnablePodcastSync,
        enableSmartMixes = cfg.EnableSmartMixes,
        enablePreferencesSync = cfg.EnablePreferencesSync,
        enableMediaRequests = cfg.EnableMediaRequests,
        audioMuseBaseUrl = cfg.AudioMuseBaseUrl,
        hasAudioMuseToken = !string.IsNullOrWhiteSpace(cfg.AudioMuseApiToken),
        tombstoneRetentionDays = cfg.TombstoneRetentionDays,
        kidsGenres = cfg.KidsGenres,
        christmasGenres = cfg.ChristmasGenres,
        halloweenGenres = cfg.HalloweenGenres,
        soundtrackGenres = cfg.SoundtrackGenres,
        kidsLibraryIds = cfg.KidsLibraryIds,
        holidayLibraryIds = cfg.HolidayLibraryIds,
        defaultKidsSpeedDialQuota = cfg.DefaultKidsSpeedDialQuota,
        defaultChristmasStartMonth = cfg.DefaultChristmasStartMonth,
        defaultChristmasStartDay = cfg.DefaultChristmasStartDay,
        defaultChristmasEndMonth = cfg.DefaultChristmasEndMonth,
        defaultChristmasEndDay = cfg.DefaultChristmasEndDay
    };

    private static string[]? SanitizeStringList(System.Text.Json.JsonElement el, int maxItems = 64)
    {
        if (el.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
        return el.EnumerateArray()
            .Where(x => x.ValueKind == System.Text.Json.JsonValueKind.String)
            .Select(x => x.GetString()?.Trim() ?? string.Empty)
            .Where(s => s.Length > 0 && s.Length <= 120)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxItems)
            .ToArray();
    }

    private static bool IsValidMonthDay(int month, int day) =>
        month >= 1 && month <= 12 && day >= 1 && day <= DateTime.DaysInMonth(2000, month);

    [HttpGet("admin/config")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult GetAdminConfig()
    {
        if (Plugin.Instance is null) return NotFound();
        return Ok(SerializeAdminConfig(Plugin.Instance.Configuration));
    }

    [HttpPost("admin/config")]
    [Authorize(Policy = "RequiresElevation")]
    public ActionResult UpdateAdminConfig([FromBody] System.Text.Json.JsonElement body)
    {
        if (Plugin.Instance is null) return NotFound();
        if (body.ValueKind != System.Text.Json.JsonValueKind.Object) return BadRequest();

        var cfg = Plugin.Instance.Configuration;
        if (body.TryGetProperty("enablePodcastSync", out var p1) && p1.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
            cfg.EnablePodcastSync = p1.GetBoolean();
        if (body.TryGetProperty("enableSmartMixes", out var p2) && p2.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
            cfg.EnableSmartMixes = p2.GetBoolean();
        if (body.TryGetProperty("enablePreferencesSync", out var p3) && p3.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
            cfg.EnablePreferencesSync = p3.GetBoolean();
        if (body.TryGetProperty("enableMediaRequests", out var p4) && p4.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
            cfg.EnableMediaRequests = p4.GetBoolean();
        if (body.TryGetProperty("audioMuseBaseUrl", out var p5) && p5.ValueKind == System.Text.Json.JsonValueKind.String)
            cfg.AudioMuseBaseUrl = (p5.GetString() ?? string.Empty).Trim();
        if (body.TryGetProperty("tombstoneRetentionDays", out var p6) && p6.TryGetInt32(out var retDays))
            cfg.TombstoneRetentionDays = Math.Clamp(retDays, 7, 365);
        if (body.TryGetProperty("defaultKidsSpeedDialQuota", out var p7) && p7.TryGetInt32(out var quota))
            cfg.DefaultKidsSpeedDialQuota = Math.Clamp(quota, 0, 4);

        if (body.TryGetProperty("kidsGenres", out var g1) && SanitizeStringList(g1) is { } kg) cfg.KidsGenres = kg;
        if (body.TryGetProperty("christmasGenres", out var g2) && SanitizeStringList(g2) is { } cg) cfg.ChristmasGenres = cg;
        if (body.TryGetProperty("halloweenGenres", out var g3) && SanitizeStringList(g3) is { } hg) cfg.HalloweenGenres = hg;
        if (body.TryGetProperty("soundtrackGenres", out var g4) && SanitizeStringList(g4) is { } sg) cfg.SoundtrackGenres = sg;
        if (body.TryGetProperty("kidsLibraryIds", out var l1) && SanitizeStringList(l1) is { } kl) cfg.KidsLibraryIds = kl;
        if (body.TryGetProperty("holidayLibraryIds", out var l2) && SanitizeStringList(l2) is { } hl) cfg.HolidayLibraryIds = hl;

        var sm = body.TryGetProperty("defaultChristmasStartMonth", out var smEl) && smEl.TryGetInt32(out var smv) ? smv : cfg.DefaultChristmasStartMonth;
        var sd = body.TryGetProperty("defaultChristmasStartDay", out var sdEl) && sdEl.TryGetInt32(out var sdv) ? sdv : cfg.DefaultChristmasStartDay;
        var em = body.TryGetProperty("defaultChristmasEndMonth", out var emEl) && emEl.TryGetInt32(out var emv) ? emv : cfg.DefaultChristmasEndMonth;
        var ed = body.TryGetProperty("defaultChristmasEndDay", out var edEl) && edEl.TryGetInt32(out var edv) ? edv : cfg.DefaultChristmasEndDay;
        if (IsValidMonthDay(sm, sd) && IsValidMonthDay(em, ed))
        {
            cfg.DefaultChristmasStartMonth = sm;
            cfg.DefaultChristmasStartDay = sd;
            cfg.DefaultChristmasEndMonth = em;
            cfg.DefaultChristmasEndDay = ed;
        }

        Plugin.Instance.SaveConfiguration();
        MixCatalogCache.Clear();
        return Ok(SerializeAdminConfig(cfg));
    }
}
