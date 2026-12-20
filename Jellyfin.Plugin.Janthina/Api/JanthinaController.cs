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
    private static readonly TimeSpan MixCatalogTtl = TimeSpan.FromMinutes(10);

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

    private bool TryGetUserId(out Guid userId)
    {
        var raw = User.FindFirstValue("Jellyfin-UserId")
                  ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(raw, out userId);
    }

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
                AudioMuse = !string.IsNullOrWhiteSpace(cfg?.AudioMuseBaseUrl)
            }
        });
    }

    [HttpGet("podcasts/sync")]
    public async Task<ActionResult<PodcastSyncResponse>> GetPodcastSync([FromQuery] long since = 0)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        return Ok(await _store.GetPodcastSyncAsync(userId, since).ConfigureAwait(false));
    }

    [HttpPost("podcasts/sync")]
    public async Task<ActionResult<PodcastSyncResponse>> PostPodcastSync([FromBody] PodcastSyncRequest request)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        return Ok(await _store.MergePodcastSyncAsync(userId, request).ConfigureAwait(false));
    }

    [HttpGet("preferences")]
    public async Task<ActionResult<UserPreferencesDto>> GetPreferences()
    {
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
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        return Ok(await _store.UpsertPreferencesAsync(userId, dto).ConfigureAwait(false));
    }

    [HttpGet("requests")]
    public async Task<ActionResult<List<MediaRequestDto>>> GetRequests()
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        return Ok(await _store.GetMediaRequestsAsync(userId).ConfigureAwait(false));
    }

    [HttpPost("requests")]
    public async Task<ActionResult<MediaRequestDto>> CreateRequest([FromBody] CreateMediaRequestDto dto)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(dto.Title))
        {
            return BadRequest("Title is required.");
        }

        var username = _userManager.GetUserById(userId)?.Username;
        var created = await _store.CreateMediaRequestAsync(userId, dto, username).ConfigureAwait(false);
        var cfg = Plugin.Instance?.Configuration;
        _ = _sheets.PushUpsertAsync(cfg?.GoogleSheetsWebhookUrl, cfg?.GoogleSheetsWebhookSecret, created);
        return Created($"Janthina/requests/{created.Id}", created);
    }

    [HttpPut("requests/{id}")]
    public async Task<ActionResult<MediaRequestDto>> UpdateRequest(
        [FromRoute] string id,
        [FromBody] UpdateMediaRequestDto dto)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var updated = await _store.UpdateMediaRequestAsync(userId, id, dto).ConfigureAwait(false);
        if (updated is null)
        {
            return NotFound();
        }

        var cfg = Plugin.Instance?.Configuration;
        _ = _sheets.PushUpsertAsync(cfg?.GoogleSheetsWebhookUrl, cfg?.GoogleSheetsWebhookSecret, updated);
        return Ok(updated);
    }

    [HttpDelete("requests/{id}")]
    public async Task<IActionResult> DeleteRequest([FromRoute] string id)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var deleted = await _store.DeleteMediaRequestAsync(userId, id).ConfigureAwait(false);
        if (!deleted)
        {
            return NotFound();
        }

        var cfg = Plugin.Instance?.Configuration;
        _ = _sheets.PushDeleteAsync(cfg?.GoogleSheetsWebhookUrl, cfg?.GoogleSheetsWebhookSecret, id);
        return NoContent();
    }

    [HttpPost("requests/sync-sheet")]
    public async Task<ActionResult<List<MediaRequestDto>>> SyncRequestsWithSheet()
    {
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

        var cfg = Plugin.Instance?.Configuration;
        _ = _sheets.PushUpsertAsync(cfg?.GoogleSheetsWebhookUrl, cfg?.GoogleSheetsWebhookSecret, updated);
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

        var cfg = Plugin.Instance?.Configuration;
        _ = _sheets.PushDeleteAsync(cfg?.GoogleSheetsWebhookUrl, cfg?.GoogleSheetsWebhookSecret, id);
        return NoContent();
    }

    private async Task PullAndPushSheetAsync(CancellationToken ct)
    {
        var cfg = Plugin.Instance?.Configuration;
        if (string.IsNullOrWhiteSpace(cfg?.GoogleSheetsWebhookUrl))
        {
            return;
        }

        var statuses = await _sheets.PullStatusesAsync(
            cfg.GoogleSheetsWebhookUrl,
            cfg.GoogleSheetsWebhookSecret,
            ct).ConfigureAwait(false);

        if (statuses.Count > 0)
        {
            await _store.ApplySheetStatusUpdatesAsync(statuses).ConfigureAwait(false);
        }

        var all = await _store.GetAllMediaRequestsWithUserIdsAsync().ConfigureAwait(false);
        foreach (var (uid, item) in all)
        {
            var pushedItem = item;
            var backfilled = false;
            if (string.IsNullOrWhiteSpace(item.Username) && uid != Guid.Empty)
            {
                var uname = _userManager.GetUserById(uid)?.Username;
                if (!string.IsNullOrWhiteSpace(uname))
                {
                    await _store.BackfillRequestUsernameAsync(item.Id, uname).ConfigureAwait(false);
                    pushedItem = new MediaRequestDto
                    {
                        Id = item.Id,
                        Title = item.Title,
                        Artist = item.Artist,
                        Album = item.Album,
                        Kind = item.Kind,
                        ExternalId = item.ExternalId,
                        SourceUrl = item.SourceUrl,
                        Notes = item.Notes,
                        Username = uname,
                        Status = item.Status,
                        CreatedAt = item.CreatedAt,
                        UpdatedAt = item.UpdatedAt
                    };
                    backfilled = true;
                }
            }

            if (backfilled || !statuses.ContainsKey(item.Id))
            {
                await _sheets.PushUpsertAsync(
                    cfg.GoogleSheetsWebhookUrl,
                    cfg.GoogleSheetsWebhookSecret,
                    pushedItem,
                    ct).ConfigureAwait(false);
            }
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
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        if (!refresh &&
            MixCatalogCache.TryGetValue(userId, out var cached) &&
            cached.ExpiresUtc > DateTime.UtcNow)
        {
            return Ok(cached.Cards);
        }

        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return Unauthorized();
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

        var topTracks = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.PlayCount, SortOrder.Descending)],
            Limit = 120
        }).OfType<Audio>().ToList();

        var recentAdded = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.DateCreated, SortOrder.Descending)],
            Limit = 30
        }).OfType<Audio>().ToList();

        var favTracks = _libraryManager.GetItemList(new InternalItemsQuery(user)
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
        var explorePreviews = ExtractPreviewIds(recentAdded.Where(a => (_userDataManager.GetUserData(user, a)?.PlayCount ?? 0) == 0).Concat(recentAdded).Concat(topTracks));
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
            var plays = Math.Max(1, _userDataManager.GetUserData(user, t)?.PlayCount ?? 1);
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

        foreach (var kv in artistScores.OrderByDescending(x => x.Value.Count).Where(x => x.Value.ArtistId != null).Take(2))
        {
            var artistId = kv.Value.ArtistId!.Value;
            var seedTracks = topTracks
                .Where(t => ((t.Artists ?? []).FirstOrDefault() ?? (t.AlbumArtists ?? []).FirstOrDefault()) == kv.Key)
                .ToList();
            var previews = ExtractPreviewIds(seedTracks);
            if (previews.Count < 4)
            {
                var more = _libraryManager.GetItemList(new InternalItemsQuery(user)
                {
                    IncludeItemTypes = [BaseItemKind.Audio],
                    Recursive = true,
                    ArtistIds = [artistId],
                    OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
                    Limit = 40
                }).OfType<Audio>();
                previews = ExtractPreviewIds(seedTracks.Concat(more));
            }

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
            var previews = ExtractPreviewIds(seedTracks);
            if (previews.Count < 4)
            {
                var more = _libraryManager.GetItemList(new InternalItemsQuery(user)
                {
                    IncludeItemTypes = [BaseItemKind.Audio],
                    Recursive = true,
                    Genres = [kv.Key],
                    OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
                    Limit = 40
                }).OfType<Audio>();
                previews = ExtractPreviewIds(seedTracks.Concat(more));
            }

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
            var previews = ExtractPreviewIds(seedTracks);
            if (previews.Count < 4)
            {
                var more = _libraryManager.GetItemList(new InternalItemsQuery(user)
                {
                    IncludeItemTypes = [BaseItemKind.Audio],
                    Recursive = true,
                    Years = Enumerable.Range(kv.Key, 10).ToArray(),
                    OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
                    Limit = 40
                }).OfType<Audio>();
                previews = ExtractPreviewIds(seedTracks.Concat(more));
            }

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

        if (DateTime.UtcNow.Month == 12)
        {
            var christmasTracks = GetChristmasTracks(user);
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
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return Unauthorized();
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var candidates = GetChristmasTracks(user)
            .OrderByDescending(a => _userDataManager.GetUserData(user, a)?.IsFavorite == true ? 1 : 0)
            .ThenByDescending(a => _userDataManager.GetUserData(user, a)?.PlayCount ?? 0);

        var items = SpreadTracks(candidates, safeLimit, maxPerArtist: 4, maxPerAlbum: 4, excludedIds: disliked)
            .Select(MapMixItem)
            .ToList();

        return Ok(new SmartMixResponse
        {
            Name = "Christmas Mix",
            MixType = "christmas",
            Source = "jellyfin",
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = items
        });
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

        await _store.SetDislikedTrackAsync(userId, itemId, disliked: true).ConfigureAwait(false);
        return NoContent();
    }

    [HttpDelete("dislikes/{itemId}")]
    public async Task<ActionResult> RemoveDislike(string itemId)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        await _store.SetDislikedTrackAsync(userId, itemId, disliked: false).ConfigureAwait(false);
        return NoContent();
    }

    [HttpGet("mixes/supermix")]
    public async Task<ActionResult<SmartMixResponse>> GetSupermix([FromQuery] int limit = 50)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return Unauthorized();
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var favs = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            IsFavorite = true,
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit * 2
        }).OfType<Audio>();

        var topPlayed = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.PlayCount, SortOrder.Descending), (ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit * 2
        }).OfType<Audio>();

        var discovery = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit * 2
        }).OfType<Audio>();

        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var blended = InterleaveTracks(favs, topPlayed, discovery);
        var items = SpreadTracks(blended, safeLimit, maxPerArtist: 3, maxPerAlbum: 3, excludedIds: disliked).Select(MapMixItem).ToList();

        return Ok(new SmartMixResponse
        {
            Name = "My Mix",
            MixType = "supermix",
            Source = "jellyfin",
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = items
        });
    }

    [HttpGet("mixes/forgotten-favorites")]
    public async Task<ActionResult<SmartMixResponse>> GetForgottenFavorites([FromQuery] int limit = 40)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return Unauthorized();
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var cutoff = DateTime.UtcNow.AddDays(-30);

        var favs = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            IsFavorite = true,
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = 300
        }).OfType<Audio>();

        var pastHeavy = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.PlayCount, SortOrder.Descending)],
            Limit = 500
        }).OfType<Audio>()
        .Where(a => (_userDataManager.GetUserData(user, a)?.PlayCount ?? 0) >= 3);

        var candidates = InterleaveTwo(favs, pastHeavy)
            .Where(a =>
            {
                var data = _userDataManager.GetUserData(user, a);
                return data?.LastPlayedDate == null || data.LastPlayedDate < cutoff;
            });

        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var items = SpreadTracks(candidates, safeLimit, maxPerArtist: 3, maxPerAlbum: 3, excludedIds: disliked).Select(MapMixItem).ToList();

        return Ok(new SmartMixResponse
        {
            Name = "Forgotten Favorites",
            MixType = "forgotten-favorites",
            Source = "jellyfin",
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = items
        });
    }

    [HttpGet("mixes/on-repeat")]
    public async Task<ActionResult<SmartMixResponse>> GetOnRepeat([FromQuery] int limit = 40)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return Unauthorized();
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var allTop = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.PlayCount, SortOrder.Descending)],
            Limit = 500
        }).OfType<Audio>().ToList();

        var recentCutoff = DateTime.UtcNow.AddDays(-21);
        var candidates = allTop.Where(a =>
        {
            var data = _userDataManager.GetUserData(user, a);
            return (data?.PlayCount ?? 0) >= 2 && data?.LastPlayedDate >= recentCutoff;
        }).ToList();

        if (candidates.Count < 10)
        {
            var widerCutoff = DateTime.UtcNow.AddDays(-60);
            candidates = allTop.Where(a =>
            {
                var data = _userDataManager.GetUserData(user, a);
                return (data?.PlayCount ?? 0) >= 2 && data?.LastPlayedDate >= widerCutoff;
            }).ToList();
        }

        if (candidates.Count == 0)
        {
            candidates = allTop.Where(a => (_userDataManager.GetUserData(user, a)?.PlayCount ?? 0) >= 1).ToList();
        }

        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var items = SpreadTracks(candidates, safeLimit, maxPerArtist: 4, maxPerAlbum: 3, excludedIds: disliked).Select(MapMixItem).ToList();

        return Ok(new SmartMixResponse
        {
            Name = "On Repeat",
            MixType = "on-repeat",
            Source = "jellyfin",
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = items
        });
    }

    [HttpGet("mixes/recently-discovered")]
    public async Task<ActionResult<SmartMixResponse>> GetRecentlyDiscovered([FromQuery] int limit = 40)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return Unauthorized();
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var recent = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.DateCreated, SortOrder.Descending)],
            Limit = safeLimit * 5
        }).OfType<Audio>().ToList();

        var lowPlay = recent.Where(a =>
        {
            var data = _userDataManager.GetUserData(user, a);
            return (data?.PlayCount ?? 0) <= 2;
        });

        var candidates = lowPlay.Concat(recent);
        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        var items = SpreadTracks(candidates, safeLimit, maxPerArtist: 3, maxPerAlbum: 3, excludedIds: disliked).Select(MapMixItem).ToList();

        return Ok(new SmartMixResponse
        {
            Name = "Recently Discovered",
            MixType = "recently-discovered",
            Source = "jellyfin",
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = items
        });
    }

    [HttpGet("mixes/explore")]
    public async Task<ActionResult<SmartMixResponse>> GetExploreMix([FromQuery] int limit = 40)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return Unauthorized();
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var recentSeeds = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
            Limit = 10
        }).OfType<Audio>();

        var favSeeds = _libraryManager.GetItemList(new InternalItemsQuery(user)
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
            var data = _userDataManager.GetUserData(user, a);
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

                if (_libraryManager.GetItemById(id) is Audio audio && audio.IsVisible(user) && IsUnheardOrStale(audio))
                {
                    audioMuseCandidates.Add(audio);
                }
            }
        }

        var seedGenres = seeds.SelectMany(s => s.Genres).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToArray();
        var genreCandidates = _libraryManager.GetItemList(new InternalItemsQuery(user)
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

        return Ok(new SmartMixResponse
        {
            Name = "Explore Mix",
            MixType = "explore",
            Source = source,
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = combined.Select(MapMixItem).ToList()
        });
    }

    [HttpGet("mixes/artist")]
    public async Task<ActionResult<SmartMixResponse>> GetArtistMix(
        [FromQuery] Guid artistId,
        [FromQuery] int limit = 40)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return Unauthorized();
        }

        var artistItem = _libraryManager.GetItemById(artistId);
        if (artistItem is null || !artistItem.IsVisible(user))
        {
            return NotFound("Artist not found.");
        }

        var safeLimit = Math.Clamp(limit, 1, 200);
        var artistTracks = _libraryManager.GetItemList(new InternalItemsQuery(user)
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
                if (_libraryManager.GetItemById(id) is Audio audio && audio.IsVisible(user))
                {
                    similarTracks.Add(audio);
                }
            }
        }

        var genrePad = _libraryManager.GetItemList(new InternalItemsQuery(user)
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

        return Ok(new SmartMixResponse
        {
            Name = $"{artistItem.Name} Mix",
            MixType = "artist",
            Source = source,
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = spread.Select(MapMixItem).ToList()
        });
    }

    [HttpGet("mixes/genre")]
    public async Task<ActionResult<SmartMixResponse>> GetGenreMix(
        [FromQuery] string genre,
        [FromQuery] int limit = 40)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(genre))
        {
            return BadRequest("genre is required.");
        }

        var user = _userManager.GetUserById(userId);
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
        return Ok(new SmartMixResponse
        {
            Name = $"{genre.Trim()} Mix",
            MixType = "genre",
            Source = "jellyfin",
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = spread.Select(MapMixItem).ToList()
        });
    }

    [HttpGet("mixes/decade")]
    public async Task<ActionResult<SmartMixResponse>> GetDecadeMix(
        [FromQuery] int decade,
        [FromQuery] int limit = 40)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var user = _userManager.GetUserById(userId);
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
        return Ok(new SmartMixResponse
        {
            Name = $"{decade}s Mix",
            MixType = "decade",
            Source = "jellyfin",
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = spread.Select(MapMixItem).ToList()
        });
    }

    [HttpGet("mixes/instant")]
    public async Task<ActionResult<SmartMixResponse>> GetInstantMix(
        [FromQuery] Guid seedItemId,
        [FromQuery] int limit = 40)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return Unauthorized();
        }

        var seed = _libraryManager.GetItemById(seedItemId);
        if (seed is null || !seed.IsVisible(user))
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

                if (_libraryManager.GetItemById(id) is Audio audio && audio.IsVisible(user))
                {
                    audioMuseTracks.Add(audio);
                }
            }
        }

        var disliked = await _store.GetDislikedTrackIdsAsync(userId, HttpContext.RequestAborted).ConfigureAwait(false);
        if (audioMuseTracks.Count >= 5)
        {
            return Ok(new SmartMixResponse
            {
                Name = $"Mix based on {seed.Name}",
                MixType = "instant",
                Source = "audiomuse",
                GeneratedAtMs = JanthinaStore.NowMs(),
                Items = audioMuseTracks
                    .Where(a => !disliked.Contains(a.Id.ToString("N")))
                    .Take(safeLimit)
                    .Select(MapMixItem)
                    .ToList()
            });
        }

        var genreMatches = _libraryManager.GetItemList(new InternalItemsQuery(user)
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
            .Take(safeLimit)
            .Select(MapMixItem)
            .ToList();
        var source = audioMuseTracks.Count > 0 ? "hybrid" : "jellyfin";

        return Ok(new SmartMixResponse
        {
            Name = $"Mix based on {seed.Name}",
            MixType = "instant",
            Source = source,
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = combined
        });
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

    private static SmartMixItemDto MapMixItem(Audio audio) => new()
    {
        Id = audio.Id,
        Title = audio.Name,
        Artist = audio.Artists.FirstOrDefault() ?? audio.AlbumArtists.FirstOrDefault() ?? string.Empty,
        Album = audio.Album,
        AlbumId = audio.AlbumEntity?.Id,
        RunTimeTicks = audio.RunTimeTicks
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
        CancellationToken cancellationToken = default)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var response = await _recommendations
            .BuildSpeedDialAsync(userId, mood, kidsQuota, christmasWindow, debug, cancellationToken)
            .ConfigureAwait(false);
        return Ok(response);
    }

    [HttpGet("Recommendations/Hub")]
    public async Task<ActionResult<MixHubResponse>> GetMixHub(
        [FromQuery] string? christmasWindow = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var response = await _recommendations
            .BuildMixHubAsync(userId, christmasWindow, cancellationToken)
            .ConfigureAwait(false);
        return Ok(response);
    }

    [HttpGet("Recommendations/Mix/{mixId}")]
    public async Task<ActionResult<RecommendationMixResponse>> GetRecommendationMix(
        [FromRoute] string mixId,
        [FromQuery] bool refresh = false,
        [FromQuery] bool debug = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var response = await _recommendations
            .BuildMixAsync(userId, mixId, refresh, debug, cancellationToken)
            .ConfigureAwait(false);
        if (response is null)
        {
            return NotFound();
        }

        return Ok(response);
    }

    [HttpPost("Recommendations/Radio")]
    public async Task<ActionResult<RecommendationMixResponse>> BuildRadio(
        [FromBody] RadioRequestDto request,
        [FromQuery] bool debug = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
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

        var ids = await _store.GetExcludedIdsAsync(userId).ConfigureAwait(false);
        return Ok(new ExclusionsResponse { ItemIds = ids.ToList() });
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

        await _store.SetExcludedAsync(userId, itemId, true, request?.ItemKind ?? "song").ConfigureAwait(false);
        return Ok(new { itemId, excluded = true });
    }

    [HttpDelete("Exclusions/{itemId}")]
    public async Task<IActionResult> RemoveExclusion([FromRoute] string itemId)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        await _store.SetExcludedAsync(userId, itemId, false).ConfigureAwait(false);
        return Ok(new { itemId, excluded = false });
    }
}
