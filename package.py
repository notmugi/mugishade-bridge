"""Package a Release build from the repository root; do not upload anything."""
import json
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile

plugin = 'MugishadeBridge'
build = Path(plugin, 'bin/Release/net10.0-windows')
manifest = build / f'{plugin}.json'
if manifest.read_bytes() != Path(plugin, manifest.name).read_bytes():
    raise SystemExit('Manifest changed; rebuild Release first.')
entry = json.loads(manifest.read_bytes())
url = 'https://raw.githubusercontent.com/notmugi/mugishade-bridge/main/latest.zip'
files = [build / f'{plugin}.dll', manifest, Path('LICENSE'), Path('NOTICE')]
with ZipFile('latest.zip', 'w', ZIP_DEFLATED) as archive:
    for path in files:
        archive.write(path, path.name)
entry.update(TestingAssemblyVersion=entry['AssemblyVersion'],
             TestingDalamudApiLevel=entry['DalamudApiLevel'], IsHide=False,
             IsTestingExclusive=False, DownloadCount=0, DownloadLinkInstall=url,
             DownloadLinkTesting=url, DownloadLinkUpdate=url)
Path('repo.json').write_text(json.dumps([entry], indent=2) + '\n', encoding='utf-8')
