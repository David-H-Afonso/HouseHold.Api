using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Watchboard.Api.Contracts;
using Watchboard.Api.Data;
using Watchboard.Api.Models;

namespace Watchboard.Api.Services;

internal sealed class MangaOperationException(string message, int statusCode) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

internal sealed class MangaWatches(WatchboardDbContext db, MangaSources sources, OperationGate gate, TimeProvider clock,
    IOptions<WatchboardOptions> options)
{
    public async Task<(MangaWatchDto Watch, bool Created)> FollowAsync(Guid ownerId, FollowManga value, CancellationToken token)
    {
        var id = MangaLinks.SourceId(value.Provider, value.SourceId);
        if (id is null) throw new MangaOperationException("Selecciona una serie válida de una fuente de manga compatible.", 400);
        var provider = value.Provider!;
        var existing = await ExistingAsync(ownerId, provider, id, token);
        if (existing is not null) return (ToDto(existing), false);
        await CheckCapacityAsync(ownerId, token);

        var attempt = clock.GetUtcNow();
        MangaSeries series;
        MangaReading reading;
        try { (series, reading) = await sources.FollowAsync(provider, id, token); }
        catch (SourceNotFoundException) { throw new MangaOperationException("La fuente ya no encuentra la serie seleccionada.", 404); }
        catch (Exception exception) when (SourceFailures.Is(exception, token))
        { throw new MangaOperationException(SourceFailures.Message(exception), 502); }

        using var lease = await AcquireAsync(token);
        if (!await Owners().AnyAsync(x => x == ownerId, token)) throw new MangaOperationException("La sesión ha cambiado. Vuelve a entrar.", 401);
        existing = await ExistingAsync(ownerId, provider, id, token);
        if (existing is not null) return (ToDto(existing), false);
        await CheckCapacityAsync(ownerId, token);
        var watch = new MangaWatch
        {
            OwnerId = ownerId, Provider = provider, SourceId = id, Title = series.Title, SourceUrl = series.Url, CoverPath = series.Cover,
            LastAttemptAt = attempt, LastSuccessAt = clock.GetUtcNow(),
            RecentChapterKeysJson = reading.RecentKeys is null ? null : JsonSerializer.Serialize(reading.RecentKeys)
        };
        if (reading.Latest is { } chapter) SetChapter(watch, chapter);
        db.Manga.Add(watch);
        await db.SaveChangesAsync(token);
        return (ToDto(watch), true);
    }

    public async Task<MangaWatchDto?> RefreshAsync(Guid ownerId, Guid id, CancellationToken token)
    {
        var original = await db.Manga.AsNoTracking().SingleOrDefaultAsync(x => x.OwnerId == ownerId && x.Id == id, token);
        return original is not null ? await RefreshAsync(original, token) : null;
    }

    public async Task<bool> LinkAsync(Guid ownerId, Guid id, IReadOnlyList<Guid>? sourceIds, CancellationToken token)
    {
        if (sourceIds is not { Count: >= 1 and <= 99 } || sourceIds.Contains(Guid.Empty) || sourceIds.Contains(id) ||
            sourceIds.Distinct().Count() != sourceIds.Count)
            throw new MangaOperationException("Selecciona una o más fuentes distintas para vincular.", 400);

        using var lease = await AcquireAsync(token);
        var ids = sourceIds.Append(id).ToArray();
        var owned = db.Manga.Where(watch => watch.OwnerId == ownerId);
        var selected = await owned.Where(watch => ids.Contains(watch.Id)).ToListAsync(token);
        if (selected.Count != ids.Length) return false;

        // Linking a source of an existing group joins its whole group. The chosen group's ID survives.
        var groups = selected.Select(watch => watch.GroupId).OfType<Guid>().Distinct().ToArray();
        var target = selected.Single(watch => watch.Id == id).GroupId ?? (groups.Length == 1 ? groups[0] : Guid.NewGuid());
        var members = await owned.Where(watch => !ids.Contains(watch.Id) && watch.GroupId.HasValue && groups.Contains(watch.GroupId.Value)).ToListAsync(token);
        var merged = selected.Concat(members).ToArray();
        var komgaIds = merged.Select(watch => watch.KomgaSeriesId).OfType<string>().Distinct().ToArray();
        if (komgaIds.Length > 1) throw new MangaOperationException("Estas fichas tienen vínculos distintos en Komga. Quita uno de esos vínculos antes de unirlas.", 409);
        foreach (var watch in merged)
        {
            watch.GroupId = target;
            watch.KomgaSeriesId = komgaIds.SingleOrDefault();
        }
        await db.SaveChangesAsync(token);
        return true;
    }

    public async Task<bool> UnlinkAsync(Guid ownerId, Guid id, CancellationToken token)
    {
        using var lease = await AcquireAsync(token);
        var watch = await db.Manga.SingleOrDefaultAsync(item => item.OwnerId == ownerId && item.Id == id, token);
        if (watch is null) return false;
        watch.GroupId = null;
        await db.SaveChangesAsync(token);
        return true;
    }

    public async Task<bool> DeleteAsync(Guid ownerId, Guid id, CancellationToken token)
    {
        using var lease = await AcquireAsync(token);
        var watch = await db.Manga.SingleOrDefaultAsync(item => item.OwnerId == ownerId && item.Id == id, token);
        if (watch is null) return false;
        db.Manga.Remove(watch);
        if (watch.KomgaSeriesId is { } seriesId && !await db.Manga.AnyAsync(item => item.OwnerId == ownerId &&
            item.Id != id && item.KomgaSeriesId == seriesId, token))
            db.KomgaReadings.Remove(await db.KomgaReadings.SingleAsync(series => series.OwnerId == ownerId && series.SeriesId == seriesId, token));
        await db.SaveChangesAsync(token);
        return true;
    }

    public async Task PollAsync(CancellationToken token)
    {
        var dueBefore = clock.GetUtcNow().AddMinutes(-options.Value.VersionIntervalMinutes);
        var owners = Owners();
        // One due series per provider per tick keeps large watchlists from holding up version/price polling.
        foreach (var provider in MangaLinks.Providers)
        {
            var original = await db.Manga.AsNoTracking().Where(x => x.Provider == provider && x.LastAttemptAt <= dueBefore && owners.Contains(x.OwnerId))
                .OrderBy(x => x.LastAttemptAt).ThenBy(x => x.Id).FirstOrDefaultAsync(token);
            if (original is null) continue;
            try { await RefreshAsync(original, token); }
            catch (MangaOperationException exception) when (exception.StatusCode == 409) { /* Another write won; retry next tick. */ }
        }
    }

    private async Task<MangaWatchDto?> RefreshAsync(MangaWatch original, CancellationToken token)
    {
        var attempt = clock.GetUtcNow();
        MangaReading? reading = null;
        string? error = null;
        try { reading = await sources.LatestAsync(original.Provider, original.SourceId, token); }
        catch (Exception exception) when (SourceFailures.Is(exception, token)) { error = SourceFailures.Message(exception); }

        using var lease = await AcquireAsync(token);
        var owners = Owners();
        var watch = await db.Manga.SingleOrDefaultAsync(x => x.Id == original.Id && x.OwnerId == original.OwnerId && owners.Contains(x.OwnerId), token);
        if (watch is null) return null;
        if (watch.LastAttemptAt != original.LastAttemptAt) return ToDto(watch);

        watch.LastAttemptAt = attempt;
        watch.Error = error;
        if (reading is not null)
        {
            watch.LastSuccessAt = clock.GetUtcNow();
            var known = watch.RecentChapterKeysJson is { } previousKeys ? JsonSerializer.Deserialize<string[]>(previousKeys) ?? [] : [];
            if (reading.RecentKeys is { } currentKeys)
                watch.RecentChapterKeysJson = JsonSerializer.Serialize(currentKeys.Concat(known).Distinct().Take(100));
            if (reading.Latest is { } chapter)
            {
                if (watch.Provider == MangaLinks.MangaUp && chapter.Key == watch.LatestChapterKey)
                    SetChapter(watch, chapter); // An already tracked part can move from advance to regular access.
                else if (!known.Contains(chapter.Key) && Advances(watch, chapter))
                {
                    SetChapter(watch, chapter);
                    watch.HasNewChapter = true;
                }
            }
        }
        await db.SaveChangesAsync(token);
        return ToDto(watch);
    }

    private static bool Advances(MangaWatch watch, MangaChapter chapter)
    {
        if (watch.LatestChapterKey is null) return true;
        if (watch.LatestChapterKey == chapter.Key) return false;
        if (watch.Provider == MangaLinks.MangaDex &&
            decimal.TryParse(watch.LatestChapterKey, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var previous) &&
            decimal.TryParse(chapter.Key, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var next)) return next > previous;

        if (watch.LatestChapterPublishedAt is not { } lastPublished) return true;
        if (watch.Provider == MangaLinks.MangaUp && chapter.PublishedAt is null) return true;
        if (chapter.PublishedAt is not { } published) return false;
        // For Comikey the feed decides the order of simultaneous releases, and recent keys prevent repeats.
        return published > lastPublished || published == lastPublished &&
            (watch.Provider is MangaLinks.Comikey or MangaLinks.MangaUp || string.CompareOrdinal(chapter.Key, watch.LatestChapterKey) > 0);
    }

    private static void SetChapter(MangaWatch watch, MangaChapter chapter)
    {
        watch.LatestChapterKey = chapter.Key;
        watch.LatestChapterLabel = chapter.Label;
        watch.LatestChapterUrl = chapter.Url;
        watch.LatestChapterPublishedAt = chapter.PublishedAt;
    }

    public static MangaWatchDto ToDto(MangaWatch watch) => new(watch.Id, watch.Provider, watch.SourceId, watch.Title, watch.SourceUrl,
        MangaLinks.CoverUrl(watch.Provider, watch.CoverPath), watch.LatestChapterKey is null ? null : new MangaChapter(watch.LatestChapterKey,
            watch.LatestChapterLabel!, watch.LatestChapterUrl, watch.LatestChapterPublishedAt), watch.HasNewChapter, watch.LastAttemptAt,
        watch.LastSuccessAt, watch.Error, watch.GroupId);

    private IQueryable<Guid> Owners() => db.Users.Where(x => x.Enabled && x.Id != DefaultAccount.AdminId).Select(x => x.Id);

    private Task<MangaWatch?> ExistingAsync(Guid ownerId, string provider, string id, CancellationToken token) =>
        db.Manga.AsNoTracking().SingleOrDefaultAsync(x => x.OwnerId == ownerId && x.Provider == provider && x.SourceId == id, token);

    private async Task CheckCapacityAsync(Guid ownerId, CancellationToken token)
    {
        if (await db.Manga.CountAsync(x => x.OwnerId == ownerId, token) >= 100)
            throw new MangaOperationException("Se admiten hasta 100 seguimientos de manga por cuenta.", 400);
    }

    private async Task<IDisposable> AcquireAsync(CancellationToken token) => await gate.AcquireAsync(token) ??
        throw new MangaOperationException("Hay otra escritura en curso. Vuelve a intentarlo en unos segundos.", 409);
}
