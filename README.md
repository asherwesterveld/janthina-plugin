# Jellyfin.Plugin.Janthina

Optional companion plugin for **Janthina** (`janthina.app`), targeting **Jellyfin 12.4 (.NET 10)**.

## Features
- **Capabilities discovery** (`GET /Janthina/capabilities`)
- **Per-user podcast sync** (`GET/POST /Janthina/podcasts/sync`) with LWW merging & tombstones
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

1. Open a Google Sheet and go to **Extensions → Apps Script**.
2. Paste the contents of [`google-apps-script/Code.gs`](google-apps-script/Code.gs) and optionally set `SECRET`.
3. Click **Deploy → New deployment → Web app** (**Execute as:** `Me`, **Who has access:** `Anyone`), then authorize and copy the Web App URL.
4. Paste the Web App URL (and optional secret) into **Jellyfin Dashboard → Plugins → Janthina**.
   - New, edited, and deleted requests from Janthina sync to the sheet automatically.
   - Change the `Status` column in the sheet (e.g. `pending` → `fulfilled`) and click **Sync with Google Sheet** in Janthina or Jellyfin Dashboard (or wait for the daily maintenance task) to pull updates back.
