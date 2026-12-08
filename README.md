# mugishade bridge

**Requires:** Final Fantasy XIV with XIVLauncher and Dalamud API 15.

**Install:** Disable the old **Mugi XIV Capture** plugin if installed. Add this URL in `/xlsettings` → Experimental → Custom Plugin Repositories, then install **mugishade bridge** in `/xlplugins`:

```text
https://raw.githubusercontent.com/notmugi/mugishade-bridge/main/repo.json
```

**Build:** Set `DALAMUD_HOME` to the API 15 DLL directory. With a .NET 10-compatible SDK, .NET 10 targeting packs and Python 3:

```sh
dotnet build MugishadeBridge/MugishadeBridge.csproj -c Release
python3 package.py
```
