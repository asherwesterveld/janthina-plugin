using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Janthina.Configuration;

/// <summary>
/// Configuration options for the Janthina companion plugin.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    public bool EnablePodcastSync { get; set; } = true;

    public bool EnableSmartMixes { get; set; } = true;

    public bool EnablePreferencesSync { get; set; } = true;

    public bool EnableMediaRequests { get; set; } = true;

    public string AudioMuseBaseUrl { get; set; } = string.Empty;

    public string AudioMuseApiToken { get; set; } = string.Empty;

    public string GoogleSheetsWebhookUrl { get; set; } = string.Empty;

    public string GoogleSheetsWebhookSecret { get; set; } = string.Empty;

    public int TombstoneRetentionDays { get; set; } = 90;

    // Sprint 6: Multi-label tag resolution & defaults
    public string[] KidsGenres { get; set; } = ["Kids", "Children's", "Lullaby", "Disney", "Family"];

    public string[] ChristmasGenres { get; set; } = ["Christmas", "Christmas Music", "Holiday", "Holiday Music", "Xmas"];

    public string[] HalloweenGenres { get; set; } = ["Halloween"];

    public string[] SoundtrackGenres { get; set; } = ["Soundtrack", "Score", "Video Game", "Musical"];

    public string[] KidsLibraryIds { get; set; } = [];

    public string[] HolidayLibraryIds { get; set; } = [];

    public int DefaultKidsSpeedDialQuota { get; set; } = 2;

    public int DefaultChristmasStartMonth { get; set; } = 11;

    public int DefaultChristmasStartDay { get; set; } = 25;

    public int DefaultChristmasEndMonth { get; set; } = 12;

    public int DefaultChristmasEndDay { get; set; } = 26;
}
