# Household API

[English](README.md) · [Español](README.es.md) · [Web client](https://github.com/David-H-Afonso/HouseHold.Front) · [Actions](https://github.com/David-H-Afonso/HouseHold.Api/actions) · [Releases](https://github.com/David-H-Afonso/HouseHold.Api/releases)

The .NET 10 backend for Household, a self-hosted dashboard for daily tasks, media,
collections and services. Household gives each user one dashboard while their
connected apps keep ownership of their data.

- **Daily readings:** the API saves dashboard summaries and renews valid provider
  grants in the background. The browser can show the last saved reading during an interruption.
- **Service and account status:** the app catalog checks reachability separately
  from provider authorization and Jellyfin/Seerr profile mappings.
- **Seguimiento:** watch manga chapters, software versions and game prices. An
  administrator can preview and import a Watchboard SQLite backup, including price history.
- **Administration:** account invitations, preferences, app favorites, workflow
  monitoring and optional CasaOS app management.

## Run locally

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
SQLite is included. Node.js 22+ is only needed for the repository's versioning tools.

```sh
git clone https://github.com/David-H-Afonso/HouseHold.Api.git Household.Api
cd Household.Api
cp .env.example .env
dotnet restore Household.Api.sln
```

In PowerShell, use `Copy-Item .env.example .env` on a new clone. Before the first
run, set the following values in that untracked file:

| Setting | Local setup |
| --- | --- |
| `JWT_SECRET_KEY` | A unique random signing key of at least 32 bytes |
| `DATABASE_PATH` | `./household-dev.db` |
| `DATA_PROTECTION_KEYS_PATH` | `./keys` |
| `CASAOS_COMPOSE_BACKUP_ROOT` | `./compose-backups` |
| `CORS_ALLOWED_ORIGINS` | `http://localhost:5173`, or the exact web origin you use |
| `HOUSEHOLD_PUBLIC_URL` / `HOUSEHOLD_API_PUBLIC_URL` | The browser and API origins, `http://localhost:5173` and `http://localhost:5019` for the default local profiles |
| `SEED_ADMIN_ENABLED` | `true` for the initial local administrator |
| `SEED_ADMIN_EMAIL`, `SEED_ADMIN_USERNAME`, `SEED_ADMIN_PASSWORD` | Your initial local administrator credentials |

```sh
dotnet run --project Household.Api.csproj --launch-profile http
```

The API listens at **http://localhost:5019**. Open `/health` for the running version
and database status, or `/swagger` for the interactive API reference in Development.
Startup applies SQLite migrations. Start the [web client](https://github.com/David-H-Afonso/HouseHold.Front)
and sign in with the initial account. Turn off seeding once the account exists.

## API and configuration

Sign in through `POST /auth/login` with the email or the user name and send `Authorization: Bearer <access-token>`
with authenticated requests. Swagger documents the request and response schemas.

| Area | Routes |
| --- | --- |
| Sessions and invitations | `/auth/login`, `/auth/refresh`, `/auth/sessions`, `/auth/me`, `/invitations/redeem` |
| Saved daily summary and layout | `/dashboard/readings`, `/api/v1/dashboard/layout` |
| Provider accounts and apps | `/integrations/connections`, `/modules/apps` |
| Media and workflows | `/api/v1/jellyfin/dashboard`, `/api/v1/seerr`, `/api/v1/github-actions` |
| Seguimiento and Watchboard import | `/modules/tracking/dashboard`, `/modules/tracking/restore/inspect`, `/modules/tracking/restore/apply` |
| Komga connection and server address | `GET /modules/tracking/komga/connection`, `PUT /modules/tracking/komga/server` (admin) |

`POST /modules/tracking/refresh` accepts `{"scope":"prices","force":true,"background":true}`
for a manual price check. A queued check returns `202 Accepted` and continues after
the browser disconnects. Read `/modules/tracking/dashboard` for the resulting readings.

The **PhoneBox forced refresh** route (`POST /internal/phonebox/tracking/refresh/{ownerId}`)
forces prices, software versions and manga for one enabled account and waits for the
results. It is an internal container operation, not a public API: it accepts requests
only from loopback inside `household-api`, returns `404` through Nginx and the
host-published port, and is rate-limited to one request per 30 seconds. Invoke it only
through the existing SSH access and `docker exec household-api curl http://127.0.0.1:8080/...`.
Do not expose or proxy `/internal`.

- `.env.example` lists the optional provider origins and integration settings.
  Process environment variables take precedence over values in the local `.env`.
- A provider must allow the exact callback URI
  `<HOUSEHOLD_API_PUBLIC_URL>/integrations/callback/<provider>`. The provider's public
  browser origin and its internal API origin can differ. `HOUSEHOLD_HOSTED_INTEGRATION_HOME`
  is an optional published Household URL for local previews whose providers reject localhost callbacks.
- In **Settings → Integrations → Komga**, an administrator saves the HTTPS address
  once. Each user then creates an API key in **Komga → Account settings → API keys**
  and saves it in Household. `Tracking__KomgaOrigin` is an optional environment
  override. `Tracking__EnablePolling` controls background source checks.
- Updated first-party providers accept a [persistent, revocable grant](docs/provider-accounts.md).
  Use the rollout guide for the provider versions and the order in which to update
  them. Access tokens remain short-lived; an expired grant needs new consent.
- The [Compose example](docker-compose.example.yml) shows the container port **8080**
  and persistent storage. Keep `household.db`, `tracking.db` and the Data Protection
  keys across upgrades. Back up the data before upgrading.

## Development and releases

```sh
dotnet build Household.Api.sln --configuration Release
dotnet test Household.Api.Tests/Household.Api.Tests.csproj --configuration Release --no-build
node scripts/versioning/cli.mjs install
```

[Commit and version rules](scripts/versioning/README.md) explain the local hooks.
Each commit carries its own version. Pushes to `ci/*` validate the range and build
the amd64/arm64 image without publishing it. On `main`, Actions publish the tested
HEAD as `ghcr.io/david-h-afonso/household-api:<version>` and a matching GitHub release.
The workflow does not deploy to a host.

For startup errors, check the signing key and writable database and key paths. If
the web client cannot connect, check the allowed browser origin. See
[Watchboard migration and rollback](docs/watchboard-migration.md) and
[CasaOS app updates](docs/casaos-updates.md) for operational details. Report
issues in [GitHub Issues](https://github.com/David-H-Afonso/HouseHold.Api/issues).

## License

MIT.
