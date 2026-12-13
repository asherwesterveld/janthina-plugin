using System.Net.Mime;
using System.Security.Claims;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Janthina.Data;
using Jellyfin.Plugin.Janthina.Models;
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

    public JanthinaController(
        JanthinaStore store,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager)
    {
        _store = store;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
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
        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            OrderBy = [(ItemSortBy.PlayCount, SortOrder.Descending), (ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit
        };

        var items = _libraryManager.GetItemList(query)
            .OfType<Audio>()
            .Select(MapMixItem)
            .ToList();

        return Ok(new SmartMixResponse
        {
            Name = "Supermix",
            MixType = "supermix",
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
            Limit = 500
        };

        var items = _libraryManager.GetItemList(query)
            .OfType<Audio>()
            .Where(a =>
            {
                var data = _userDataManager.GetUserData(user, a);
                return data?.LastPlayedDate == null || data.LastPlayedDate < cutoff;
            })
            .Take(safeLimit)
            .Select(MapMixItem)
            .ToList();

        return Ok(new SmartMixResponse
        {
            Name = "Forgotten Favorites",
            MixType = "forgotten-favorites",
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = items
        });
    }

    [HttpGet("mixes/instant")]
    public ActionResult<SmartMixResponse> GetInstantMix(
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
        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Audio],
            Recursive = true,
            Genres = seed.Genres,
            OrderBy = [(ItemSortBy.Random, SortOrder.Ascending)],
            Limit = safeLimit
        };

        var items = _libraryManager.GetItemList(query)
            .OfType<Audio>()
            .Where(a => a.Id != seedItemId)
            .Select(MapMixItem)
            .ToList();

        return Ok(new SmartMixResponse
        {
            Name = $"Mix based on {seed.Name}",
            MixType = "instant",
            GeneratedAtMs = JanthinaStore.NowMs(),
            Items = items
        });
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
