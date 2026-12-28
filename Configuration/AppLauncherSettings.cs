namespace Household.Api.Configuration;

public class AppLauncherSettings
{
    public const string SectionName = "AppLauncherSettings";

    public string ConfigPath { get; set; } = "/data/app-launcher.json";

    /// <summary>Domain whose subdomains host the known apps, such as example.com.</summary>
    public string? CatalogDomain { get; set; }

    /// <summary>Address of the server for apps opened by port.</summary>
    public string? CatalogHost { get; set; }
}
