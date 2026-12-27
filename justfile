set shell := ["bash", "-euo", "pipefail", "-c"]

check:
    dotnet test -c Release

contract:
    diff -ru Jellyfin.Plugin.Janthina.Tests/Fixtures/contracts ../janthina-app/test/fixtures/contracts
    @YAML_VER=$(grep '^version:' build.yaml | head -n1 | sed 's/version: *"\?\([^"]*\)"\?/\1/' | tr -d '[:space:]'); \
    CSPROJ_VER=$(grep -oPm1 '(?<=<Version>)[^<]+' Jellyfin.Plugin.Janthina/Jellyfin.Plugin.Janthina.csproj); \
    if [ "$$YAML_VER" != "$$CSPROJ_VER" ]; then \
        echo "Version mismatch: build.yaml=$$YAML_VER csproj=$$CSPROJ_VER" >&2; exit 1; \
    fi; \
    echo "Plugin version aligned: $$YAML_VER"
    dotnet test -c Release --filter ContractFixtureTests
    cd ../janthina-app && nix develop --command flutter test test/plugin_contract_fixtures_test.dart
    node --test google-apps-script/Code.test.cjs

build:
    dotnet build -c Release

deploy:
    ./deploy-to-jellyfin.sh
