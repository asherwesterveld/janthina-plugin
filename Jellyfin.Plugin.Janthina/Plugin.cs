using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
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
        EnsureThumbImage();
    }

    private static void EnsureThumbImage()
    {
        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            var pluginDir = Path.GetDirectoryName(assembly.Location);
            if (string.IsNullOrEmpty(pluginDir))
            {
                return;
            }

            var thumbPath = Path.Combine(pluginDir, "thumb.png");
            using var stream = assembly.GetManifestResourceStream("Jellyfin.Plugin.Janthina.thumb.png");
            if (stream is not null)
            {
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                var embeddedBytes = ms.ToArray();
                if (!File.Exists(thumbPath) || !File.ReadAllBytes(thumbPath).AsSpan().SequenceEqual(embeddedBytes))
                {
                    File.WriteAllBytes(thumbPath, embeddedBytes);
                }
            }

            var metaPath = Path.Combine(pluginDir, "meta.json");
            if (File.Exists(metaPath))
            {
                var node = JsonNode.Parse(File.ReadAllText(metaPath)) as JsonObject;
                if (node is not null && node["imagePath"] is null)
                {
                    node["imagePath"] = "thumb.png";
                    File.WriteAllText(
                        metaPath,
                        node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                }
            }
        }
        catch
        {
            // Never fail plugin loading if writing thumb.png or meta.json is restricted.
        }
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
