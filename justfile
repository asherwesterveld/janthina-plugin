set shell := ["bash", "-euo", "pipefail", "-c"]

check:
    dotnet test -c Release

build:
    dotnet build -c Release

deploy:
    ./deploy-to-jellyfin.sh
