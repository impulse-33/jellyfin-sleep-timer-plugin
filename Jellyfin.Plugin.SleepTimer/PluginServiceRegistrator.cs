using Jellyfin.Plugin.SleepTimer.Middleware;
using Jellyfin.Plugin.SleepTimer.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Jellyfin.Plugin.SleepTimer;

/// <summary>
/// Registers the Sleep Timer API controller and middleware with the
/// Jellyfin DI container.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        // Transient, matching what Jellyfin's AddControllersAsServices already does
        // (TryAddTransient). A singleton here would win over that and serve every
        // request from one instance, which becomes a captive-dependency bug the first
        // time a scoped service is injected.
        serviceCollection.AddTransient<SleepTimerService>();

        // The manager is created with the plugin instance and lives as long as the server.
        // The factory runs on first request. A plugin whose constructor failed never sets
        // Instance; say so in the exception instead of a bare null reference.
        serviceCollection.TryAddSingleton(_ => Plugin.Instance?.TimerManager
            ?? throw new InvalidOperationException("Sleep Timer plugin is not loaded; check the plugin load errors in the server log."));

        // Register middleware via IStartupFilter so it runs in the pipeline
        serviceCollection.AddTransient<IStartupFilter, SleepTimerStartupFilter>();
    }
}

/// <summary>
/// Inserts the Sleep Timer middleware at the start of the pipeline so it
/// can intercept HTML responses before they reach the client.
/// </summary>
public class SleepTimerStartupFilter : IStartupFilter
{
    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            // Add our middleware before the rest of the pipeline
            app.UseMiddleware<SleepTimerMiddleware>();
            next(app);
        };
    }
}