# Jellyfin.Plugin.Janthina

Optional companion plugin for **Janthina** (`janthina.app`), targeting **Jellyfin 12.4 (.NET 10)**.

## Install (Recommended — Plugin Repository)

1. Open **Jellyfin Dashboard → Plugins → Repositories → Add**.
2. Add:
   ```text
   https://janthina.app/plugin-manifest.json
   ```
3. Go to **Catalog → General → Janthina**, install, and restart Jellyfin.

## Features

- **Capabilities discovery** (`GET /Janthina/capabilities`)
- **Per-user podcast sync** (`GET /Janthina/podcasts/sync`, `POST /Janthina/podcasts/sync/v2`) with per-field revisions and tombstones
- **App preferences sync** (`GET/PUT /Janthina/preferences`)
- **Smart mixes & recommendations** (`GET /Janthina/mixes/supermix`, `forgotten-favorites`, `instant`, plus Speed Dial caching & optional **AudioMuse-AI** integration)
- **Media requests** (`GET/POST /Janthina/requests`, `DELETE /Janthina/requests/{id}`) with optional Google Sheets sync
- **Admin config API** (`GET/POST /Janthina/admin/config`, requires administrator elevation) for feature flags, genre rules, and AudioMuse-AI URL
- **Scheduled maintenance task** (`Janthina Maintenance`) for SQLite `PRAGMA optimize`, WAL checkpointing, and tombstone pruning

## Build & Test (Nix / .NET 10)

```bash
nix develop --command dotnet build -c Release
nix develop --command dotnet test -c Release
```

Or without Nix:

```bash
dotnet build -c Release
dotnet test -c Release
```

## Manual Install

Copy `Jellyfin.Plugin.Janthina.dll` and its `Microsoft.Data.Sqlite` dependencies from `Jellyfin.Plugin.Janthina/bin/Release/net10.0/` into `<Jellyfin Data Dir>/plugins/Janthina/` and restart Jellyfin.

## Google Sheets Request Sync (Optional)

**Upgrading:** Back up the Sheet and reconcile any outstanding edits before switching. Deploy the matching script and plugin together. The first sync replaces unversioned rows with Jellyfin values, including Status. Reserve columns K–M for revision tracking; move any custom data out of these columns first. Retire older script deployments so they cannot overwrite versioned rows.

1. Open a dedicated Google Sheet and go to **Extensions → Apps Script**.
2. Paste [`google-apps-script/Code.gs`](google-apps-script/Code.gs) and set `SECRET` to a private, nonempty random value. Keep it out of source control.
3. Click **Deploy → New deployment → Web app** (**Execute as:** `Me`, **Who has access:** `Anyone`), authorize and copy the Web App URL.
4. Enter the URL and **matching required secret** in **Jellyfin Dashboard → Plugins → Janthina**. Leaving either blank disables sync. Limit spreadsheet access to trusted admins.
5. As an administrator, click **Sync with Google Sheet** in the dashboard to establish the baseline. Edit only `Status` (H): `pending`, `fulfilled`, or `rejected`. Sync again or wait for daily maintenance.

Run the offline Apps Script fixture with `node --test google-apps-script/Code.test.cjs`.

See [CONTRIBUTING.md](CONTRIBUTING.md) and [SECURITY.md](SECURITY.md) for contributor and security details.
