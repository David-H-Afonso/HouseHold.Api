# Provider accounts / Cuentas vinculadas

## Rollout

1. Update the provider APIs you use. Each keeps its existing callback allowlist,
   SQLite database and authentication configuration.
2. Update Household API to 2.2.0 and Household Web to 2.3.0. Preserve
   `household.db`, `tracking.db` and the Data Protection key directory. The
   startup migration adds the Komga server settings table in `tracking.db`.
3. Open **Settings → Integrations**. A still-valid legacy grant upgrades on
   renewal if the provider supports it. If the screen asks you to reconnect,
   authorize that account once. The existing grant cannot be recovered after
   expiry or revocation.
4. Check for **No time-based expiry · revocable**. It means the provider accepted
   the persistent grant. The API continues to renew short-lived access credentials
   even with the browser closed. Disconnecting revokes the grant.

| Provider | First API with persistent grants | Callback suffix |
| --- | --- | --- |
| DoIt | 0.7.0 | `doit` |
| Games Database | 3.7.0 | `games-database` |
| Jellywatch | 1.2.0 | `jellywatch` |
| Beast Vault | 1.2.0 | `beast-vault` |
| Warcraft Archive | 1.1.0 | `warcraft-archive` |
| TrailQuest | 1.2.0 | `trailquest` |
| MealAgenda | 1.2.0 | `mealagenda` |

Use the exact URI shown by Household for your deployment. With the default
same-origin web proxy, the public callback includes `/api/integrations/callback/`.
Providers without the new token contract continue to use their existing expiry
and rotation rules. Keep the existing provider images available for rollback;
when rolling back a provider, its existing expiry and rotation policy applies.

**Update access** appears when an application offers permissions that the link
does not have yet. Linking again closes the grant it replaces. If an application
does not confirm a disconnection, **Remove only from Household** forgets the link
here; revoke it in the application too if it still lists Household. An
unreachable application is tried again every five minutes.

TrailQuest needs `TRAILQUEST_BASE_URL` and `TRAILQUEST_OPEN_URL` in Household, and
the exact callback in its own `Household__RedirectUris`. The base URL must be one of
the origins TrailQuest already accepts. MealAgenda works the same way with
`MEALAGENDA_BASE_URL` and `MEALAGENDA_OPEN_URL`, and `HOUSEHOLD_REDIRECT_URIS` on its API.

Jellyfin, Seerr and Komga use saved server API keys and are configured separately.
For Komga, save the HTTPS origin as an administrator, then save an API key on
each account. `Tracking__KomgaOrigin` overrides the address saved from the UI.

## Actualización y comprobación

1. Actualiza primero las APIs de los proveedores que uses según la tabla.
   Conserva sus bases, claves y listas de URI de retorno.
2. Actualiza Household API a 2.2.0 y Household Web a 2.3.0. Conserva las bases y
   las claves de Data Protection. La migración de arranque añade la tabla de
   configuración de Komga en `tracking.db`.
3. Abre **Ajustes → Integraciones**. Un permiso anterior que aún sea válido se
   convierte al renovarse si el proveedor lo admite. Si aparece «Volver a
   vincular», autoriza la cuenta una vez. Los permisos vencidos o revocados no
   se restauran automáticamente.
4. El indicador **No time-based expiry · revocable** confirma que el proveedor
   aceptó el permiso sin caducidad por tiempo. El acceso sigue siendo temporal y
   se renueva en segundo plano. Puedes revocar el permiso al desconectar.

**Update access** aparece cuando una aplicación ofrece permisos que el vínculo
aún no tiene. Al volver a vincular se cierra el permiso anterior. Si una
aplicación no confirma la desconexión, **Remove only from Household** olvida el
vínculo aquí; revócalo también en la aplicación si sigue apareciendo. Una
aplicación que no responde se vuelve a probar cada cinco minutos.

Para revertir una actualización del proveedor, usa su imagen anterior y conserva
sus datos; se aplicarán sus reglas anteriores de renovación. Jellyfin, Seerr y
Komga utilizan claves de API guardadas. En Komga, el administrador guarda la
dirección HTTPS y cada persona añade su clave. `Tracking__KomgaOrigin` tiene
prioridad sobre la dirección guardada en la interfaz.
