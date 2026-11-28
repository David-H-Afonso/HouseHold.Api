using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Watchboard.Api.Contracts;
using Watchboard.Api.Data;
using Watchboard.Api.Models;
using Watchboard.Api.Services;

namespace Household.Api.Tracking;

public sealed class TrackingImport(WatchboardDbContext target, TrackingProfiles profiles, OperationGate gate)
{
    public static async Task<int?> RunCommandAsync(string[] args, IServiceProvider services)
    {
        if (args.FirstOrDefault() != "import-tracking") return null;
        if (args.Length != 5 || !Guid.TryParse(args[3], out var sourceId) || !Guid.TryParse(args[4], out var ownerId))
        {
            Console.Error.WriteLine("Usage: import-tracking <source-label> <sqlite-file> <watchboard-user-id> <household-user-id>");
            return 2;
        }
        await using var scope = services.CreateAsyncScope();
        try
        {
            var result = await scope.ServiceProvider.GetRequiredService<TrackingImport>().ImportAsync(args[1], args[2], sourceId, ownerId, CancellationToken.None);
            Console.WriteLine(JsonSerializer.Serialize(result));
            return 0;
        }
        catch (InvalidOperationException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
        catch (Exception exception) when (exception is SqliteException or DbUpdateException or IOException)
        {
            Console.Error.WriteLine("Import did not complete. Check the source SQLite backup and resolve any conflicting watches or locations for the target account.");
            return 1;
        }
    }

    public async Task<IReadOnlyList<TrackingBackupAccount>> InspectBackupAsync(
        string file, string label, Guid ownerId, CancellationToken ct)
    {
        await using var copy = await OpenSnapshotAsync(file, true, ct);
        await using var source = new WatchboardDbContext(new DbContextOptionsBuilder<WatchboardDbContext>().UseSqlite(copy).Options);
        var users = await source.Users.AsNoTracking().OrderBy(user => user.DisplayName)
            .Select(user => new { user.Id, user.DisplayName, user.Username, user.KomgaOrigin }).ToListAsync(ct);
        var output = new List<TrackingBackupAccount>();
        foreach (var user in users)
        {
            var backup = await ReadWatchesAsync(source, user.Id, ct);
            if (backup.IsEmpty) continue;
            var alreadyApplied = await HasReceiptAsync(label, user.Id, ownerId, ct);
            var conflicts = alreadyApplied ? [] : await FindConflictsAsync(backup, user.KomgaOrigin, ownerId, ct);
            output.Add(new TrackingBackupAccount(user.Id, string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName,
                backup.Locations.Count, backup.Versions.Count, backup.Games.Count, backup.PriceObservations,
                backup.Manga.Count, backup.Readings.Count, alreadyApplied, conflicts));
        }
        return output;
    }

    public async Task<TrackingImportResult> ImportAsync(string label, string file, Guid sourceId, Guid ownerId, CancellationToken ct,
        bool portableBackup = false, bool copyWidgetPreferences = true)
    {
        label = label.Trim().ToLowerInvariant();
        if (label.Length is < 1 or > 100 || label.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new InvalidOperationException("Use a stable source label (letters, digits, hyphens or underscores).");
        var sourcePath = Path.GetFullPath(file);
        if (!File.Exists(sourcePath) || string.Equals(sourcePath, target.Database.GetDbConnection().DataSource, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Provide a separate Watchboard SQLite backup.");
        if (await HasReceiptAsync(label, sourceId, ownerId, ct)) return TrackingImportResult.Skipped;

        await using var copy = await OpenSnapshotAsync(sourcePath, portableBackup, ct);
        var sourceOptions = new DbContextOptionsBuilder<WatchboardDbContext>().UseSqlite(copy).Options;
        await using var source = new WatchboardDbContext(sourceOptions);

        // Only product settings are selected. Password hashes, session stamps and encrypted API keys are never transferred.
        var legacy = await source.Users.AsNoTracking().Where(user => user.Id == sourceId).Select(user => new
        {
            user.OnlyActionable, user.ShowVersions, user.ShowGames, user.ShowSales, user.ShowPriceDrops, user.ShowErrors,
            user.MaxItems, user.SoftwareLocationIdsJson, user.SoftwareUpdatesOnly, user.KomgaOrigin,
        }).SingleOrDefaultAsync(ct) ?? throw new InvalidOperationException("The Watchboard owner was not found in this backup.");
        var backup = await ReadWatchesAsync(source, sourceId, ct);
        if (portableBackup && backup.IsEmpty)
            throw new InvalidOperationException("The selected Watchboard account has no tracking data.");
        var (locations, versions, games, manga, readings) = backup;

        if (!await profiles.EnsureAsync(ownerId, ct)) throw new InvalidOperationException("The destination must be an active Household account.");
        using var lease = await gate.AcquireAsync(ct) ?? throw new TrackingImportConflictException("Seguimiento está ocupado. Espera a que termine el guardado y reintenta.");
        await using var transaction = await target.Database.BeginTransactionAsync(ct);
        if (await HasReceiptAsync(label, sourceId, ownerId, ct)) return TrackingImportResult.Skipped;
        var conflicts = await FindConflictsAsync(backup, legacy.KomgaOrigin, ownerId, ct);
        if (conflicts.Count > 0)
            throw new TrackingImportConflictException("Hay seguimientos coincidentes o vínculos incompatibles. Revisa la vista previa; no se modificaron tus seguimientos.");

        var destination = await target.Users.SingleAsync(user => user.Id == ownerId, ct);
        destination.KomgaOrigin ??= legacy.KomgaOrigin;
        if (copyWidgetPreferences && (portableBackup || locations.Count + versions.Count + games.Count > 0
            || !await target.ImportReceipts.AnyAsync(row => row.OwnerId == ownerId, ct)))
        {
            destination.SetPreferences(new WidgetPreferences(legacy.OnlyActionable, legacy.ShowVersions, legacy.ShowGames, legacy.ShowSales,
                legacy.ShowPriceDrops, legacy.ShowErrors, legacy.MaxItems,
                legacy.SoftwareLocationIdsJson is { } ids ? JsonSerializer.Deserialize<Guid[]>(ids) : null, legacy.SoftwareUpdatesOnly));
        }
        foreach (var location in locations) location.OwnerId = ownerId;
        foreach (var version in versions)
        {
            version.OwnerId = ownerId;
            // Provenance is historical. A probe used by another process or machine must not run here.
            version.LocalTool = null;
        }
        foreach (var game in games)
        {
            game.OwnerId = ownerId;
            game.Observations = game.Observations.OrderBy(item => item.Id).ToList();
            foreach (var observation in game.Observations) observation.Id = 0;
        }
        foreach (var reading in readings) reading.OwnerId = ownerId;
        foreach (var watch in manga) watch.OwnerId = ownerId;

        target.AddRange(locations);
        target.AddRange(versions);
        target.AddRange(games);
        target.AddRange(readings);
        target.AddRange(manga);
        target.ImportReceipts.Add(new TrackingImportReceipt { Source = label, LegacyOwnerId = sourceId, OwnerId = ownerId, ImportedAt = DateTime.UtcNow });
        await target.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(false, locations.Count, versions.Count, games.Count, backup.PriceObservations, manga.Count, readings.Count);
    }

    private async Task<List<TrackingBackupConflict>> FindConflictsAsync(BackupWatches backup, string? komgaOrigin, Guid owner, CancellationToken ct)
    {
        var locationIds = backup.Locations.Select(item => item.Id).ToArray();
        var versionIds = backup.Versions.Select(item => item.Id).ToArray();
        var gameIds = backup.Games.Select(item => item.Id).ToArray();
        var mangaIds = backup.Manga.Select(item => item.Id).ToArray();
        var seriesIds = backup.Readings.Select(item => item.SeriesId).ToArray();
        var locations = await target.Locations.AsNoTracking().Where(item => item.OwnerId == owner || locationIds.Contains(item.Id))
            .Select(item => new { item.Id, item.OwnerId, item.NormalizedName }).ToListAsync(ct);
        var versions = await target.Software.AsNoTracking().Where(item => versionIds.Contains(item.Id)).Select(item => item.Id).ToListAsync(ct);
        var games = await target.Games.AsNoTracking().Where(item => item.OwnerId == owner || gameIds.Contains(item.Id))
            .Select(item => new { item.Id, item.OwnerId, item.SourceUrl, item.EditionKey, item.Region, item.Payment, item.OfficialOnly }).ToListAsync(ct);
        var manga = await target.Manga.AsNoTracking().Where(item => item.OwnerId == owner || mangaIds.Contains(item.Id))
            .Select(item => new { item.Id, item.OwnerId, item.Provider, item.SourceId }).ToListAsync(ct);
        var series = await target.KomgaReadings.AsNoTracking().Where(item => item.OwnerId == owner && seriesIds.Contains(item.SeriesId))
            .Select(item => item.SeriesId).ToListAsync(ct);
        var destinationOrigin = await target.Users.AsNoTracking().Where(user => user.Id == owner).Select(user => user.KomgaOrigin).SingleOrDefaultAsync(ct);

        var conflicts = new List<TrackingBackupConflict>();
        conflicts.AddRange(backup.Locations.Where(item => locations.Any(other => item.Id == other.Id || other.OwnerId == owner && item.NormalizedName == other.NormalizedName))
            .Select(item => new TrackingBackupConflict("locations", item.Name)));
        var usedVersions = versions.ToHashSet();
        conflicts.AddRange(backup.Versions.Where(item => usedVersions.Contains(item.Id)).Select(item => new TrackingBackupConflict("versions", item.Name)));
        var targetGameKeys = games.Where(item => item.OwnerId == owner).Select(item => (item.SourceUrl, item.EditionKey, item.Region, item.Payment, item.OfficialOnly)).ToHashSet();
        var usedGames = games.Select(item => item.Id).ToHashSet();
        conflicts.AddRange(backup.Games.Where(item => usedGames.Contains(item.Id) || targetGameKeys.Contains((item.SourceUrl, item.EditionKey, item.Region, item.Payment, item.OfficialOnly)))
            .Select(item => new TrackingBackupConflict("prices", $"{item.Name} · {(item.Provider == "steam" ? "Steam" : "AllKeyShop")}")));
        conflicts.AddRange(backup.Manga.Where(item => manga.Any(other => item.Id == other.Id || other.OwnerId == owner && item.Provider == other.Provider && item.SourceId == other.SourceId))
            .Select(item => new TrackingBackupConflict("manga", item.Title)));
        if (series.Count > 0 || destinationOrigin is not null && komgaOrigin is not null && destinationOrigin != komgaOrigin)
            conflicts.Add(new TrackingBackupConflict("komga", "Komga"));
        return conflicts;
    }

    private static async Task<BackupWatches> ReadWatchesAsync(WatchboardDbContext source, Guid owner, CancellationToken ct) => new(
        await source.Locations.AsNoTracking().Where(item => item.OwnerId == owner).ToListAsync(ct),
        await source.Software.AsNoTracking().Where(item => item.OwnerId == owner).ToListAsync(ct),
        await source.Games.AsNoTracking().Where(item => item.OwnerId == owner).Include(item => item.Observations).ToListAsync(ct),
        await source.Manga.AsNoTracking().Where(item => item.OwnerId == owner).ToListAsync(ct),
        await source.KomgaReadings.AsNoTracking().Where(item => item.OwnerId == owner).ToListAsync(ct));

    private sealed record BackupWatches(List<Location> Locations, List<SoftwareWatch> Versions, List<GameWatch> Games,
        List<MangaWatch> Manga, List<KomgaSeriesReading> Readings)
    {
        public bool IsEmpty => Locations.Count + Versions.Count + Games.Count + Manga.Count + Readings.Count == 0;
        public int PriceObservations => Games.Sum(game => game.Observations.Count);
    }

    private Task<bool> HasReceiptAsync(string label, Guid sourceId, Guid ownerId, CancellationToken ct) =>
        target.ImportReceipts.AsNoTracking().AnyAsync(row => row.Source == label && row.LegacyOwnerId == sourceId && row.OwnerId == ownerId, ct);

    private static async Task<SqliteConnection> OpenSnapshotAsync(string file, bool portableBackup, CancellationToken ct)
    {
        await using var backup = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5,
        }.ToString());
        var copy = new SqliteConnection("Data Source=:memory:;Foreign Keys=True;Pooling=False;Default Timeout=5");
        try
        {
            await backup.OpenAsync(ct);
            if (portableBackup)
            {
                // Uploads are complete portable copies. Never load a neighboring WAL or run uploaded view/trigger code.
                await using var validation = backup.CreateCommand();
                validation.CommandText = "PRAGMA trusted_schema=OFF; SELECT COUNT(*) FROM sqlite_schema WHERE type IN ('view', 'trigger') OR (type='table' AND sql LIKE 'CREATE VIRTUAL TABLE%');";
                if (Convert.ToInt64(await validation.ExecuteScalarAsync(ct)) != 0)
                    throw new InvalidOperationException("This file contains database objects outside the Watchboard backup format.");
            }
            await copy.OpenAsync(ct);
            backup.BackupDatabase(copy);
            await using var source = new WatchboardDbContext(new DbContextOptionsBuilder<WatchboardDbContext>().UseSqlite(copy).Options);
            var applied = (await source.Database.GetAppliedMigrationsAsync(ct)).ToArray();
            if (applied.Length == 0 || !applied.SequenceEqual(source.Database.GetMigrations().Take(applied.Length)))
                throw new InvalidOperationException("The file does not use a supported Watchboard schema.");
            if (portableBackup)
            {
                await source.Database.ExecuteSqlRawAsync("PRAGMA trusted_schema=OFF; DROP TABLE IF EXISTS __EFMigrationsLock;", ct);
                await using var check = copy.CreateCommand();
                check.CommandText = "PRAGMA quick_check(1);";
                if (!string.Equals(await check.ExecuteScalarAsync(ct) as string, "ok", StringComparison.Ordinal))
                    throw new InvalidOperationException("The Watchboard backup failed its integrity check.");
            }
            await source.Database.MigrateAsync(ct);
            if (portableBackup)
            {
                await using var check = copy.CreateCommand();
                check.CommandText = "PRAGMA foreign_key_check;";
                if (await check.ExecuteScalarAsync(ct) is not null)
                    throw new InvalidOperationException("The Watchboard backup has missing references.");
            }
            return copy;
        }
        catch
        {
            await copy.DisposeAsync();
            throw;
        }
    }
}

public sealed record TrackingImportResult(bool AlreadyImported, int Locations, int Versions, int GameSources, int PriceObservations, int MangaSources, int KomgaReadings)
{
    public static TrackingImportResult Skipped { get; } = new(true, 0, 0, 0, 0, 0, 0);
}

public sealed record TrackingBackupAccount(Guid Id, string Name, int Locations, int Versions, int GameSources, int PriceObservations,
    int MangaSources, int KomgaReadings, bool AlreadyImported, IReadOnlyList<TrackingBackupConflict> Conflicts);

public sealed record TrackingBackupConflict(string Kind, string Name);

internal sealed class TrackingImportConflictException(string message) : InvalidOperationException(message);
