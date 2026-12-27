# Household API

[English](README.md) · [Español](README.es.md) · [Cliente web](https://github.com/David-H-Afonso/HouseHold.Front) · [Actions](https://github.com/David-H-Afonso/HouseHold.Api/actions) · [Versiones](https://github.com/David-H-Afonso/HouseHold.Api/releases)

El backend de Household, hecho con .NET 10. Household es un panel autohospedado
para tareas, multimedia, colecciones y servicios. Cada persona tiene su propio
panel y los datos de las apps vinculadas siguen en esas aplicaciones.

- **Lecturas del día:** la API guarda resúmenes y renueva las autorizaciones válidas
  en segundo plano. El navegador puede mostrar la última lectura durante una interrupción.
- **Estado y acceso:** el catálogo distingue la disponibilidad del servicio de la
  autorización de la cuenta y de la asignación de perfiles de Jellyfin y Seerr.
- **Seguimiento:** vigila capítulos, versiones y precios de juegos. Un administrador
  puede previsualizar e importar una copia SQLite de Watchboard con su historial.
- **Administración:** invitaciones, preferencias, favoritos, monitor de flujos de
  GitHub y gestión opcional de apps en CasaOS.

## Ejecutar en local

Instala el [SDK de .NET 10](https://dotnet.microsoft.com/download/dotnet/10.0).
SQLite viene incluido. Node.js 22+ solo es necesario para las herramientas de versionado.

```sh
git clone https://github.com/David-H-Afonso/HouseHold.Api.git Household.Api
cd Household.Api
cp .env.example .env
dotnet restore Household.Api.sln
```

En PowerShell, usa `Copy-Item .env.example .env` en una copia recién clonada.
Antes de arrancar, ajusta estos valores en el archivo local que no se versiona:

| Variable | Configuración local |
| --- | --- |
| `JWT_SECRET_KEY` | Una clave de firma aleatoria y única de al menos 32 bytes |
| `DATABASE_PATH` | `./household-dev.db` |
| `DATA_PROTECTION_KEYS_PATH` | `./keys` |
| `CASAOS_COMPOSE_BACKUP_ROOT` | `./compose-backups` |
| `CORS_ALLOWED_ORIGINS` | `http://localhost:5173` o el origen exacto del navegador |
| `HOUSEHOLD_PUBLIC_URL` / `HOUSEHOLD_API_PUBLIC_URL` | Orígenes web y de API: `http://localhost:5173` y `http://localhost:5019` para los perfiles predeterminados |
| `SEED_ADMIN_ENABLED` | `true` para crear el primer administrador local |
| `SEED_ADMIN_EMAIL`, `SEED_ADMIN_USERNAME`, `SEED_ADMIN_PASSWORD` | Credenciales del primer administrador local |

```sh
dotnet run --project Household.Api.csproj --launch-profile http
```

La API escucha en **http://localhost:5019**. `/health` indica la versión en ejecución
y el estado de la base; `/swagger` abre la referencia interactiva en desarrollo.
El arranque aplica las migraciones de SQLite. Inicia el [cliente web](https://github.com/David-H-Afonso/HouseHold.Front)
y entra con la cuenta inicial. Desactiva la creación inicial cuando la cuenta exista.

## API y configuración

Inicia sesión con `POST /auth/login`, con el correo o el nombre de usuario, y envía `Authorization: Bearer <access-token>`
en las llamadas autenticadas. Swagger describe los esquemas de entrada y salida.

| Área | Rutas |
| --- | --- |
| Sesiones e invitaciones | `/auth/login`, `/auth/refresh`, `/auth/sessions`, `/auth/me`, `/invitations/redeem` |
| Resumen guardado y disposición del panel | `/dashboard/readings`, `/api/v1/dashboard/layout` |
| Cuentas vinculadas y aplicaciones | `/integrations/connections`, `/modules/apps` |
| Multimedia y flujos | `/api/v1/jellyfin/dashboard`, `/api/v1/seerr`, `/api/v1/github-actions` |
| Seguimiento e importación de Watchboard | `/modules/tracking/dashboard`, `/modules/tracking/restore/inspect`, `/modules/tracking/restore/apply` |
| Conexión y dirección de Komga | `GET /modules/tracking/komga/connection`, `PUT /modules/tracking/komga/server` (administrador) |

`POST /modules/tracking/refresh` admite `{"scope":"prices","force":true,"background":true}`
para una comprobación manual de precios. Si se pone en cola, responde `202 Accepted`
y termina aunque se cierre el navegador. Consulta las lecturas resultantes en
`/modules/tracking/dashboard`.

La ruta de actualización forzada de **PhoneBox** (`POST /internal/phonebox/tracking/refresh/{ownerId}`)
comprueba precios, versiones y manga de una cuenta activa, y espera a que termine.
Es una operación interna del contenedor, no una API pública: solo admite conexiones
loopback dentro de `household-api`, responde `404` desde Nginx y el puerto publicado,
y limita su uso a una solicitud cada 30 segundos. Invócala solo por el SSH existente
y `docker exec household-api curl http://127.0.0.1:8080/...`. No publiques ni expongas `/internal`.

- `.env.example` enumera los orígenes y ajustes de las integraciones opcionales.
  Las variables del proceso tienen prioridad frente al `.env` local.
- Cada proveedor debe admitir la URI de retorno exacta
  `<HOUSEHOLD_API_PUBLIC_URL>/integrations/callback/<provider>`. El origen web y el de
  la API del proveedor pueden ser distintos. `HOUSEHOLD_HOSTED_INTEGRATION_HOME` es
  la URL publicada opcional para vistas locales cuyos proveedores no admiten localhost.
- En **Ajustes → Integraciones → Komga**, un administrador guarda la dirección HTTPS
  una vez. Cada usuario crea su clave en **Komga → Ajustes de cuenta → Claves API** y
  la guarda en Household. `Tracking__KomgaOrigin` permite fijar la dirección desde
  el entorno. `Tracking__EnablePolling` controla las consultas en segundo plano.
- Los proveedores actualizados admiten un [permiso persistente y revocable](docs/provider-accounts.md).
  La guía indica las versiones de cada proveedor y el orden de actualización.
  El acceso sigue siendo temporal y los permisos vencidos requieren otro consentimiento.
- El [ejemplo de Compose](docker-compose.example.yml) define el puerto interno **8080**
  y el almacenamiento persistente. Conserva `household.db`, `tracking.db` y las claves
  de Data Protection entre actualizaciones. Haz una copia de los datos antes de actualizar.

## Desarrollo y versiones

```sh
dotnet build Household.Api.sln --configuration Release
dotnet test Household.Api.Tests/Household.Api.Tests.csproj --configuration Release --no-build
node scripts/versioning/cli.mjs install
```

Las [reglas de commits y versiones](scripts/versioning/README.md) documentan los hooks
locales. Cada commit lleva su versión. Los pushes a `ci/*` validan el rango y construyen
la imagen amd64/arm64 sin publicarla. En `main`, Actions publica el HEAD verificado como
`ghcr.io/david-h-afonso/household-api:<versión>` y crea la release de GitHub correspondiente.
El workflow no despliega en ningún servidor.

Si la API no arranca, comprueba la clave de firma y los permisos de la base de datos y
de la carpeta de claves. Si el navegador no conecta, revisa el origen permitido. Consulta
la [migración y reversión de Watchboard](docs/watchboard-migration.md) o las
[actualizaciones de CasaOS](docs/casaos-updates.md) para más detalles. Comunica errores en
[GitHub Issues](https://github.com/David-H-Afonso/HouseHold.Api/issues).

## Licencia

MIT.
