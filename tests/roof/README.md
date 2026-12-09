# Ul'dah roof verification (offline)

From the repository root, with a .NET 10 SDK and the Lumina assemblies from a matching local Dalamud installation:

```sh
export DALAMUD_HOME="$HOME/.xlcore/dalamud/Hooks/dev"
dotnet run -c Release --project tests/roof/check.csproj -- "$HOME/.xlcore/ffxiv/game/sqpack"
```

Adjust both paths for your installation. No packages are downloaded, no game process is opened, and no plugin or game files are written. The project compiles the production reader sources, not mocks. Exit 0 means both territories passed; a missing prerequisite or failed check exits nonzero.

The harness looks up the territory BGs and the sample coordinates from the local `TerritoryType` and `Level` sheets. It builds a field centred the same way as the bridge, checks actual floor-height samples at named locations, and tests the same cells high above the city as per-floor negative controls. The Hall of Flames and the open street are separate Nald samples. The covered expectation is at least three of the five probes; the open expectation is zero. The histogram samples a 17×17-cell area at the *same* Y, so it describes the field, not the percentage of the city sheltered. Reported placement bounds are model **origins**, not geometry extents. This is an archive/geometry regression, not a test of collision floor acquisition, runtime visibility, or shader output.
