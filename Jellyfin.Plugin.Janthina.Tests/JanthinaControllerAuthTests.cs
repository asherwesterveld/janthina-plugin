using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Plugin.Janthina.Api;
using Jellyfin.Plugin.Janthina.Configuration;
using Jellyfin.Plugin.Janthina.Data;
using Jellyfin.Plugin.Janthina.Models;
using Jellyfin.Plugin.Janthina.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Janthina.Tests;

[CollectionDefinition("PluginInstance")]
public sealed class PluginInstanceCollection : ICollectionFixture<PluginTestHost>;

public sealed class PluginTestHost : IDisposable
{
    private readonly string _pluginDir;
    private PluginConfiguration? _snapshot;

    public PluginTestHost()
    {
        _pluginDir = Directory.CreateTempSubdirectory("janthina-plugin-host-").FullName;
        if (Plugin.Instance is null)
        {
            var appPaths = InterfaceStub<IApplicationPaths>.Create((_, method, _) =>
                method.ReturnType == typeof(string) ? _pluginDir : null);
            var xml = InterfaceStub<IXmlSerializer>.Create((_, method, _) =>
                method.Name.StartsWith("Deserialize", StringComparison.Ordinal)
                    ? new PluginConfiguration()
                    : null);
            _ = new Plugin(appPaths, xml);
        }
    }

    public void SaveConfigSnapshot()
    {
        var cfg = Plugin.Instance!.Configuration;
        _snapshot = new PluginConfiguration
        {
            EnablePodcastSync = cfg.EnablePodcastSync,
            EnableSmartMixes = cfg.EnableSmartMixes,
            EnablePreferencesSync = cfg.EnablePreferencesSync,
            EnableMediaRequests = cfg.EnableMediaRequests,
            AudioMuseBaseUrl = cfg.AudioMuseBaseUrl,
            AudioMuseApiToken = cfg.AudioMuseApiToken,
            GoogleSheetsWebhookUrl = cfg.GoogleSheetsWebhookUrl,
            GoogleSheetsWebhookSecret = cfg.GoogleSheetsWebhookSecret,
            TombstoneRetentionDays = cfg.TombstoneRetentionDays,
            KidsGenres = [.. cfg.KidsGenres],
            ChristmasGenres = [.. cfg.ChristmasGenres],
            HalloweenGenres = [.. cfg.HalloweenGenres],
            SoundtrackGenres = [.. cfg.SoundtrackGenres],
            KidsLibraryIds = [.. cfg.KidsLibraryIds],
            HolidayLibraryIds = [.. cfg.HolidayLibraryIds],
            DefaultKidsSpeedDialQuota = cfg.DefaultKidsSpeedDialQuota,
            DefaultChristmasStartMonth = cfg.DefaultChristmasStartMonth,
            DefaultChristmasStartDay = cfg.DefaultChristmasStartDay,
            DefaultChristmasEndMonth = cfg.DefaultChristmasEndMonth,
            DefaultChristmasEndDay = cfg.DefaultChristmasEndDay
        };
    }

    public void RestoreConfigSnapshot()
    {
        if (_snapshot is null || Plugin.Instance is null)
        {
            return;
        }

        var cfg = Plugin.Instance.Configuration;
        cfg.EnablePodcastSync = _snapshot.EnablePodcastSync;
        cfg.EnableSmartMixes = _snapshot.EnableSmartMixes;
        cfg.EnablePreferencesSync = _snapshot.EnablePreferencesSync;
        cfg.EnableMediaRequests = _snapshot.EnableMediaRequests;
        cfg.AudioMuseBaseUrl = _snapshot.AudioMuseBaseUrl;
        cfg.AudioMuseApiToken = _snapshot.AudioMuseApiToken;
        cfg.GoogleSheetsWebhookUrl = _snapshot.GoogleSheetsWebhookUrl;
        cfg.GoogleSheetsWebhookSecret = _snapshot.GoogleSheetsWebhookSecret;
        cfg.TombstoneRetentionDays = _snapshot.TombstoneRetentionDays;
        cfg.KidsGenres = [.. _snapshot.KidsGenres];
        cfg.ChristmasGenres = [.. _snapshot.ChristmasGenres];
        cfg.HalloweenGenres = [.. _snapshot.HalloweenGenres];
        cfg.SoundtrackGenres = [.. _snapshot.SoundtrackGenres];
        cfg.KidsLibraryIds = [.. _snapshot.KidsLibraryIds];
        cfg.HolidayLibraryIds = [.. _snapshot.HolidayLibraryIds];
        cfg.DefaultKidsSpeedDialQuota = _snapshot.DefaultKidsSpeedDialQuota;
        cfg.DefaultChristmasStartMonth = _snapshot.DefaultChristmasStartMonth;
        cfg.DefaultChristmasStartDay = _snapshot.DefaultChristmasStartDay;
        cfg.DefaultChristmasEndMonth = _snapshot.DefaultChristmasEndMonth;
        cfg.DefaultChristmasEndDay = _snapshot.DefaultChristmasEndDay;
    }

    public void Dispose()
    {
        if (Directory.Exists(_pluginDir))
        {
            Directory.Delete(_pluginDir, recursive: true);
        }
    }
}

internal class InterfaceStub<T> : DispatchProxy where T : class
{
    private Func<object, MethodInfo, object?[]?, object?>? _handler;

    public static T Create(Func<object, MethodInfo, object?[]?, object?>? handler = null)
    {
        var proxy = Create<T, InterfaceStub<T>>();
        ((InterfaceStub<T>)(object)proxy)._handler = handler;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod is null)
        {
            return null;
        }

        if (_handler is not null)
        {
            var custom = _handler(this, targetMethod, args);
            if (custom is not null)
            {
                return custom;
            }
        }

        var returnType = targetMethod.ReturnType;
        if (returnType == typeof(void))
        {
            return null;
        }

        if (returnType == typeof(IReadOnlyList<BaseItem>) || returnType == typeof(List<BaseItem>))
        {
            return new List<BaseItem>();
        }

        return returnType.IsValueType ? Activator.CreateInstance(returnType) : null;
    }
}

[Collection("PluginInstance")]
public sealed class JanthinaControllerAuthTests : IDisposable
{
    private readonly PluginTestHost _host;
    private readonly string _dbPath;
    private readonly JanthinaStore _store;

    public JanthinaControllerAuthTests(PluginTestHost host)
    {
        _host = host;
        _host.SaveConfigSnapshot();
        var cfg = Plugin.Instance!.Configuration;
        cfg.EnablePodcastSync = true;
        cfg.EnableSmartMixes = true;
        cfg.EnablePreferencesSync = true;
        cfg.EnableMediaRequests = true;
        cfg.GoogleSheetsWebhookUrl = string.Empty;
        cfg.GoogleSheetsWebhookSecret = string.Empty;

        _dbPath = Path.Combine(Path.GetTempPath(), $"janthina_auth_{Guid.NewGuid():N}.db");
        _store = new JanthinaStore(_dbPath);
    }

    public void Dispose()
    {
        _host.RestoreConfigSnapshot();
        _store.Dispose();
        if (File.Exists(_dbPath))
        {
            File.Delete(_dbPath);
        }
    }

    private JanthinaController CreateController(ClaimsPrincipal user)
    {
        var libraryManager = InterfaceStub<ILibraryManager>.Create();
        var userManager = InterfaceStub<IUserManager>.Create();
        var userDataManager = InterfaceStub<IUserDataManager>.Create();
        var audioMuse = new AudioMuseClient(NullLogger<AudioMuseClient>.Instance);
        var sheets = new GoogleSheetsSyncClient(NullLogger<GoogleSheetsSyncClient>.Instance);
        var recommendations = new RecommendationEngine(
            _store, libraryManager, userManager, userDataManager, audioMuse);

        var controller = new JanthinaController(
            _store, libraryManager, userManager, userDataManager, audioMuse, sheets, recommendations);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = user }
        };
        return controller;
    }

    private static ClaimsPrincipal PrincipalWithClaims(params Claim[] claims) =>
        new(new ClaimsIdentity(claims, "TestAuth"));

    private static ClaimsPrincipal PrincipalForUser(Guid userId, string claimType = "Jellyfin-UserId") =>
        PrincipalWithClaims(new Claim(claimType, userId.ToString("D")));

    private static int? GetStatusCode(object? result) =>
        (result as IStatusCodeActionResult)?.StatusCode
        ?? (result as ActionResult)?.GetType().GetProperty("StatusCode")?.GetValue(result) as int?;

    // =========================================================================
    // 1. Reflection Checks for [Authorize] and RequiresElevation Policy
    // =========================================================================

    [Fact]
    public void ControllerHasClassLevelAuthorizeAndNoAllowAnonymousActions()
    {
        var controllerType = typeof(JanthinaController);
        var classAuthorize = controllerType.GetCustomAttributes<AuthorizeAttribute>(inherit: false).ToList();
        Assert.Single(classAuthorize);
        Assert.Null(classAuthorize[0].Policy);

        Assert.Empty(controllerType.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false));

        var httpActions = controllerType
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any())
            .ToList();

        Assert.NotEmpty(httpActions);
        foreach (var action in httpActions)
        {
            Assert.Empty(action.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false));
        }
    }

    [Theory]
    [InlineData(nameof(JanthinaController.SyncRequestsWithSheet))]
    [InlineData(nameof(JanthinaController.GetAdminRequests))]
    [InlineData(nameof(JanthinaController.UpdateAdminRequest))]
    [InlineData(nameof(JanthinaController.DeleteAdminRequest))]
    [InlineData(nameof(JanthinaController.GetAdminConfig))]
    [InlineData(nameof(JanthinaController.UpdateAdminConfig))]
    public void AdminAndElevatedEndpointsRequireElevationPolicy(string methodName)
    {
        var method = typeof(JanthinaController).GetMethod(methodName);
        Assert.NotNull(method);
        var attrs = method.GetCustomAttributes<AuthorizeAttribute>(inherit: false).ToList();
        Assert.Contains(attrs, a => a.Policy == "RequiresElevation");
    }

    // =========================================================================
    // 2. Unauthenticated / Missing Claim / Guid.Empty -> 401 Unauthorized
    // =========================================================================

    public static IEnumerable<object[]> InvalidPrincipals()
    {
        yield return [new ClaimsPrincipal()];
        yield return [new ClaimsPrincipal(new ClaimsIdentity([], "TestAuth"))];
        yield return [PrincipalWithClaims(new Claim("Jellyfin-UserId", Guid.Empty.ToString("D")))];
        yield return [PrincipalWithClaims(new Claim(ClaimTypes.NameIdentifier, Guid.Empty.ToString("D")))];
        yield return [PrincipalWithClaims(new Claim("Jellyfin-UserId", "not-a-guid"))];
    }

    [Theory]
    [MemberData(nameof(InvalidPrincipals))]
    public async Task UserScopedEndpointsReturn401WhenUserIdClaimIsMissingOrInvalid(ClaimsPrincipal principal)
    {
        var controller = CreateController(principal);
        var sampleGuid = Guid.NewGuid();
        var sampleGuidStr = sampleGuid.ToString("N");

        Assert.IsType<UnauthorizedResult>((await controller.GetPodcastSync()).Result);
        Assert.IsType<UnauthorizedResult>((await controller.PostPodcastSync(new PodcastSyncRequest { CursorVersion = 2 })).Result);
        Assert.IsType<UnauthorizedResult>((await controller.GetPreferences()).Result);
        Assert.IsType<UnauthorizedResult>((await controller.PutPreferences(new UserPreferencesDto())).Result);
        Assert.IsType<UnauthorizedResult>((await controller.GetRequests()).Result);
        Assert.IsType<UnauthorizedResult>((await controller.CreateRequest(new CreateMediaRequestDto { Title = "Valid" })).Result);
        Assert.IsType<UnauthorizedResult>((await controller.UpdateRequest("req1", new UpdateMediaRequestDto())).Result);
        Assert.IsType<UnauthorizedResult>(await controller.DeleteRequest("req1"));
        Assert.IsType<UnauthorizedResult>((await controller.GetFollowedArtists()).Result);
        Assert.IsType<UnauthorizedResult>((await controller.PutFollowedArtists(new FollowedArtistsDto())).Result);
        Assert.IsType<UnauthorizedResult>(controller.GetMixCatalog().Result);
        Assert.IsType<UnauthorizedResult>((await controller.GetDislikes()).Result);
        Assert.IsType<UnauthorizedResult>(await controller.AddDislike(sampleGuidStr));
        Assert.IsType<UnauthorizedResult>(await controller.RemoveDislike(sampleGuidStr));
        Assert.IsType<UnauthorizedResult>((await controller.GetSpeedDial()).Result);
        Assert.IsType<UnauthorizedResult>((await controller.GetMixHub()).Result);
        Assert.IsType<UnauthorizedResult>((await controller.GetRecommendationMix("supermix")).Result);
        Assert.IsType<UnauthorizedResult>((await controller.BuildRadio(new RadioRequestDto { SeedItemId = sampleGuid })).Result);
        Assert.IsType<UnauthorizedResult>(await controller.PostTelemetryEvents(new TelemetryBatchRequest()));
        Assert.IsType<UnauthorizedResult>((await controller.GetExclusions()).Result);
        Assert.IsType<UnauthorizedResult>(await controller.AddExclusion(sampleGuidStr, new ExclusionRequestDto()));
        Assert.IsType<UnauthorizedResult>(await controller.RemoveExclusion(sampleGuidStr));
    }

    // =========================================================================
    // 3. Claim Resolution & Cross-User Isolation
    // =========================================================================

    [Fact]
    public async Task JellyfinUserIdTakesPrecedenceOverNameIdentifierAndIsolatesUsers()
    {
        var userA = Guid.NewGuid();
        var userB = Guid.NewGuid();

        // User A authenticated via Jellyfin-UserId (even if NameIdentifier has another GUID)
        var controllerA = CreateController(PrincipalWithClaims(
            new Claim("Jellyfin-UserId", userA.ToString("D")),
            new Claim(ClaimTypes.NameIdentifier, userB.ToString("D"))));

        var createdRes = await controllerA.CreateRequest(new CreateMediaRequestDto
        {
            Title = "Discovery",
            Artist = "Daft Punk",
            Kind = "music"
        });
        var created = Assert.IsType<CreatedResult>(createdRes.Result);
        var dto = Assert.IsType<MediaRequestDto>(created.Value);

        // User B authenticated via ClaimTypes.NameIdentifier fallback
        var controllerB = CreateController(PrincipalForUser(userB, ClaimTypes.NameIdentifier));

        var bList = Assert.IsType<OkObjectResult>((await controllerB.GetRequests()).Result);
        Assert.Empty(Assert.IsType<List<MediaRequestDto>>(bList.Value));

        // Cross-user update and delete must return 404 NotFound
        Assert.IsType<NotFoundResult>((await controllerB.UpdateRequest(
            dto.Id, new UpdateMediaRequestDto { Title = "Hijacked" })).Result);
        Assert.IsType<NotFoundResult>(await controllerB.DeleteRequest(dto.Id));

        // Verify User A's request remained intact
        var aList = Assert.IsType<OkObjectResult>((await controllerA.GetRequests()).Result);
        var aItems = Assert.IsType<List<MediaRequestDto>>(aList.Value);
        Assert.Equal("Discovery", Assert.Single(aItems).Title);
    }

    // =========================================================================
    // 4. Input Validation Rejections (400 BadRequest)
    // =========================================================================

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task PostPodcastSyncRejectsNonV2CursorVersion(int? cursorVersion)
    {
        var controller = CreateController(PrincipalForUser(Guid.NewGuid()));
        var result = await controller.PostPodcastSync(new PodcastSyncRequest
        {
            CursorVersion = cursorVersion,
            SinceMs = 0
        });

        var bad = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Equal(400, bad.StatusCode);
    }

    [Fact]
    public async Task CreateRequestRejectsEmptyOrOver300CharTitle()
    {
        var controller = CreateController(PrincipalForUser(Guid.NewGuid()));

        var emptyResult = await controller.CreateRequest(new CreateMediaRequestDto { Title = "" });
        Assert.IsType<BadRequestObjectResult>(emptyResult.Result);

        var whitespaceResult = await controller.CreateRequest(new CreateMediaRequestDto { Title = "   \t  " });
        Assert.IsType<BadRequestObjectResult>(whitespaceResult.Result);

        var tooLongResult = await controller.CreateRequest(new CreateMediaRequestDto { Title = new string('a', 301) });
        Assert.IsType<BadRequestObjectResult>(tooLongResult.Result);

        var boundaryResult = await controller.CreateRequest(new CreateMediaRequestDto { Title = new string('a', 300) });
        Assert.IsType<CreatedResult>(boundaryResult.Result);
    }

    [Fact]
    public async Task UpdateAdminRequestRejectsInvalidStatusAndAcceptsValidStatus()
    {
        var user = Guid.NewGuid();
        var controller = CreateController(PrincipalForUser(user));
        var created = Assert.IsType<CreatedResult>((await controller.CreateRequest(
            new CreateMediaRequestDto { Title = "Alive 2007", Artist = "Daft Punk" })).Result);
        var req = Assert.IsType<MediaRequestDto>(created.Value);

        var badStatus = await controller.UpdateAdminRequest(req.Id, new UpdateMediaRequestDto { Status = "approved" });
        Assert.IsType<BadRequestObjectResult>(badStatus.Result);

        var goodStatus = await controller.UpdateAdminRequest(req.Id, new UpdateMediaRequestDto { Status = "fulfilled" });
        var ok = Assert.IsType<OkObjectResult>(goodStatus.Result);
        Assert.Equal("fulfilled", Assert.IsType<MediaRequestDto>(ok.Value).Status);
    }

    [Fact]
    public async Task AddAndRemoveExclusionRejectInvalidGuidOrInvalidItemKind()
    {
        var controller = CreateController(PrincipalForUser(Guid.NewGuid()));
        var validId = Guid.NewGuid().ToString("N");

        Assert.IsType<BadRequestResult>(await controller.AddExclusion("not-a-guid", new ExclusionRequestDto { ItemKind = "song" }));
        Assert.IsType<BadRequestResult>(await controller.AddExclusion(Guid.Empty.ToString("D"), new ExclusionRequestDto { ItemKind = "song" }));
        Assert.IsType<BadRequestResult>(await controller.AddExclusion(Guid.Empty.ToString("N"), new ExclusionRequestDto { ItemKind = "song" }));
        Assert.IsType<BadRequestResult>(await controller.AddExclusion(validId, new ExclusionRequestDto { ItemKind = "podcast" }));

        Assert.IsType<BadRequestResult>(await controller.RemoveExclusion("not-a-guid", "song"));
        Assert.IsType<BadRequestResult>(await controller.RemoveExclusion(Guid.Empty.ToString("D"), "song"));
        Assert.IsType<BadRequestResult>(await controller.RemoveExclusion(Guid.Empty.ToString("N"), "song"));
        Assert.IsType<BadRequestResult>(await controller.RemoveExclusion(validId, "podcast"));

        var added = Assert.IsType<OkObjectResult>(await controller.AddExclusion(validId, new ExclusionRequestDto { ItemKind = "album" }));
        Assert.Equal(200, added.StatusCode);
        var removed = Assert.IsType<OkObjectResult>(await controller.RemoveExclusion(validId, "album"));
        Assert.Equal(200, removed.StatusCode);
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(-1)]
    [InlineData(1799)]
    [InlineData(3000)]
    public async Task GetDecadeMixRejectsOutOfRangeDecades(int decade)
    {
        var controller = CreateController(PrincipalForUser(Guid.NewGuid()));
        var result = await controller.GetDecadeMix(decade);
        var bad = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Equal(400, bad.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task AddAndRemoveDislikeRejectInvalidOrEmptyGuids(string itemId)
    {
        var controller = CreateController(PrincipalForUser(Guid.NewGuid()));

        var addBad = Assert.IsType<BadRequestObjectResult>(await controller.AddDislike(itemId));
        Assert.Equal(400, addBad.StatusCode);

        var removeBad = Assert.IsType<BadRequestObjectResult>(await controller.RemoveDislike(itemId));
        Assert.Equal(400, removeBad.StatusCode);
    }

    [Fact]
    public async Task AddAndRemoveDislikeAcceptValidGuid()
    {
        var userId = Guid.NewGuid();
        var controller = CreateController(PrincipalForUser(userId));
        var validId = Guid.NewGuid().ToString("D");

        Assert.IsType<NoContentResult>(await controller.AddDislike(validId));
        var afterAdd = await _store.GetDislikedTrackIdsAsync(userId);
        Assert.Single(afterAdd);

        Assert.IsType<NoContentResult>(await controller.RemoveDislike(validId));
        var afterRemove = await _store.GetDislikedTrackIdsAsync(userId);
        Assert.Empty(afterRemove);
    }

    // =========================================================================
    // 5. Feature Flag Enforcement -> HTTP 503
    // =========================================================================

    [Fact]
    public async Task DisabledFeatureFlagsReturnHttp503()
    {
        var cfg = Plugin.Instance!.Configuration;
        cfg.EnablePodcastSync = false;
        cfg.EnableSmartMixes = false;
        cfg.EnablePreferencesSync = false;
        cfg.EnableMediaRequests = false;

        var userId = Guid.NewGuid();
        var controller = CreateController(PrincipalForUser(userId));

        Assert.Equal(503, GetStatusCode((await controller.GetPodcastSync()).Result));
        Assert.Equal(503, GetStatusCode((await controller.PostPodcastSync(new PodcastSyncRequest { CursorVersion = 2 })).Result));

        Assert.Equal(503, GetStatusCode((await controller.GetPreferences()).Result));
        Assert.Equal(503, GetStatusCode((await controller.PutPreferences(new UserPreferencesDto())).Result));

        Assert.Equal(503, GetStatusCode((await controller.GetRequests()).Result));
        Assert.Equal(503, GetStatusCode((await controller.CreateRequest(new CreateMediaRequestDto { Title = "Test" })).Result));
        Assert.Equal(503, GetStatusCode((await controller.UpdateRequest("req1", new UpdateMediaRequestDto())).Result));
        Assert.Equal(503, GetStatusCode(await controller.DeleteRequest("req1")));
        Assert.Equal(503, GetStatusCode((await controller.SyncRequestsWithSheet()).Result));

        Assert.Equal(503, GetStatusCode(controller.GetMixCatalog().Result));
        Assert.Equal(503, GetStatusCode((await controller.GetChristmasMix()).Result));
        Assert.Equal(503, GetStatusCode((await controller.GetSupermix()).Result));
        Assert.Equal(503, GetStatusCode((await controller.GetForgottenFavorites()).Result));
        Assert.Equal(503, GetStatusCode((await controller.GetOnRepeat()).Result));
        Assert.Equal(503, GetStatusCode((await controller.GetRecentlyDiscovered()).Result));
        Assert.Equal(503, GetStatusCode((await controller.GetExploreMix()).Result));
        Assert.Equal(503, GetStatusCode((await controller.GetArtistMix(Guid.NewGuid())).Result));
        Assert.Equal(503, GetStatusCode((await controller.GetGenreMix("rock")).Result));
        Assert.Equal(503, GetStatusCode((await controller.GetDecadeMix(1990)).Result));
        Assert.Equal(503, GetStatusCode((await controller.GetInstantMix(Guid.NewGuid())).Result));
        Assert.Equal(503, GetStatusCode((await controller.GetSpeedDial()).Result));
        Assert.Equal(503, GetStatusCode((await controller.GetMixHub()).Result));
        Assert.Equal(503, GetStatusCode((await controller.GetRecommendationMix("supermix")).Result));
        Assert.Equal(503, GetStatusCode((await controller.BuildRadio(new RadioRequestDto { SeedItemId = Guid.NewGuid() })).Result));
    }
}
