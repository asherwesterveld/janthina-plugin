using Jellyfin.Plugin.Janthina.Data;
using Jellyfin.Plugin.Janthina.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Janthina;

/// <summary>
/// Registers Janthina plugin services with Jellyfin's DI container.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<JanthinaStore>(sp =>
        {
            var paths = sp.GetRequiredService<IApplicationPaths>();
            var dbPath = Path.Combine(paths.DataPath, "plugins", "Janthina", "janthina.db");
            return new JanthinaStore(dbPath);
        });
        serviceCollection.AddSingleton<AudioMuseClient>();
        serviceCollection.AddSingleton<GoogleSheetsSyncClient>();
        serviceCollection.AddSingleton<RecommendationEngine>();
    }
}
