"""Refresh the checked-in offline repair catalog from an official runtime zip and a clean publish.
Usage: python bootstrap/refresh-runtime-catalog.py official-releases.json runtime.zip clean-publish-dir
Does not download, install, launch or delete anything. Review/check in the updated pins together.
"""
import hashlib
import json
import sys
from pathlib import Path
from zipfile import ZipFile


def main(metadata, archive, publish):
    config = json.loads((publish / 'LauncherVI.runtimeconfig.json').read_text(encoding='utf-8-sig'))
    version, = [x['version'] for x in config['runtimeOptions']['includedFrameworks'] if x['name'] == 'Microsoft.NETCore.App']
    url = f'https://builds.dotnet.microsoft.com/dotnet/Runtime/{version}/dotnet-runtime-{version}-win-x64.zip'
    entries = json.loads(metadata.read_text(encoding='utf-8-sig'))['releases']
    checksums = {f['hash'].lower() for release in entries for f in release['runtime']['files'] if release['runtime']['version'] == version and f['url'] == url and f['rid'] == 'win-x64'}
    digest = hashlib.sha512(archive.read_bytes()).hexdigest()
    if checksums != {digest}:
        raise ValueError('ZIP does not match its official release metadata')
    files = {}
    with ZipFile(archive) as z:
        for key in z.namelist():
            parts = key.split('/')
            if len(parts) != 4 or parts[:2] not in (['shared', 'Microsoft.NETCore.App'], ['host', 'fxr']) or parts[2] != version:
                continue
            name = parts[-1]
            if not name or not (publish / name).is_file():
                continue
            h = hashlib.sha256(z.read(key)).hexdigest()
            if name in files or hashlib.sha256((publish / name).read_bytes()).hexdigest() != h:
                raise ValueError(f'Package and reference differ: {name}')
            files[name] = h
    if not {'coreclr.dll', 'clrjit.dll', 'System.Private.CoreLib.dll', 'hostfxr.dll', 'hostpolicy.dll'} <= files.keys():
        raise ValueError('Not an app-local x64 runtime')
    root = Path(__file__).resolve().parent
    (root / 'LauncherVI.runtime-files').write_bytes(''.join(f'{files[k]}  {k}\n' for k in sorted(files)).encode('ascii'))
    source = json.dumps(dict(version=version, url=url, sha512=digest), indent=2) + '\n'
    (root / 'LauncherVI.runtime-source.json').write_bytes(source.encode('ascii'))
    print(f'{len(files)} files pinned for {version}')


if __name__ == '__main__':
    main(*(Path(arg) for arg in sys.argv[1:]))
