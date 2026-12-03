using System.Security.Cryptography;
using Household.Api.Tracking;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Watchboard.Api.Contracts;
using Watchboard.Api.Data;
using Watchboard.Api.Models;

namespace Watchboard.Api.Services;

internal sealed class KomgaLibrary(WatchboardDbContext db, KomgaClient client, KomgaServerSettings settings, IDataProtectionProvider protection,
    OperationGate gate, TimeProvider clock, IOptions<WatchboardOptions> options)
{
    public static bool IsConnected(AppUser user, string origin) => user.KomgaProtectedKey is not null && user.KomgaOrigin == origin;

    public static IDataProtector KeyProtector(IDataProtectionProvider provider, Guid ownerId, string origin) =>
        provider.CreateProtector("Watchboard.Komga.v1", ownerId.ToString("D"), origin);

    public async Task<KomgaConnectionDto> ConnectionAsync(Guid ownerId, CancellationToken token)
    {
        var server = await settings.ReadAsync(token);
        var user = await GetUserAsync(ownerId, token);
        var origin = server.Origin?.GetLeftPart(UriPartial.Authority);
        return new(origin, origin is not null && IsConnected(user, origin), server.ManagedByEnvironment);
    }

    public async Task ConnectAsync(Guid ownerId, string? key, CancellationToken token)
    {
        var endpoint = await RequireOriginAsync(token);
        var origin = endpoint.GetLeftPart(UriPartial.Authority);
        key = key?.Trim();
        if (!KomgaClient.ValidKey(key)) throw new KomgaException("Introduce una clave API válida de Komga.", 400);
        await client.CheckKeyAsync(endpoint, key!, token);
        using var lease = await AcquireAsync(token);
        await CheckOriginAsync(endpoint, token);
        var user = await GetUserAsync(ownerId, token);
        var readings = await db.KomgaReadings.Where(series => series.OwnerId == ownerId).ToListAsync(token);
        if (user.KomgaOrigin is not null && user.KomgaOrigin != origin)
        {
            // An ID from another Komga server is not a link to this server.
            var oldWatches = await db.Manga.Where(watch => watch.OwnerId == ownerId && watch.KomgaSeriesId != null).ToListAsync(token);
            foreach (var watch in oldWatches) watch.KomgaSeriesId = null;
            db.KomgaReadings.RemoveRange(readings);
        }
        else foreach (var reading in readings)
        {
            reading.LatestLabel = null;
            reading.LatestBookTitle = null;
            reading.LastAttemptAt = null;
            reading.LastSuccessAt = null;
            reading.Error = null;
        }
        user.KomgaOrigin = origin;
        user.KomgaProtectedKey = KeyProtector(protection, ownerId, origin).Protect(key!);
        await db.SaveChangesAsync(token);
    }

    public async Task DisconnectAsync(Guid ownerId, CancellationToken token)
    {
        using var lease = await AcquireAsync(token);
        var user = await GetUserAsync(ownerId, token);
        user.KomgaProtectedKey = null;
        await db.SaveChangesAsync(token);
    }

    public async Task<KomgaSeriesDto[]> SearchAsync(Guid ownerId, string query, CancellationToken token)
    {
        var credential = await CredentialAsync(ownerId, token);
        return await client.SearchAsync(credential.Origin, query, credential.Key, token);
    }

    public async Task<bool> LinkAsync(Guid ownerId, Guid watchId, string? seriesId, CancellationToken token)
    {
        if (!KomgaClient.ValidSeriesId(seriesId)) throw new KomgaException("Selecciona una serie válida de Komga.", 400);
        var original = await FindWatchAsync(ownerId, watchId, token);
        if (original is null) return false;
        var credential = await CredentialAsync(ownerId, token);
        var attempt = clock.GetUtcNow();
        var listing = await client.ReadAsync(credential.Origin, seriesId!, credential.Key, token);

        using var lease = await AcquireAsync(token);
        await EnsureCredentialAsync(ownerId, credential, token);
        var current = await FindWatchAsync(ownerId, watchId, token);
        if (current is null) return false;
        CheckUnchanged(current, original);
        var reading = await db.KomgaReadings.SingleOrDefaultAsync(item => item.OwnerId == ownerId && item.SeriesId == seriesId, token);
        if (reading is null)
        {
            reading = new KomgaSeriesReading { OwnerId = ownerId, SeriesId = seriesId! };
            db.KomgaReadings.Add(reading);
        }
        if (reading.LastAttemptAt is null || reading.LastAttemptAt <= attempt) Apply(reading, listing, attempt, null);
        var watches = await Members(current).ToListAsync(token);
        foreach (var watch in watches) watch.KomgaSeriesId = seriesId;
        await RemoveUnsharedReadingAsync(current, watches, token, exceptId: seriesId);
        await db.SaveChangesAsync(token);
        return true;
    }

    public async Task<bool> UnlinkAsync(Guid ownerId, Guid watchId, CancellationToken token)
    {
        using var lease = await AcquireAsync(token);
        var current = await FindWatchAsync(ownerId, watchId, token);
        if (current is null) return false;
        var watches = await Members(current).ToListAsync(token);
        foreach (var watch in watches) watch.KomgaSeriesId = null;
        await RemoveUnsharedReadingAsync(current, watches, token);
        await db.SaveChangesAsync(token);
        return true;
    }

    public async Task<bool> RefreshAsync(Guid ownerId, Guid watchId, CancellationToken token)
    {
        var original = await FindWatchAsync(ownerId, watchId, token);
        if (original is null) return false;
        var seriesId = original.KomgaSeriesId ?? throw new KomgaException("Vincula primero una serie de Komga.", 409);
        var credential = await CredentialAsync(ownerId, token);
        var attempt = clock.GetUtcNow();
        KomgaListing? listing = null;
        string? error = null;
        try { listing = await client.ReadAsync(credential.Origin, seriesId, credential.Key, token); }
        catch (KomgaException exception) { error = exception.Message; }
        using var lease = await AcquireAsync(token);
        await EnsureCredentialAsync(ownerId, credential, token);
        var current = await FindWatchAsync(ownerId, watchId, token);
        if (current is null) return false;
        CheckUnchanged(current, original);
        var reading = await db.KomgaReadings.SingleAsync(item => item.OwnerId == ownerId && item.SeriesId == seriesId, token);
        if (reading.LastAttemptAt is not { } last || last <= attempt)
        {
            Apply(reading, listing, attempt, error);
            await db.SaveChangesAsync(token);
        }
        return true;
    }

    public async Task PollAsync(CancellationToken token)
    {
        var origin = (await settings.ReadAsync(token)).Origin?.GetLeftPart(UriPartial.Authority);
        if (origin is null) return;
        var due = clock.GetUtcNow().AddMinutes(-options.Value.VersionIntervalMinutes);
        var pending = await (from reading in db.KomgaReadings.AsNoTracking()
            join user in ActiveUsers() on reading.OwnerId equals user.Id
            where user.KomgaOrigin == origin && user.KomgaProtectedKey != null &&
                (reading.LastAttemptAt == null || reading.LastAttemptAt <= due) &&
                db.Manga.Any(watch => watch.OwnerId == reading.OwnerId && watch.KomgaSeriesId == reading.SeriesId)
            orderby reading.LastAttemptAt, reading.SeriesId
            select new { reading.OwnerId, reading.SeriesId }).FirstOrDefaultAsync(token);
        if (pending is null) return;
        var id = await db.Manga.AsNoTracking().Where(watch => watch.OwnerId == pending.OwnerId && watch.KomgaSeriesId == pending.SeriesId)
            .OrderBy(watch => watch.Id).Select(watch => (Guid?)watch.Id).FirstOrDefaultAsync(token);
        if (id is null) return;
        try { await RefreshAsync(pending.OwnerId, id.Value, token); }
        catch (KomgaException exception) when (exception.StatusCode is 401 or 409) { /* Connection or group changed during polling. */ }
    }

    private IQueryable<AppUser> ActiveUsers() => db.Users.Where(user => user.Enabled && user.Id != DefaultAccount.AdminId);
    private async Task<AppUser> GetUserAsync(Guid ownerId, CancellationToken token) => await ActiveUsers().SingleOrDefaultAsync(user => user.Id == ownerId, token) ??
        throw new KomgaException("La sesión ha cambiado. Vuelve a entrar.", 401);
    private Task<MangaWatch?> FindWatchAsync(Guid ownerId, Guid watchId, CancellationToken token) => db.Manga.AsNoTracking()
        .SingleOrDefaultAsync(watch => watch.OwnerId == ownerId && watch.Id == watchId, token);
    private IQueryable<MangaWatch> Members(MangaWatch watch) => db.Manga.Where(member => member.OwnerId == watch.OwnerId &&
        (watch.GroupId == null ? member.Id == watch.Id : member.GroupId == watch.GroupId));

    private async Task RemoveUnsharedReadingAsync(MangaWatch current, List<MangaWatch> members, CancellationToken token, string? exceptId = null)
    {
        if (current.KomgaSeriesId is not { } id || id == exceptId) return;
        var ids = members.Select(watch => watch.Id).ToArray();
        if (await db.Manga.AnyAsync(watch => watch.OwnerId == current.OwnerId && watch.KomgaSeriesId == id && !ids.Contains(watch.Id), token)) return;
        var unused = await db.KomgaReadings.SingleAsync(series => series.OwnerId == current.OwnerId && series.SeriesId == id, token);
        db.KomgaReadings.Remove(unused);
    }

    private static void CheckUnchanged(MangaWatch current, MangaWatch original)
    {
        if (current.GroupId != original.GroupId || current.KomgaSeriesId != original.KomgaSeriesId)
            throw new KomgaException("Cambió el vínculo de esta ficha. Recarga y vuelve a intentarlo.", 409);
    }

    private async Task<Uri> RequireOriginAsync(CancellationToken token) => (await settings.ReadAsync(token)).Origin ??
        throw new KomgaException("Configura primero la dirección de Komga en Household.", 409);

    private async Task CheckOriginAsync(Uri expected, CancellationToken token)
    {
        if ((await settings.ReadAsync(token)).Origin != expected)
            throw new KomgaException("Cambió la dirección de Komga. Recarga la configuración y vuelve a intentarlo.", 409);
    }

    private async Task<Credential> CredentialAsync(Guid ownerId, CancellationToken token)
    {
        var endpoint = await RequireOriginAsync(token);
        var origin = endpoint.GetLeftPart(UriPartial.Authority);
        var credential = await ActiveUsers().AsNoTracking().Where(user => user.Id == ownerId && user.KomgaOrigin == origin)
            .Select(user => user.KomgaProtectedKey).SingleOrDefaultAsync(token);
        if (credential is null) throw new KomgaException("Conecta Komga antes de consultar tu biblioteca.", 409);
        try { return new(KeyProtector(protection, ownerId, origin).Unprotect(credential), credential, endpoint); }
        catch (CryptographicException) { throw new KomgaException("Vuelve a guardar la clave de Komga para este equipo.", 409); }
    }

    private async Task EnsureCredentialAsync(Guid ownerId, Credential credential, CancellationToken token)
    {
        await CheckOriginAsync(credential.Origin, token);
        var origin = credential.Origin.GetLeftPart(UriPartial.Authority);
        if (!await ActiveUsers().AnyAsync(user => user.Id == ownerId && user.KomgaOrigin == origin && user.KomgaProtectedKey == credential.ProtectedKey, token))
            throw new KomgaException("Cambió la conexión con Komga. Vuelve a intentarlo.", 409);
    }

    private void Apply(KomgaSeriesReading reading, KomgaListing? listing, DateTimeOffset attempt, string? error)
    {
        reading.LastAttemptAt = attempt;
        reading.Error = error;
        if (listing is null) return;
        reading.Title = listing.SeriesTitle;
        reading.LatestLabel = listing.LatestLabel;
        reading.LatestBookTitle = listing.LatestBookTitle;
        reading.LastSuccessAt = clock.GetUtcNow();
    }

    private async Task<IDisposable> AcquireAsync(CancellationToken token) => await gate.AcquireAsync(token) ??
        throw new KomgaException("Hay otra escritura en curso. Vuelve a intentarlo en unos segundos.", 409);

    private sealed class Credential(string key, string protectedKey, Uri origin)
    {
        public string Key { get; } = key;
        public string ProtectedKey { get; } = protectedKey;
        public Uri Origin { get; } = origin;
    }
}
