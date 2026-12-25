# Contributing to Jellyfin.Plugin.Janthina

Thanks for contributing! This plugin powers optional server-side features for [janthina-app](https://github.com/asherwesterveld/janthina-app).

## Setup & Testing

```bash
nix develop --command dotnet test -c Release
```

*(Without Nix, ensure .NET 10 SDK is installed and run `dotnet test -c Release`.)*

If you touch `google-apps-script/Code.gs`, also run:

```bash
node --test google-apps-script/Code.test.cjs
```

## Guidelines

- Keep all Jellyfin package references configured with `ExcludeAssets="runtime"`.
- Gate new endpoints behind the corresponding `Enable*` feature flag in plugin configuration.
- Use `TryGetUserId` to reject `Guid.Empty`, and mark admin-only endpoints with `[Authorize(Policy = "RequiresElevation")]`.
- Add xUnit tests in `Jellyfin.Plugin.Janthina.Tests` for every new endpoint, store method, or recommendation rule.
- Keep `AppSettings.toSyncedJson()` in `janthina-app` compatible with `/Janthina/preferences`.
