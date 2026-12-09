# mugishade bridge

**Requires:** Final Fantasy XIV with XIVLauncher and Dalamud API 15.

**Install:** Add this URL in `/xlsettings` → Experimental → Custom Plugin Repositories, then install **mugishade bridge** in `/xlplugins`:

```text
https://raw.githubusercontent.com/notmugi/mugishade-bridge/main/repo.json
```

**0.1.5.0 — Ground mist:** With the matching add-on, ground mist uses collision floors and per-floor roof coverage to distinguish sheltered areas from open streets. The bridge also shares direct and ambient lighting colors for fog tinting. **Calculate fog roof coverage** is on by default; turn it off in the bridge settings to skip shelter calculations.

**0.1.4 — Ability wakes:** Update the bridge in `/xlplugins` using the repository above. With the [matching add-on](https://github.com/notmugi/Mugishade-addon64/releases/latest) and its locally built shader cache, recent player action paths help distinguish visible ability effects inside scenery volumes. A cast alone does not move fog. Routine focus and terrain status messages have been removed; capture warnings remain.

**0.1.3 — Cutscene focus:** Uses Lightwarden’s scene reader and focus director to select a subject and publish its focus distance, aperture, UV and shot size separately from the dialogue speaker. Needs a valid camera/lens; the optional GPU tile-depth map is not supplied by Mugishade, so depth-only occlusion and prop decisions are unavailable. MugiDOF retains its own blur and manual focus controls.

**0.1.1:** Reports when the in-game HUD is hidden so [Mugishade addon64](https://github.com/notmugi/Mugishade-addon64/releases/latest) can keep ordinary effects running without drawing them over visible UI. No new settings.

**Build:** Set `DALAMUD_HOME` to the API 15 DLL directory. With a .NET 10-compatible SDK, .NET 10 targeting packs and Python 3:

```sh
dotnet build MugishadeBridge/MugishadeBridge.csproj -c Release
python3 package.py
```

**Terrain regression tests** (no game or Dalamud installation required):

```sh
dotnet run --project tests/terrain/check.csproj -c Release
```

**Roof regression:** See [the offline Ul’dah roof check](tests/roof/README.md) for prerequisites and the test command.
