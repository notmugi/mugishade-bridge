# mugishade bridge

**Requires:** Final Fantasy XIV with XIVLauncher and Dalamud API 15.

**Install:** Add this URL in `/xlsettings` → Experimental → Custom Plugin Repositories, then install **mugishade bridge** in `/xlplugins`:

```text
https://raw.githubusercontent.com/notmugi/mugishade-bridge/main/repo.json
```

**0.1.2 — Dialogue focus:** During cutscenes the bridge matches the Talk box name to a visible character, publishes the eye/head point and its camera-forward distance, and clears both speaker and autofocus when there is no match. Look for `DoF: dialogue speaker acquired` / `released autofocus` in the Dalamud log. This is speaker tracking, not Lightwarden’s multi-subject focus director.

**0.1.1:** Reports when the in-game HUD is hidden so [Mugishade addon64](https://github.com/notmugi/Mugishade-addon64/releases/latest) can keep ordinary effects running without drawing them over visible UI. No new settings.

**Build:** Set `DALAMUD_HOME` to the API 15 DLL directory. With a .NET 10-compatible SDK, .NET 10 targeting packs and Python 3:

```sh
dotnet build MugishadeBridge/MugishadeBridge.csproj -c Release
python3 package.py
```
