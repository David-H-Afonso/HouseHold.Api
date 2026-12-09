using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Watchboard.Api.Contracts;
using Watchboard.Api.Models;

namespace Watchboard.Api.Services;

public sealed class PhoneBoxPublisherOptions
{
    public bool Enabled { get; set; }
    public Guid OwnerId { get; set; }
    public string? WebhookUrl { get; set; }
    public string? WebhookToken { get; set; }
    public string? CertificateSha256 { get; set; }
    public int TtlSeconds { get; set; } = 1800;
}

/// <summary>
/// Publishes read-only tracking snapshots to PhoneBox's existing LAN webhook. Disabled unless all credentials and
/// the pinned PhoneBox certificate are configured. This worker never initiates a Household source refresh.
/// </summary>
public sealed class PhoneBoxSnapshotPublisher(
    IOptions<PhoneBoxPublisherOptions> options,
    IHttpClientFactory clients,
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<PhoneBoxSnapshotPublisher> logger) : BackgroundService
{
    private sealed record PhoneBoxSale(Guid WatchId, string Name, int Price, string Store, int Discount,
        int? SteamPrice, int? Original, int? Target, bool TargetReached);

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(10);
    private const int MaxPayloadBytes = 60 * 1024;
    private string? _lastPayloadHash;
    private DateTimeOffset? _lastPublishedAt;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var config = options.Value;
        if (!config.Enabled) return;

        await Task.Delay(TimeSpan.FromSeconds(10), clock, stoppingToken);
        using var timer = new PeriodicTimer(PollInterval, clock);
        do
        {
            try { await PublishIfChangedAsync(config, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                // Do not log request headers, payloads, response bodies, or configuration (which contains the webhook key).
                logger.LogWarning("PhoneBox snapshot delivery failed ({FailureType}); it will retry on the next tick",
                    exception.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task PublishIfChangedAsync(PhoneBoxPublisherOptions config, CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var dashboard = await scope.ServiceProvider.GetRequiredService<DashboardReader>()
            .ReadAsync(config.OwnerId, token, includeHistory: false);
        var snapshot = BuildSnapshot(dashboard);
        var payload = JsonSerializer.SerializeToUtf8Bytes(snapshot, WebJson);
        if (payload.Length > MaxPayloadBytes)
            throw new InvalidOperationException("PhoneBox snapshot exceeds the webhook payload limit");

        var hash = Convert.ToHexString(SHA256.HashData(payload));
        var now = clock.GetUtcNow();
        if (hash == _lastPayloadHash && _lastPublishedAt is { } sentAt && now - sentAt < HeartbeatInterval) return;

        var target = new UriBuilder(config.WebhookUrl!)
        {
            Query = $"ttl={config.TtlSeconds}",
        }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Post, target)
        {
            Content = new ByteArrayContent(payload),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.WebhookToken);

        using var response = await clients.CreateClient("PhoneBoxWebhook").SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"PhoneBox returned HTTP {(int)response.StatusCode}");

        _lastPayloadHash = hash;
        _lastPublishedAt = now;
        using var delivered = JsonDocument.Parse(payload);
        logger.LogInformation("Published Household tracking snapshot to PhoneBox ({Sales} offers, {Updates} updates, {Manga} manga)",
            delivered.RootElement.GetProperty("sales").GetArrayLength(),
            delivered.RootElement.GetProperty("updates").GetArrayLength(),
            delivered.RootElement.GetProperty("manga").GetArrayLength());
    }

    internal static object BuildSnapshot(DashboardDto dashboard)
    {
        var checkedAt = dashboard.Games.Select(item => item.LastSuccessAt)
            .Concat(dashboard.Software.Select(item => item.LastSuccessAt))
            .Concat((dashboard.Manga ?? []).Select(item => item.LastSuccessAt))
            .Where(item => item.HasValue)
            .Select(item => item!.Value.ToUnixTimeMilliseconds())
            .DefaultIfEmpty(0)
            .Max();

        var sales = dashboard.Games
            .Where(game => !game.Stale && game.Error is null && game.Current is not null)
            .GroupBy(game => game.SteamAppId ?? game.Name.Trim().ToLowerInvariant())
            .Select(group =>
            {
                var offers = group.Select(game => (game, price: game.Current!)).ToArray();
                var eligible = offers.Select(item =>
                {
                    var steam = item.game.Provider == "steam";
                    var discount = item.price.DiscountPercent ?? 0;
                    var onSale = steam && discount > 0 && item.price.OriginalPriceCents is { } original && original > item.price.PriceCents;
                    var targetReached = item.game.TargetCents is { } target && item.price.PriceCents <= target;
                    return new PhoneBoxSale(item.game.Id, item.game.Name, item.price.PriceCents,
                        steam ? "Steam" : item.price.Merchant, onSale ? discount : 0,
                        onSale ? item.price.PriceCents : null, onSale ? item.price.OriginalPriceCents : null,
                        item.game.TargetCents, targetReached);
                }).ToArray();
                if (!eligible.Any(item => item.Discount > 0 || item.TargetReached)) return null;

                var best = eligible.MinBy(item => item.Price)!;
                var steamSale = eligible.FirstOrDefault(item => item.Discount > 0);
                var detail = eligible.FirstOrDefault(item => item.TargetReached) ?? steamSale ?? best;
                return new PhoneBoxSale(detail.WatchId, group.First().Name, best.Price, best.Store,
                    steamSale?.Discount ?? 0, steamSale?.SteamPrice, steamSale?.Original,
                    eligible.FirstOrDefault(item => item.Target is not null)?.Target,
                    eligible.Any(item => item.TargetReached));
            })
            .OfType<PhoneBoxSale>()
            .OrderByDescending(item => item.TargetReached)
            .ThenByDescending(item => item.Discount)
            .ThenBy(item => item.Price)
            .Select(item => new
            {
                watchId = item.WatchId,
                name = item.Name,
                price = item.Price,
                store = item.Store,
                discount = item.Discount,
                steamPrice = item.SteamPrice,
                original = item.Original,
                target = item.Target,
                targetReached = item.TargetReached,
            })
            .ToArray();

        var updates = dashboard.Software
            .Where(item => item.Error is null && item.DetectionError is null && item.Comparison == "update" &&
                !string.IsNullOrWhiteSpace(item.InstalledVersion) && !string.IsNullOrWhiteSpace(item.LatestVersion))
            .OrderByDescending(item => item.ReleasePublishedAt)
            .Select(item => new
            {
                id = item.Id,
                name = item.Name,
                from = item.InstalledVersion,
                to = item.LatestVersion,
                where = item.LocationName,
                publishedAt = item.ReleasePublishedAt?.ToUnixTimeMilliseconds(),
            }).ToArray();

        var manga = (dashboard.Manga ?? [])
            .Where(item => item.HasNewChapter)
            .OrderByDescending(item => item.LatestChapter?.PublishedAt ?? item.LastSuccessAt)
            .Select(item => new
            {
                id = item.Id,
                title = item.Title,
                chapter = item.LatestChapter?.Label,
                publishedAt = item.LatestChapter?.PublishedAt?.ToUnixTimeMilliseconds(),
            }).ToArray();

        return new
        {
            refreshedAt = checkedAt,
            checkedAt,
            sales,
            updates,
            manga,
        };
    }

    internal static bool IsValidOptions(PhoneBoxPublisherOptions value)
    {
        if (!value.Enabled) return true;

        if (value.OwnerId == Guid.Empty || value.OwnerId == DefaultAccount.AdminId ||
            value.TtlSeconds is < 60 or > 3600 || string.IsNullOrWhiteSpace(value.WebhookToken) || value.WebhookToken.Length < 32 ||
            !Uri.TryCreate(value.WebhookUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath != "/api/push/household-panel" || uri.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            !IPAddress.TryParse(uri.Host, out var address) || !IsPrivateLanAddress(address))
            return false;

        return IsSha256Pin(value.CertificateSha256);
    }

    internal static HttpClientHandler CreatePinnedHandler(string? certificateSha256)
    {
        var expected = ParseSha256Pin(certificateSha256);
        return new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) => IsPinnedCertificate(certificate, expected),
        };
    }

    internal static bool IsPinnedCertificate(X509Certificate2? certificate, byte[] expected)
    {
        if (certificate is null) return false;
        var now = DateTime.UtcNow;
        if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime()) return false;
        var actual = SHA256.HashData(certificate.RawData);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static bool IsSha256Pin(string? value) => ParseSha256Pin(value).Length == 32;

    private static byte[] ParseSha256Pin(string? value)
    {
        if (value is null || value.Length != 64 || !value.All(Uri.IsHexDigit)) return [];
        try { return Convert.FromHexString(value); }
        catch (FormatException) { return []; }
    }

    private static bool IsPrivateLanAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            return bytes[0] == 10 || bytes[0] == 192 && bytes[1] == 168 ||
                bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
                bytes[0] == 100 && bytes[1] is >= 64 and <= 127;

        return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 &&
            (bytes[0] & 0xFE) == 0xFC;
    }
}
