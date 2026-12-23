{
  description = "Jellyfin.Plugin.Janthina - Companion plugin for Janthina (Jellyfin 12.4 / .NET 10)";
  inputs = {
    nixpkgs.url = "github:NixOS/nixpkgs/nixos-unstable";
    flake-utils.url = "github:numtide/flake-utils";
  };
  outputs =
    {
      self,
      nixpkgs,
      flake-utils,
    }:
    flake-utils.lib.eachDefaultSystem (
      system:
      let
        pkgs = import nixpkgs {
          inherit system;
        };
      in
      {
        devShells.default = pkgs.mkShell {
          DOTNET_CLI_TELEMETRY_OPTOUT = "1";
          buildInputs = [
            pkgs.dotnet-sdk_10
            pkgs.just
          ];
        };
      }
    );
}
