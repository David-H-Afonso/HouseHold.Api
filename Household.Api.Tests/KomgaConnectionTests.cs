using System.Net;
using System.Net.Http.Json;
using Household.Api.Tracking;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Watchboard.Api.Data;
using Watchboard.Api.Models;
using Watchboard.Api.Services;

namespace Household.Api.Tests;

public sealed class KomgaConnectionTests
{
    [Fact]
    public async Task ServerAddressIsPersistedAndEnvironmentConfigurationTakesPrecedence()
    {
        await using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        var dbOptions = new DbContextOptionsBuilder<WatchboardDbContext>().UseSqlite(database).Options;
        var options = Options.Create(new WatchboardOptions());
        var gate = new OperationGate();
        await using (var db = new WatchboardDbContext(dbOptions))
        {
            await db.Database.EnsureCreatedAsync();
            var settings = new KomgaServerSettings(db, options, gate);
            Assert.Null((await settings.ReadAsync(default)).Origin);
            await Assert.ThrowsAsync<KomgaException>(() => settings.SaveAsync("http://komga.example", default));
            await Assert.ThrowsAsync<KomgaException>(() => settings.SaveAsync("https://komga.example/library", default));
            await settings.SaveAsync("https://komga.example/", default);
        }

        await using var reopened = new WatchboardDbContext(dbOptions);
        var stored = new KomgaServerSettings(reopened, options, gate);
        Assert.Equal(new Uri("https://komga.example/"), (await stored.ReadAsync(default)).Origin);

        var pinned = new KomgaServerSettings(reopened, Options.Create(new WatchboardOptions { KomgaOrigin = "https://pinned.example" }), gate);
        Assert.Equal(new KomgaServer(new Uri("https://pinned.example/"), true), await pinned.ReadAsync(default));
        Assert.Equal(409, (await Assert.ThrowsAsync<KomgaException>(() => pinned.SaveAsync("https://other.example", default))).StatusCode);
        Assert.Equal("https://komga.example", (await reopened.KomgaServers.SingleAsync()).Origin);
    }

    [Fact]
    public async Task AStoredKeyIsEncryptedAndNeverUsedWithAnotherServerAddress()
    {
        await using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        await using var db = new WatchboardDbContext(new DbContextOptionsBuilder<WatchboardDbContext>().UseSqlite(database).Options);
        await db.Database.EnsureCreatedAsync();
        var user = new AppUser { Id = Guid.NewGuid(), Username = "reader", NormalizedUsername = "READER", Enabled = true };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var gate = new OperationGate();
        var options = Options.Create(new WatchboardOptions());
        var settings = new KomgaServerSettings(db, options, gate);
        await settings.SaveAsync("https://komga.example", default);
        using var remote = new KomgaHandler();
        using var http = new HttpClient(remote);
        var library = new KomgaLibrary(db, new KomgaClient(new ClientFactory(http)), settings,
            new EphemeralDataProtectionProvider(), gate, TimeProvider.System, options);

        await library.ConnectAsync(user.Id, "fixture-key-for-komga", default);
        Assert.True((await library.ConnectionAsync(user.Id, default)).Connected);
        Assert.NotEqual("fixture-key-for-komga", user.KomgaProtectedKey);
        Assert.Equal(new Uri("https://komga.example/api/v1/libraries"), Assert.Single(remote.Requests));

        await settings.SaveAsync("https://other.example", default);
        Assert.False((await library.ConnectionAsync(user.Id, default)).Connected);
        Assert.Equal(409, (await Assert.ThrowsAsync<KomgaException>(() => library.SearchAsync(user.Id, "Manga", default))).StatusCode);
        Assert.Single(remote.Requests);
        Assert.NotNull(user.KomgaProtectedKey);
    }

    private sealed class ClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class KomgaHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<object>()) });
        }
    }
}
