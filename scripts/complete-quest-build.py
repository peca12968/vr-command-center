"""Publish the delivery receipt for the APK just produced by the Unity build."""
import argparse
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import tempfile
import zipfile

spec = importlib.util.spec_from_file_location('venue_release', Path(__file__).with_name('verify-venue-release.py'))
release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release)


def complete(apk, sdk, jdk):
    apk = apk.resolve(strict=True)
    source_path = apk.with_name('build-receipt.json')
    source_bytes = source_path.read_bytes()
    source = json.loads(source_bytes)
    game = release.identity(source, 'Android')
    release.require(apk.suffix.lower() == '.apk' and Path(source['outputPath']) == apk
                    and game.get('gameVersion'), 'Unity did not record this Quest build output')
    sha = release.digest(apk)
    release.require(sha == source.get('apkSha256'), 'Quest APK differs from the original Unity build output')
    meta, _, _ = release.inspect_quest(apk, sdk, jdk)
    release.require(meta['version'] == game['gameVersion'] and type(source.get('androidVersionCode')) is int
                    and meta['versionCode'] == source['androidVersionCode'], 'Unity and signed APK versions differ')
    result = {'artifact': apk.name, 'bytes': apk.stat().st_size, 'sha256': sha, 'source': source, **meta}
    output = apk.with_suffix('.receipt.json')
    temp = tempfile.NamedTemporaryFile(mode='w', encoding='utf-8', dir=apk.parent, delete=False)
    temporary = Path(temp.name)
    try:
        with temp:
            json.dump(result, temp, indent=2)
            temp.write('\n')
        release.require(sha == release.digest(apk) and source_path.read_bytes() == source_bytes,
                        'Quest build output changed during verification')
        os.replace(temporary, output)
    finally:
        temporary.unlink(missing_ok=True)
    return output


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ('apk', 'sdk', 'jdk'):
        parser.add_argument('--' + name, type=Path, required=True)
    args = parser.parse_args()
    try:
        print(complete(args.apk, args.sdk, args.jdk))
    except (OSError, ValueError, KeyError, TypeError, AttributeError, subprocess.SubprocessError, zipfile.BadZipFile) as error:
        parser.exit(1, f'Quest build receipt rejected: {error}\n')
