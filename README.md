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
