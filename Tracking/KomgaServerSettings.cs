using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Watchboard.Api.Data;
using Watchboard.Api.Models;
using Watchboard.Api.Services;

namespace Household.Api.Tracking;

public sealed record KomgaServer(Uri? Origin, bool ManagedByEnvironment);

public sealed class KomgaServerSettings(WatchboardDbContext db, IOptions<WatchboardOptions> options, OperationGate gate)
{
    private const int ServerId = 1;
    private readonly Uri? _environmentOrigin = KomgaClient.ParseOrigin(options.Value.KomgaOrigin);

    public async Task<KomgaServer> ReadAsync(CancellationToken ct)
    {
        if (_environmentOrigin is not null) return new(_environmentOrigin, true);
        var stored = await db.KomgaServers.AsNoTracking().Where(item => item.Id == ServerId).Select(item => item.Origin).SingleOrDefaultAsync(ct);
        return new(KomgaClient.ParseOrigin(stored), false);
    }

    public async Task SaveAsync(string? value, CancellationToken ct)
    {
        if (_environmentOrigin is not null)
            throw new KomgaException("La dirección de Komga se gestiona desde la configuración del servidor de Household.", 409);
        var origin = value is { Length: > 0 and <= 2048 } ? KomgaClient.ParseOrigin(value.Trim()) : null;
        if (origin is null)
            throw new KomgaException("Introduce la dirección HTTPS de Komga sin ruta, por ejemplo https://komga.example.com.", 400);
        var address = origin.GetLeftPart(UriPartial.Authority);
        if (address.Length > 500) throw new KomgaException("La dirección de Komga es demasiado larga.", 400);

        using var lease = await gate.AcquireAsync(ct) ??
            throw new KomgaException("Hay otra escritura en curso. Vuelve a intentarlo en unos segundos.", 409);
        var server = await db.KomgaServers.FindAsync([ServerId], ct);
        if (server is null)
        {
            server = new KomgaServerConfiguration { Id = ServerId };
            db.KomgaServers.Add(server);
        }

        server.Origin = address;
        await db.SaveChangesAsync(ct);
    }
}
