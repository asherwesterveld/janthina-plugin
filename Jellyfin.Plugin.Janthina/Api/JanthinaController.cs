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
    private readonly JanthinaStore _store;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly AudioMuseClient _audioMuse;

    public JanthinaController(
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
            Version = Plugin.Instance?.Version.ToString(3) ?? "0.1.0",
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

        var created = await _store.CreateMediaRequestAsync(userId, dto).ConfigureAwait(false);
        return Created($"Janthina/requests/{created.Id}", created);
    }

    [HttpDelete("requests/{id}")]
    public async Task<IActionResult> DeleteRequest([FromRoute] string id)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var deleted = await _store.DeleteMediaRequestAsync(userId, id).ConfigureAwait(false);
        return deleted ? NoContent() : NotFound();
    }

    [HttpGet("mixes/supermix")]
    public ActionResult<SmartMixResponse> GetSupermix([FromQuery] int limit = 50)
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
            Limit = safeLimit
        }).OfType<Audio>();

        var topPlayed = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.PlayCount, SortOrder.Descending), (ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit
        }).OfType<Audio>();

        var discovery = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit
        }).OfType<Audio>();

        var blended = InterleaveTracks(favs, topPlayed, discovery);
        var items = SpreadByArtist(blended, safeLimit).Select(MapMixItem).ToList();

        return Ok(new SmartMixResponse
        {
            Name = "My Supermix",
            MixType = "supermix",
            Source = "jellyfin",
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = items
        });
    }

    [HttpGet("mixes/forgotten-favorites")]
    public ActionResult<SmartMixResponse> GetForgottenFavorites([FromQuery] int limit = 40)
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
        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            IsFavorite = true,
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = 500
        };

        var candidates = _libraryManager.GetItemList(query)
            .OfType<Audio>()
            .Where(a =>
            {
                var data = _userDataManager.GetUserData(user, a);
                return data?.LastPlayedDate == null || data.LastPlayedDate < cutoff;
            });

        var items = SpreadByArtist(candidates, safeLimit).Select(MapMixItem).ToList();

        return Ok(new SmartMixResponse
        {
            Name = "Forgotten Favorites",
            MixType = "forgotten-favorites",
            Source = "jellyfin",
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = items
        });
    }

    [HttpGet("mixes/recently-discovered")]
    public ActionResult<SmartMixResponse> GetRecentlyDiscovered([FromQuery] int limit = 40)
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
        var items = SpreadByArtist(candidates, safeLimit).Select(MapMixItem).ToList();

        return Ok(new SmartMixResponse
        {
            Name = "Recently Discovered",
            MixType = "recently-discovered",
            Source = "jellyfin",
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = items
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
        if (seed is null)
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

                if (_libraryManager.GetItemById(id) is Audio audio)
                {
                    audioMuseTracks.Add(audio);
                }
            }
        }

        if (audioMuseTracks.Count >= 5)
        {
            return Ok(new SmartMixResponse
            {
                Name = $"Mix based on {seed.Name}",
                MixType = "instant",
                Source = "audiomuse",
                GeneratedAtMs = JanthinaStore.NowMs(),
                Items = audioMuseTracks.Take(safeLimit).Select(MapMixItem).ToList()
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
        .Where(a => seenIds.Add(a.Id));

        var jfSpread = SpreadByArtist(genreMatches, safeLimit - audioMuseTracks.Count);
        var combined = audioMuseTracks.Concat(jfSpread).Take(safeLimit).Select(MapMixItem).ToList();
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

    private static List<Audio> SpreadByArtist(
        IEnumerable<Audio> candidates,
        int limit,
        int maxPerArtist = 3)
    {
        var result = new List<Audio>(limit);
        var seenTracks = new HashSet<Guid>();
        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var track in candidates)
        {
            if (result.Count >= limit)
            {
                break;
            }

            if (!seenTracks.Add(track.Id))
            {
                continue;
            }

            var artistKey = track.Artists.FirstOrDefault() ?? track.AlbumArtists.FirstOrDefault() ?? string.Empty;
            var count = artistCounts.GetValueOrDefault(artistKey, 0);
            if (!string.IsNullOrEmpty(artistKey) && count >= maxPerArtist)
            {
                continue;
            }

            artistCounts[artistKey] = count + 1;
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
}
