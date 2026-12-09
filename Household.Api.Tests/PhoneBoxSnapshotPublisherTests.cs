using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Watchboard.Api.Contracts;
using Watchboard.Api.Models;
using Watchboard.Api.Services;

namespace Household.Api.Tests;

public sealed class PhoneBoxSnapshotPublisherTests
{
    [Fact]
    public void DisabledPublisherNeedsNoNetworkConfiguration()
    {
        Assert.True(PhoneBoxSnapshotPublisher.IsValidOptions(new PhoneBoxPublisherOptions()));
    }

    [Fact]
    public void EnabledPublisherRequiresPrivateHttpsPinnedWebhookAndSeparateKey()
    {
        var valid = ValidOptions();
        Assert.True(PhoneBoxSnapshotPublisher.IsValidOptions(valid));

        var publicAddress = ValidOptions();
        publicAddress.WebhookUrl = "https://203.0.113.10:8766/api/push/household-panel";
        Assert.False(PhoneBoxSnapshotPublisher.IsValidOptions(publicAddress));

        var unpinned = ValidOptions();
        unpinned.CertificateSha256 = "";
        Assert.False(PhoneBoxSnapshotPublisher.IsValidOptions(unpinned));

        var shortKey = ValidOptions();
        shortKey.WebhookToken = "short";
        Assert.False(PhoneBoxSnapshotPublisher.IsValidOptions(shortKey));

        var wrongPath = ValidOptions();
        wrongPath.WebhookUrl = "https://192.168.0.44:8766/api/notify";
        Assert.False(PhoneBoxSnapshotPublisher.IsValidOptions(wrongPath));
    }

    [Fact]
    public void PinnedTlsAcceptsOnlyTheExpectedValidCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=PhoneBox", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var expected = SHA256.HashData(certificate.RawData);
        var wrong = SHA256.HashData("not the PhoneBox certificate"u8);

        Assert.True(PhoneBoxSnapshotPublisher.IsPinnedCertificate(certificate, expected));
        Assert.False(PhoneBoxSnapshotPublisher.IsPinnedCertificate(certificate, wrong));
        Assert.False(PhoneBoxSnapshotPublisher.IsPinnedCertificate(null, expected));
    }

    [Fact]
    public void SnapshotContainsExactIdsAndOnlyActionableTrackingRows()
    {
        var now = DateTimeOffset.Parse("2026-12-09T10:00:00Z");
        var owner = Guid.NewGuid();
        var saleId = Guid.NewGuid();
        var updateId = Guid.NewGuid();
        var mangaId = Guid.NewGuid();
        var historyCoverage = new HistoryCoverage(now.AddDays(-1), now, null, now, "partial", false, "test");
        var success = now.AddMinutes(-3);
        var game = new GameDto(saleId, "Game", "steam", "https://store.steampowered.com/app/123/Game/", "Standard", "ES", "best",
            false, null, success, success, null, false, false,
            new PricePoint(1, success, 2500, "EUR", "Steam", "España", "Standard", "https://store.steampowered.com/app/123/Game/",
                null, 1, 5000, 50),
            2500, null, [], true, "123", [], null, "none", null, success, historyCoverage, 2500, success);
        var software = new SoftwareDto(updateId, "Runtime", "pc", "github", "owner/repo", "https://github.com/owner/repo/releases",
            null, "1.0", "PC", "manual", success, null, "2.0", null, "update", success, success, null, false, true, success);
        var manga = new MangaWatchDto(mangaId, "weebcentral", "123", "Series", "https://example.test/series", null,
            new MangaChapter("chapter-1", "Chapter 1", "https://example.test/chapter-1", success), true, success, success, null);
        var dashboard = new DashboardDto(now, "household", "Linux", true, 1440, 360,
            [software], [game], new UserDto(owner, "owner", "Owner", false, true), new WidgetPreferences(), [], true, [manga]);

        var json = JsonSerializer.SerializeToElement(PhoneBoxSnapshotPublisher.BuildSnapshot(dashboard),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal(success.ToUnixTimeMilliseconds(), json.GetProperty("checkedAt").GetInt64());
        Assert.Equal(saleId.ToString(), json.GetProperty("sales")[0].GetProperty("watchId").GetString());
        Assert.Equal(updateId.ToString(), json.GetProperty("updates")[0].GetProperty("id").GetString());
        Assert.Equal(mangaId.ToString(), json.GetProperty("manga")[0].GetProperty("id").GetString());
    }

    private static PhoneBoxPublisherOptions ValidOptions() => new()
    {
        Enabled = true,
        OwnerId = Guid.NewGuid(),
        WebhookUrl = "https://192.168.0.44:8766/api/push/household-panel",
        WebhookToken = new string('w', 48),
        CertificateSha256 = new string('a', 64),
        TtlSeconds = 1800,
    };
}
