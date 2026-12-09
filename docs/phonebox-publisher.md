# Household → PhoneBox snapshot publisher

This optional integration sends the already-saved tracking snapshot to PhoneBox. It is **disabled by default**. It does not call the source-refresh endpoint, execute PowerShell, or store a Household password/JWT in PhoneBox.

## Data flow

1. Household's existing in-process tracking poller updates `tracking.db` on its normal schedule.
2. The publisher reads that database through `DashboardReader` once per minute; it never triggers a poll or source request.
3. When the snapshot changes (or at a ten-minute heartbeat), Household sends it to the PhoneBox LAN webhook over HTTPS.
4. PhoneBox stores it in its existing push-data store and the open Household panel updates through `phonebox.on('push')`.

The snapshot expires in PhoneBox after 30 minutes by default. Failed deliveries are retried on the next minute; no payload, token, or response body is written to the logs. The row IDs are included so the panel can open the exact Household item without depending on a periodically regenerated index.

## Requirements before enabling

- PhoneBox Agent with its LAN listener enabled and reachable from the Household API container.
- A **separate PhoneBox webhook token** (not the paired phone/Wi-Fi token) and the LAN listener's SHA-256 certificate fingerprint.
- A stable private-LAN IPv4/IPv6 address for the PC. The API rejects public addresses, DNS names, redirects, non-HTTPS URLs, and paths other than `/api/push/household-panel`.
- The Household API container must be able to route to that address and port. The normal USB-only PhoneBox connection is not a server-reachable route.
- The Household account ID to publish.

The token belongs in the CasaOS/Compose secret environment, **not** in this repository, `appsettings.json`, the PhoneBox HTML, or a URL. Use a URL without query parameters; the publisher adds `ttl` and sends the token in the `Authorization: Bearer` header. The PhoneBox certificate is pinned by its SHA-256 fingerprint, so the token is not sent to an unverified TLS peer.

## Configuration

Set these environment variables on the Household API container only after the LAN route and PhoneBox settings are ready:

```text
Tracking__PhoneBox__Enabled=true
Tracking__PhoneBox__OwnerId=<Household account GUID>
Tracking__PhoneBox__WebhookUrl=https://<private-PC-IP>:<PhoneBox-LAN-port>/api/push/household-panel
Tracking__PhoneBox__WebhookToken=<PhoneBox's separate webhook token>
Tracking__PhoneBox__CertificateSha256=<64 hex characters; SHA-256 of the PhoneBox TLS certificate>
Tracking__PhoneBox__TtlSeconds=1800
```

Keep the token in the platform's secret/environment facility rather than a checked-in compose file. If any enabled setting is missing or invalid, Household refuses to start rather than silently sending without the expected protections. With `Enabled=false` (the default), the publisher makes no network requests.

## Manual refresh remains separate

Tapping the PhoneBox arrow remains the only action that calls the explicit forced-refresh flow. That existing path is not changed by this publisher. Automatic updates come only from the Household poller's already-saved results.

## Rollback

Set `Tracking__PhoneBox__Enabled=false` and restart the Household API. This stops further delivery. The last push expires from PhoneBox after its TTL; no Household records are written or deleted by the publisher.
