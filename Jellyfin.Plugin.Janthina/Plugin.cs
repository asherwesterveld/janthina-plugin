using Jellyfin.Plugin.Janthina.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Janthina;

/// <summary>
/// Main plugin entry point for Jellyfin.Plugin.Janthina.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public const string PluginGuid = "7a9b4c2e-8f1d-4e5a-9b3c-6d2f1a8e4c70";

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Janthina";

    public override Guid Id => Guid.Parse(PluginGuid);

    public override string Description =>
        "Companion plugin for Janthina: per-user podcast sync, smart mixes, preferences sync, and media requests.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.configPage.html"
            }
        ];
    }
}
