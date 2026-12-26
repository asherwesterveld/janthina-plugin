set shell := ["bash", "-euo", "pipefail", "-c"]

check:
    dotnet test -c Release

contract:
    dotnet test -c Release --filter ContractFixtureTests
    cd ../janthina-app && nix develop --command flutter test test/plugin_contract_fixtures_test.dart

build:
    dotnet build -c Release

deploy:
    ./deploy-to-jellyfin.sh
