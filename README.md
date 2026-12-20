# Jellyfin.Plugin.Janthina

Optional companion plugin for **Janthina** (`janthina.app`), targeting **Jellyfin 12.4 (.NET 10)**.

## Features
- **Capabilities discovery** (`GET /Janthina/capabilities`)
- **Per-user podcast sync** (`GET /Janthina/podcasts/sync`, `POST /Janthina/podcasts/sync/v2`) with per-field revisions and tombstones. Back up plugin data and update the plugin and clients together. Mixed versions cannot upload podcast edits; there is intentionally no whole-row fallback. The new POST requires `cursorVersion: 2`.
- **App preferences sync** (`GET/PUT /Janthina/preferences`)
- **Media requests** (`GET/POST /Janthina/requests`, `DELETE /Janthina/requests/{id}`)
- **Smart mixes** (`GET /Janthina/mixes/supermix`, `forgotten-favorites`, `instant`)
- **Scheduled maintenance task** (`Janthina Maintenance`) to prune expired subscription tombstones

## Build & Test (Nix)

```bash
nix develop --command dotnet build -c Release
nix develop --command dotnet test
```

## Install into Jellyfin 12.4

Copy the built plugin output from:
`Jellyfin.Plugin.Janthina/bin/Release/net10.0/`
(specifically `Jellyfin.Plugin.Janthina.dll` and `Microsoft.Data.Sqlite` dependencies) into:
`<Jellyfin Data Dir>/plugins/Janthina/`
and restart Jellyfin.

## Google Sheets Request Sync (Optional)

**Upgrading:** Back up the Sheet and reconcile any outstanding edits before switching. Deploy the matching script and plugin together. The first sync replaces unversioned rows with Jellyfin values, including Status. Reserve columns K–M for revision tracking; move any custom data out of these columns first. Retire older script deployments so they cannot overwrite versioned rows.

1. Open a dedicated Google Sheet and go to **Extensions → Apps Script**.
2. Paste [`google-apps-script/Code.gs`](google-apps-script/Code.gs) and set `SECRET` to a private, nonempty random value. Keep it out of source control.
3. Click **Deploy → New deployment → Web app** (**Execute as:** `Me`, **Who has access:** `Anyone`), authorize and copy the Web App URL.
4. Enter the URL and **matching required secret** in **Jellyfin Dashboard → Plugins → Janthina**. Leaving either blank disables sync. Limit spreadsheet access to trusted admins.
5. As an administrator, click **Sync with Google Sheet** in the dashboard to establish the baseline. Edit only `Status` (H): `pending`, `fulfilled`, or `rejected`. Sync again or wait for daily maintenance. Do not edit IDs, revision columns or the hidden `Janthina Deleted Request IDs` tab; it retains IDs to block late writes.

Request changes push automatically. Manual and scheduled sync retry unacknowledged changes before importing edits. An explicit Jellyfin admin status change wins over an older Sheet revision; title and other metadata edits leave the Sheet status alone. If a push fails, that request stays local until acknowledged. Check the plugin logs for webhook errors.

Run the offline Apps Script fixture with `node --test google-apps-script/Code.test.cjs`.
