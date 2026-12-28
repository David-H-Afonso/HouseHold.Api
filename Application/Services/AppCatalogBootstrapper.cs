using System.Text.Json;
using Household.Api.Application.Interfaces;
using Household.Api.Configuration;
using Household.Api.Data;
using Household.Api.Infrastructure.AppLauncher;
using Household.Api.Infrastructure.Integrations.CasaOs;
using Household.Api.Models.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Household.Api.Application.Services;

public sealed class AppCatalogBootstrapper(
    AppDbContext db,
    IAppLauncherConfigLoader loader,
    IOptions<AppLauncherSettings> options,
    ILogger<AppCatalogBootstrapper> logger)
{
    /// <summary>Known apps. {domain} and {host} come from the installation; without them only configured apps are added.</summary>
    private static readonly CatalogSeed[] Catalog =
    [
        App("household", "Household", "Core", "Central home dashboard", "https://household.{domain}", true,
            "household", ["household-api", "household-front"], "http://household-api:8080/health"),
        App("doit", "DoIt", "Productivity", "Task planning and routines", "https://doit.{domain}", true,
            "doit", ["doit-api", "doit-web"], "http://doit-api:8080/api/health"),
        App("gamesdatabase", "Games Database", "Games", "Personal game collection", "https://gamesdatabase.{domain}", true,
            "gamesdatabase", ["gamesdatabase-api", "gamesdatabase-web"], "http://gamesdatabase-api:8080/health"),
        App("jellywatch", "Jellywatch", "Media", "Watch tracking and ratings", "https://jellywatch.{domain}", true,
            "jellywatch", ["jellywatch-api", "jellywatch-web"], "http://jellywatch-api:8080/health"),
        App("beastvault", "Beast Vault", "Collections", "Pokemon collection manager", "https://beastvault.{domain}", true,
            "beastvault", ["beastvault-api", "beastvault-web"], "http://beastvault-api:8080/health"),
        App("warcraftarchive", "Warcraft Archive", "Collections", "World of Warcraft progress tracker", "https://warcraftarchive.{domain}", true,
            "warcraftarchive", ["warcraftarchive-api", "warcraftarchive-front"], "http://warcraftarchive-api:8080/health"),
        App("portafolio", "Portafolio", "Development", "Personal portfolio", "https://portafolio.{domain}", true,
            "portafolio", ["portafolio"]),
        Link("casaos", "CasaOS", "System", "CasaOS server dashboard", "http://{host}", true),
        App("jellyfin", "Jellyfin", "Media", "Media server", "https://jellyfin.{domain}", true,
            "jellyfin", ["jellyfin"], "http://jellyfin:8096/System/Ping"),
        App("seerr", "Seerr", "Media", "Movie and series requests", "https://seerr.{domain}", true,
            "big-bear-seerr", ["seerr"], "/api/v1/status"),
        App("qbittorrent", "qBittorrent", "Downloads", "Torrent download client", "https://qbittorrent.{domain}", false,
            "qbittorrent", ["qbittorrent"]),
        App("sonarr", "Sonarr", "Media", "Series automation", "https://sonarr.{domain}", false,
            "sonarr", ["sonarr"]),
        App("radarr", "Radarr", "Media", "Movie automation", "https://radarr.{domain}", false,
            "radarr", ["radarr"]),
        Monitor("immich", "Immich", "Photos", "Photo and video library", "https://immich.{domain}", false,
            "big-bear-immich", ["immich_server", "immich_machine_learning", "immich_postgres", "immich_redis"]),
        App("komga", "Komga", "Reading", "Comics and manga server", "https://komga.{domain}", false,
            "komga", ["komga"]),
        App("wg-easy", "WireGuard Easy", "Network", "WireGuard VPN management", "https://wireguard.{domain}", false,
            "wg-easy", ["wg-easy"]),
        App("audiobookshelf", "Audiobookshelf", "Media", "Audiobook and podcast library", "https://audiobookshelf.{domain}", false,
            "big-bear-audiobookshelf", ["audiobookshelf"]),
        App("syncthing", "Syncthing", "System", "Continuous file synchronization", "https://syncthing.{domain}", false,
            "syncthing", ["syncthing"]),
        App("bazarr", "Bazarr", "Media", "Subtitle automation", "https://bazarr.{domain}", false,
            "bazarr", ["bazarr"]),
        App("jackett", "Jackett", "Media", "Indexer proxy", "http://{host}:9117", false,
            "jackett", ["jackett"]),
        App("prowlarr", "Prowlarr", "Media", "Indexer management", "https://prowlarr.{domain}", false,
            "prowlarr", ["prowlarr"]),
        App("flaresolverr", "FlareSolverr", "Network", "Proxy challenge solver", "http://{host}:8191", false,
            "flaresolverr", ["flaresolverr"]),
        App("homeassistant", "Home Assistant", "Home", "Home automation", "https://homeassistant.{domain}", true,
            "big-bear-home-assistant", ["home-assistant"]),
        App("obsidian", "Obsidian", "Knowledge", "Obsidian vault workspace", "https://obsidian.{domain}", true,
            "obsidian", ["obsidian"]),
    ];

    /// <summary>Apps removed from the server: hidden from the launcher and no longer probed.</summary>
    private static readonly string[] RetiredIds = ["cloudflared"];

    public async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        var existingItems = await db.AppLauncherItems.ToListAsync(cancellationToken);
        var existingById = new Dictionary<string, AppLauncherItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in existingItems.GroupBy(item => item.AppId, StringComparer.OrdinalIgnoreCase))
        {
            var canonical = group.FirstOrDefault(item => item.AppId == item.AppId.ToLowerInvariant())
                ?? group.OrderBy(item => item.CreatedAt).First();
            existingById[canonical.AppId] = canonical;
            foreach (var duplicate in group.Where(item => item.Id != canonical.Id))
                duplicate.Enabled = false;
            if (group.Count() > 1)
                logger.LogWarning("Disabled duplicate app catalog IDs matching {AppId}.", canonical.AppId);
        }
        var imported = await loader.LoadAsync(cancellationToken);
        var importedById = imported
            .GroupBy(item => item.Id.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        var newlyCreatedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var seed in Catalog)
        {
            importedById.TryGetValue(seed.Id, out var configured);
            var seedUrl = ResolveAddress(seed.OpenUrl);
            if (!existingById.TryGetValue(seed.Id, out var item))
            {
                var openUrl = seedUrl ?? AppCatalogService.NormalizeBrowserUrl(configured?.OpenUrl, false);
                if (openUrl is null && configured is null) continue;
                item = new AppLauncherItem
                {
                    AppId = seed.Id,
                    Name = seed.Name,
                    Category = seed.Category,
                    Description = seed.Description,
                    IconUrl = seed.Id == "household" ? "/household-mark.svg" : null,
                    InternalUrl = NormalizeConfiguredUrl(configured?.InternalUrl),
                    OpenUrl = openUrl,
                    ExternalUrl = openUrl,
                    Favorite = seed.Favorite,
                    Enabled = true,
                    AdminActionsEnabled = seed.CanUpdate,
                };
                db.AppLauncherItems.Add(item);
                existingById[seed.Id] = item;
                newlyCreatedIds.Add(seed.Id);
            }
            else if (IsPlaceholderUrl(item.OpenUrl) && seedUrl is not null)
            {
                item.OpenUrl = seedUrl;
                item.ExternalUrl = seedUrl;
            }

            if (configured is not null)
                item.InternalUrl = NormalizeConfiguredUrl(configured.InternalUrl);
        }

        foreach (var source in imported)
        {
            var id = NormalizeId(source.Id);
            if (id == "jellyseerr") continue;
            if (id is null) continue;
            if (existingById.TryGetValue(id, out var existing))
            {
                if (newlyCreatedIds.Contains(id))
                {
                    existing.Name = source.Name.Trim();
                    existing.Category = string.IsNullOrWhiteSpace(source.Category) ? existing.Category : source.Category.Trim();
                    existing.Description = TrimToNull(source.Description) ?? existing.Description;
                    existing.IconUrl = AppCatalogService.NormalizeBrowserUrl(source.IconUrl, true) ?? existing.IconUrl;
                    existing.Favorite = source.Favorite;
                }
                continue;
            }
            var item = new AppLauncherItem
            {
                AppId = id,
                Name = source.Name.Trim(),
                Category = string.IsNullOrWhiteSpace(source.Category) ? "Other" : source.Category.Trim(),
                Description = TrimToNull(source.Description),
                IconUrl = AppCatalogService.NormalizeBrowserUrl(source.IconUrl, true),
                InternalUrl = NormalizeConfiguredUrl(source.InternalUrl),
                OpenUrl = AppCatalogService.NormalizeBrowserUrl(source.OpenUrl, false),
                ExternalUrl = AppCatalogService.NormalizeBrowserUrl(source.OpenUrl, false),
                Favorite = source.Favorite,
                Enabled = true,
            };
            db.AppLauncherItems.Add(item);
            existingById[id] = item;
        }

        var policies = await db.AllowedComposeApps.ToListAsync(cancellationToken);
        var policiesById = new Dictionary<string, AllowedComposeApp>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in policies.GroupBy(item => item.AppId, StringComparer.OrdinalIgnoreCase))
        {
            var canonical = group.FirstOrDefault(item => item.AppId == item.AppId.ToLowerInvariant())
                ?? group.OrderBy(item => item.CreatedAt).First();
            policiesById[canonical.AppId] = canonical;
            db.AllowedComposeApps.RemoveRange(group.Where(item => item.Id != canonical.Id));
        }
        foreach (var seed in Catalog.Where(item => item.MonitoringEnabled))
        {
            if (!existingById.TryGetValue(seed.Id, out var app)) continue;
            importedById.TryGetValue(seed.Id, out var configured);
            var healthCheckUrl = configured is null
                ? ResolveHealthCheck(seed.HealthCheckUrl, app.OpenUrl ?? ResolveAddress(seed.OpenUrl))
                : NormalizeConfiguredUrl(configured.HealthCheckUrl);
            if (policiesById.TryGetValue(seed.Id, out var existingPolicy))
            {
                existingPolicy.DisplayName = seed.Name;
                existingPolicy.ComposePath = seed.ProjectName!;
                existingPolicy.ProjectName = seed.ProjectName;
                existingPolicy.ContainerNamesJson = JsonSerializer.Serialize(seed.ContainerNames);
                existingPolicy.HealthCheckUrl = healthCheckUrl;
                existingPolicy.HealthCheckTimeoutSeconds = 5;
                existingPolicy.AllowedActionsJson = JsonSerializer.Serialize(
                    seed.CanUpdate ? new[] { "monitor", "update" } : new[] { "monitor" });
                existingPolicy.AdminActionsEnabled = seed.CanUpdate;
                continue;
            }
            var policy = new AllowedComposeApp
            {
                AppId = seed.Id,
                DisplayName = seed.Name,
                ComposePath = seed.ProjectName!,
                ProjectName = seed.ProjectName,
                ContainerNamesJson = JsonSerializer.Serialize(seed.ContainerNames),
                AllowedActionsJson = JsonSerializer.Serialize(seed.CanUpdate ? new[] { "monitor", "update" } : new[] { "monitor" }),
                HealthCheckUrl = healthCheckUrl,
                HealthCheckTimeoutSeconds = 5,
                AdminActionsEnabled = seed.CanUpdate,
            };
            db.AllowedComposeApps.Add(policy);
            policiesById[seed.Id] = policy;
        }

        foreach (var id in RetiredIds)
        {
            if (importedById.ContainsKey(id)) continue;
            if (existingById.TryGetValue(id, out var retired)) retired.Enabled = false;
            if (policiesById.TryGetValue(id, out var policy)) db.AllowedComposeApps.Remove(policy);
        }

        await MigrateLegacyFavoriteIdsAsync(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("App catalog bootstrap completed with {CatalogCount} canonical entries.", Catalog.Length);
    }

    private async Task MigrateLegacyFavoriteIdsAsync(CancellationToken cancellationToken)
    {
        var legacy = await db.UserAppFavorites
            .Where(item => item.AppId == "jellyseerr")
            .ToListAsync(cancellationToken);
        foreach (var favorite in legacy)
        {
            var current = await db.UserAppFavorites.SingleOrDefaultAsync(
                item => item.UserId == favorite.UserId && item.AppId == "seerr",
                cancellationToken);
            if (current is null)
                favorite.AppId = "seerr";
            else
                db.UserAppFavorites.Remove(favorite);
        }
    }

    private static CatalogSeed App(
        string id,
        string name,
        string category,
        string description,
        string? openUrl,
        bool favorite,
        string projectName,
        string[] containers,
        string? healthCheckUrl = null) =>
        new(id, name, category, description, openUrl, favorite, true, true, projectName, containers, healthCheckUrl);

    private static CatalogSeed Monitor(
        string id,
        string name,
        string category,
        string description,
        string? openUrl,
        bool favorite,
        string projectName,
        string[] containers) =>
        new(id, name, category, description, openUrl, favorite, true, false, projectName, containers, null);

    private static CatalogSeed Link(
        string id,
        string name,
        string category,
        string description,
        string? openUrl,
        bool favorite) =>
        new(id, name, category, description, openUrl, favorite, false, false, null, [], null);

    private string? ResolveAddress(string? template)
    {
        var domain = TrimToNull(options.Value.CatalogDomain);
        var host = TrimToNull(options.Value.CatalogHost);
        if (template is null || domain is null && template.Contains("{domain}") || host is null && template.Contains("{host}"))
            return null;
        return AppCatalogService.NormalizeBrowserUrl(template.Replace("{domain}", domain).Replace("{host}", host), false)?.TrimEnd('/');
    }

    /// <summary>A path, or nothing, is checked at the address the app is opened with.</summary>
    private static string? ResolveHealthCheck(string? seed, string? openUrl) =>
        seed is null || seed.StartsWith('/') ? openUrl is null ? null : openUrl.TrimEnd('/') + seed : seed;

    private static bool IsPlaceholderUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        return uri.Host.Equals("example.local", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".example.local", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".example", StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeId(string? value)
    {
        var id = value?.Trim().ToLowerInvariant();
        return id is { Length: > 0 and <= 120 }
            && id.All(character => char.IsLetterOrDigit(character) || character is '-' or '_')
                ? id
                : null;
    }

    private static string? TrimToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeConfiguredUrl(string? value) =>
        AppCatalogService.NormalizeBrowserUrl(value, false)?.TrimEnd('/');

    private sealed record CatalogSeed(
        string Id,
        string Name,
        string Category,
        string Description,
        string? OpenUrl,
        bool Favorite,
        bool MonitoringEnabled,
        bool CanUpdate,
        string? ProjectName,
        string[] ContainerNames,
        string? HealthCheckUrl);
}
