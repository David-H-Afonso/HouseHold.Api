# Migrating Watchboard to Household

Seguimiento uses the Household account. It stores tracking data in `tracking.db`, next to the file configured with `DATABASE_PATH`. Retain both SQLite databases and the Household Data Protection key directory on a persistent volume.

## Browser import

1. On the Watchboard host, use `VACUUM INTO 'watchboard-copy.sqlite3';` against the source SQLite database to make a portable, consistent copy, including committed WAL data. Keep the copy private: it can contain the old Watchboard credentials even though Household does not import them.
2. Sign in as a Household administrator on the account that should own the data. Open **Seguimiento → Importar datos**, choose the SQLite copy (up to 32 MiB), and select its source account. Compare the preview counts for versions, locations, price sources and observations, manga, and Komga. The JSON transfer under **Configuración** is for sources and widget settings only.
3. If the preview identifies overlaps, rehearse on an empty destination or resolve the listed conflicts before trying again. The restore adds the selected account's data as one transaction; it never replaces existing watches or their histories. Optionally select the source widget preferences. The result shows the stored counts. Reopening or resubmitting the identical file for the same account recognizes the existing receipt.
4. Reauthorize Komga from **Seguimiento → Configuración → Integraciones** if the backup contains series readings. Those saved links and readings do not carry the original API key.

## Rehearsal and cutover

1. Make a consistent SQLite backup of Watchboard. Use SQLite's backup API, or stop its writer and back up the entire data directory. A copy of the main file alone is insufficient while WAL contains committed observations. Back up Household's existing data and protection keys as well. Rehearse on a copy of the Household data before importing into any live installation.
2. Record the source Watchboard user's GUID and the destination Household user's GUID. The destination must be active. Use a separate label for each installation, for example `watchboard-casaos` and `watchboard-windows-manga`. Keep that label stable between retries.
3. For the command-line import, run the new Household build with the usual configuration for the **destination**. Stop its API writer for the import and restart it afterwards:

   ```text
   dotnet Household.Api.dll import-tracking <source-label> <watchboard-sqlite-file> <watchboard-user-id> <household-user-id>
   ```

   The command opens the source read-only, copies its committed database through SQLite, and upgrades only that copy. The destination import and receipt commit together. Repeating the same label and mapping skips the import. It preserves watch IDs, sources, locations, installed-version provenance, price observations, groups, chapter flags and Komga series links. Price row IDs are allocated in the destination; observations stay associated with their original watches. Conflicting definitions reject the import rather than silently overwrite or merge their histories. Passwords, sessions and API keys are excluded. Host detection is not carried over as an executable probe.
4. Configure `Tracking__KomgaOrigin` with the trusted HTTPS origin and authorize a key in **Seguimiento → Configuración → Integraciones**. Check the same library is selected; an ID from a different Komga origin is not a valid match. Enable polling with `Tracking__EnablePolling` (on by default). `Tracking__EnableLocalDetection` is opt-in and does not run inside Docker.
5. Compare the import report with the source, then verify price goals and history per source, installed versions, manga groups and their chapter comparisons. Confirm background refresh across a restart. Complete the production cutover only after this comparison and a trial period. Pause Watchboard edits and polling before taking the final backup, to avoid diverging histories. Keep its stopped container image and volume during the trial.

**Rollback:** If needed, stop the new writer and restore the original deployment and its matching data from the coordinated backup. Preserve any changes made after cutover and reconcile them before resuming the old writer. A database backup does not restore a rotated or explicitly revoked integration grant; check connection status after any restoration.
