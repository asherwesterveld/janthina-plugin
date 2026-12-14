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
}
