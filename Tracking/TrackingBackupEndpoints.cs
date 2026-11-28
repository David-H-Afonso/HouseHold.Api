using System.Security.Cryptography;
using Household.Api.Helpers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Household.Api.Tracking;

internal static class TrackingBackupEndpoints
{
    public const int MaxBytes = 32 * 1024 * 1024;
    private static readonly SemaphoreSlim UploadSlots = new(2, 2);

    public static void MapTrackingBackup(this RouteGroupBuilder tracking)
    {
        var backup = tracking.MapGroup("/restore").RequireAuthorization(policy => policy.RequireRole("Admin"))
            .RequireRateLimiting("writes");
        backup.MapPost("/inspect", (HttpContext http, TrackingImport importer, CancellationToken ct) =>
            ReadBackupAsync(http, async (file, hash, owner, token) =>
            {
                var accounts = await importer.InspectBackupAsync(file, Label(hash), owner, token);
                return Results.Ok(new { fingerprint = hash, accounts });
            }, ct));

        backup.MapPost("/apply", (Guid? sourceAccount, string? fingerprint, bool? copyWidgetPreferences, HttpContext http, TrackingImport importer, CancellationToken ct) =>
        {
            if (sourceAccount is null || fingerprint is not { Length: 64 } || !fingerprint.All(char.IsAsciiHexDigit))
                return Task.FromResult<IResult>(Problem("Previsualiza la copia y elige una cuenta de origen.", 400));
            return ReadBackupAsync(http, async (file, hash, owner, token) =>
            {
                if (!string.Equals(hash, fingerprint, StringComparison.OrdinalIgnoreCase))
                    return Problem("La copia cambió después de la vista previa. Vuelve a seleccionarla.", 409);
                var imported = await importer.ImportAsync(Label(hash), file, sourceAccount.Value, owner, token,
                    portableBackup: true, copyWidgetPreferences: copyWidgetPreferences == true);
                return Results.Ok(imported);
            }, ct);
        });
    }

    private static async Task<IResult> ReadBackupAsync(HttpContext http,
        Func<string, string, Guid, CancellationToken, Task<IResult>> operation, CancellationToken ct)
    {
        if (http.GetUserId() is not { } owner) return Results.Unauthorized();
        if (http.Request.ContentLength > MaxBytes) return Problem("La copia supera el límite de 32 MiB.", 413);
        if (!await UploadSlots.WaitAsync(0, ct)) return Problem("Se están leyendo otras copias. Espera un momento y vuelve a intentarlo.", 503);
        var path = Path.Combine(Path.GetTempPath(), $"household-watchboard-{Guid.NewGuid():N}.sqlite3");
        try
        {
            string hash;
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, Options = FileOptions.Asynchronous,
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var target = new FileStream(path, options))
            {
                var header = new byte[100];
                await http.Request.Body.ReadExactlyAsync(header, ct);
                if (!header.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8)) return InvalidBackup();
                if (header[18] != 1 || header[19] != 1)
                    return Problem("El archivo está en modo WAL. Crea una copia SQLite con VACUUM INTO antes de importarla.", 400);
                await target.WriteAsync(header, ct);
                var buffer = new byte[64 * 1024];
                while (true)
                {
                    var count = await http.Request.Body.ReadAsync(buffer, ct);
                    if (count == 0) break;
                    if (target.Position + count > MaxBytes) return Problem("La copia supera el límite de 32 MiB.", 413);
                    await target.WriteAsync(buffer.AsMemory(0, count), ct);
                }
                target.Position = 0;
                hash = Convert.ToHexString(await SHA256.HashDataAsync(target, ct));
            }
            return await operation(path, hash, owner, ct);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == 413)
        {
            return Problem("La copia supera el límite de 32 MiB.", 413);
        }
        catch (DbUpdateException)
        {
            return Problem("Los seguimientos de destino cambiaron o hay datos incompatibles. No se aplicó la importación.", 409);
        }
        catch (TrackingImportConflictException exception)
        {
            return Problem(exception.Message, 409);
        }
        catch (Exception exception) when (exception is IOException or SqliteException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return InvalidBackup();
        }
        finally
        {
            UploadSlots.Release();
            try { File.Delete(path); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(TrackingBackupEndpoints))
                    .LogWarning("Could not remove a staged Watchboard upload ({ErrorType}).", exception.GetType().Name);
            }
        }
    }

    private static string Label(string hash) => "backup-" + hash.ToLowerInvariant();
    private static IResult InvalidBackup() => Problem("Selecciona una copia SQLite completa de Watchboard. Si Watchboard estaba funcionando, crea la copia con SQLite (VACUUM INTO).", 400);
    private static IResult Problem(string detail, int status) => Results.Problem(statusCode: status, detail: detail);
}
