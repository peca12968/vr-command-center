"""Offline verification boundaries, independent of native or headset acceptance."""
import importlib.util
import hashlib
import json
import os
import shutil
import subprocess
from pathlib import Path
import struct
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile


spec = importlib.util.spec_from_file_location('venue_release', Path(__file__).resolve().parents[1] / 'scripts/verify-venue-release.py')
release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release)


class VenueReleaseTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name).resolve()
        self.control, self.server, self.player = (self.root / name for name in ('control', 'server', 'player'))
        self.source = {'schemaVersion': 1, 'target': 'StandaloneWindows64', 'sourceFingerprint': 'a' * 64,
                       'unityVersion': '6000.3.27f1', 'sceneNetworkId': 'GlobalObjectId_V1-2-scene',
                       'playerPrefabId': 'GlobalObjectId_V1-1-player'}
        publication = {'target': 'win-x64', 'apiVersion': '0.31.0', 'consoleVersion': '0.31.83',
                       'runtimeFrameworks': {'Microsoft.NETCore.App': '10.0.14'}}
        for name in ('Start-Control.exe', 'Runtime/VrCommand.Api.exe', 'Runtime/VrCommand.Api.dll'):
            self.write(self.control, name, 'fixture binary')
        self.write(self.control, 'Runtime/wwwroot/console/index.html', '控制台 v0.31.83 ·')
        self.write(self.control, 'publish-receipt.json', dict(publication, schemaVersion=1, baseCommit='b' * 40))
        self.manifest(self.control, 'control-package.json', dict(publication, schemaVersion=1))
        for name in ('VrCommand.exe', 'UnityPlayer.dll', 'VrCommand_Data/globalgamemanagers', 'build-receipt.json'):
            body = self.source if name.endswith('.json') else 'fixture game'
            self.write(self.player, name, body)
            self.write(self.server, 'Runtime/' + name, body)
        self.write(self.player, 'Launch-Player.exe', 'fixture launcher')
        self.write(self.server, 'Launch-Server.exe', 'fixture launcher')
        for folder in (self.player, self.server / 'Runtime'):
            data = folder / 'VrCommand_Data'
            self.write(data, 'UnitySubsystems/UnityOpenXR/UnitySubsystemsManifest.json',
                       {'libraryName': 'UnityOpenXR', 'displays': [{'id': 'OpenXR Display'}],
                        'inputs': [{'id': 'OpenXR Input'}]})
            assemblies = ['Unity.XR.Management.dll', 'Unity.XR.OpenXR.dll', 'VrCommand.Runtime.dll']
            self.write(data, 'ScriptingAssemblies.json', {'names': assemblies})
            for name in assemblies:
                self.write(data, 'Managed/' + name, 'fixture assembly')
            header = bytearray(256)
            header[:2] = b'MZ'
            struct.pack_into('<I', header, 60, 64)
            struct.pack_into('<4sH', header, 64, b'PE\0\0', 0x8664)
            struct.pack_into('<HHH', header, 84, 112, 0x2000, 0x20b)
            plugins = data / 'Plugins/x86_64'
            plugins.mkdir(parents=True)
            for name in ('UnityOpenXR.dll', 'openxr_loader.dll'):
                (plugins / name).write_bytes(header)
        self.index_game_packages()

    def index_game_packages(self):
        self.manifest(self.server, 'server-package.json', {'schemaVersion': 1, 'target': 'win-x64', 'build': self.source})
        self.manifest(self.player, 'player-package.json', {'version': 1, 'platform': 'Windows-x64', 'build': self.source})

    def write(self, folder, name, body):
        target = folder / name
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(json.dumps(body) if isinstance(body, dict) else body, encoding='utf-8')

    def manifest(self, folder, name, fields):
        rows = [{'path': file.relative_to(folder).as_posix(), 'bytes': file.stat().st_size, 'sha256': release.digest(file)}
                for file in sorted(folder.rglob('*')) if file.is_file() and file.name != name]
        self.write(folder, name, dict(fields, files=rows))

    def write_native_apk(self, apk, *, replacement=None, omit=None, extra=None,
                         compression=zipfile.ZIP_STORED, alignment=None):
        # Minimal structural ELF fixture. Each program header points to file-backed data.
        header = struct.pack('<16sHHIQQQIHHHHHH', b'\x7fELF\x02\x01\x01', 3, 183, 1, 0, 64, 0, 0, 64, 56, 2, 0, 0, 0)
        load = struct.pack('<IIQQQQQQ', 1, 5, 0, 0, 0, 192, 192, 4096)
        dynamic = struct.pack('<IIQQQQQQ', 2, 6, 176, 176, 176, 16, 16, 8)
        library = header + load + dynamic + bytes(16)
        with apk.open('wb') as raw, zipfile.ZipFile(raw, 'w') as archive:
            archive.writestr('assets/fixture', b'non-native file')
            for name in ('libmain.so', 'libunity.so', 'libil2cpp.so', 'libopenxr_loader.so', 'libUnityOpenXR.so',
                         'libUnityARFoundationMeta.so', 'lib_burst_generated.so'):
                if name != omit:
                    data = replacement(library) if name == 'libUnityOpenXR.so' and replacement is not None else library
                    entry = zipfile.ZipInfo(f'lib/arm64-v8a/{name}')
                    if alignment is not None:
                        padding = -(raw.tell() + 30 + len(entry.filename) + 4) % alignment
                        entry.extra = struct.pack('<HH', 0xcafe, padding) + bytes(padding)
                    archive.writestr(entry, data, compress_type=compression)
            if extra is not None:
                archive.writestr(extra, library)

    def test_same_windows_game_runtime_and_management_publication(self):
        identity, summary = release.verify_windows(self.control, self.server, self.player)
        self.assertEqual(identity, {key: self.source[key] for key in release.IDENTITY})
        self.assertEqual(summary['pairedGameFiles'], 11)
        self.assertEqual(summary['openXR']['inputId'], 'OpenXR Input')
        self.assertEqual(summary['openXR']['nativeX64Libraries'], ['UnityOpenXR.dll', 'openxr_loader.dll'])
        self.assertEqual(summary['consoleVersion'], '0.31.83')
        server_manifest = self.server / 'server-package.json'
        server_bytes = server_manifest.read_bytes()
        self.assertEqual(summary['serverManifestSha256'], hashlib.sha256(server_bytes).hexdigest())
        server_manifest.write_bytes(server_bytes + b'\n')
        _, server_repacked = release.verify_windows(self.control, self.server, self.player)
        self.assertEqual(server_repacked['playerManifestSha256'], summary['playerManifestSha256'])
        self.assertNotEqual(server_repacked['serverManifestSha256'], summary['serverManifestSha256'])
        manifest = self.player / 'player-package.json'
        original = manifest.read_bytes()
        self.assertEqual(summary['playerManifestSha256'], hashlib.sha256(original).hexdigest())
        manifest.write_bytes(original + b'\n')
        _, repackaged = release.verify_windows(self.control, self.server, self.player)
        self.assertEqual(repackaged['pairedGameFiles'], summary['pairedGameFiles'])
        self.assertNotEqual(repackaged['playerManifestSha256'], summary['playerManifestSha256'])

    def test_controller_profile_receipts_match_the_player_target(self):
        prefix = 'UnityEngine.XR.OpenXR.Features.Interactions.'
        touch = [prefix + 'OculusTouchControllerProfile', prefix + 'MetaQuestTouchPlusControllerProfile']
        vive = [prefix + 'HTCViveControllerProfile', 'VrCommand.Unity.ViveFocus3ControllerProfile']
        windows = dict(self.source, gameVersion='0.50.13', enabledInteractionProfiles=touch + vive)
        android = dict(windows, target='Android', enabledInteractionProfiles=touch)
        win_id = release.identity(windows, 'StandaloneWindows64')
        quest_id = release.identity(android, 'Android')
        release.require_matching_identity(win_id, quest_id, 'Builds differ')
        for declaration, target in ((windows, 'StandaloneWindows64'), (android, 'Android')):
            for invalid in ([], touch[:1], None, declaration['enabledInteractionProfiles'] + touch, [42]):
                with self.subTest(target=target, profiles=invalid), self.assertRaisesRegex(ValueError, 'interaction profiles'):
                    release.identity(dict(declaration, enabledInteractionProfiles=invalid), target)
        with self.assertRaisesRegex(ValueError, 'interaction profiles'):
            release.identity(dict(android, enabledInteractionProfiles=touch + vive), 'Android')
        with self.assertRaisesRegex(ValueError, 'gameVersion'):
            release.require_matching_identity(win_id, dict(quest_id, gameVersion='0.50.12'), 'Builds differ')
        with self.assertRaisesRegex(ValueError, 'gameVersion'):
            release.require_matching_identity(win_id, release.identity(self.source, 'StandaloneWindows64'), 'Builds differ')

    def test_identical_packages_with_invalid_openxr_components_are_rejected(self):
        for relative, body, message in (
            ('Plugins/x86_64/openxr_loader.dll', b'MZ', 'Windows x64 OpenXR DLL'),
            ('ScriptingAssemblies.json', b'{"names":[]}', 'XR scripting assembly'),
            ('UnitySubsystems/UnityOpenXR/UnitySubsystemsManifest.json',
             b'{"libraryName":"UnityOpenXR","displays":[]}', 'OpenXR Display'),
        ):
            paths = [folder / 'VrCommand_Data' / relative for folder in (self.player, self.server / 'Runtime')]
            original = paths[0].read_bytes()
            for path in paths:
                path.write_bytes(body)
            self.index_game_packages()
            with self.subTest(file=relative), self.assertRaisesRegex(ValueError, message):
                release.verify_windows(self.control, self.server, self.player)
            for path in paths:
                path.write_bytes(original)

    def fixture_guard(self):
        dirs = {'control': self.control, 'server': self.server, 'player': self.player}
        return {'launchers': {name: release.digest(dirs[role] / name) for role, name in release.LAUNCHERS.items()},
                'scriptSha256': release.digest(Path(release.__file__).with_name('check-windows-firewall-notifications.ps1'))}

    @unittest.skipUnless(os.name == 'nt' and shutil.which('pwsh'), 'Uses the Windows Framework compiler and PowerShell 7')
    def test_field_kit_checks_the_named_resource_in_each_actual_launcher(self):
        compiler = Path(os.environ['WINDIR']) / 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
        if not compiler.is_file():
            self.skipTest('Framework compiler not installed')
        source = self.root / 'Main.cs'
        source.write_text('class MainClass { static void Main() {} }')
        resource = Path(release.__file__).with_name('check-windows-firewall-notifications.ps1')
        stale = self.root / 'stale.ps1'
        stale.write_bytes(b'!' + resource.read_bytes()[1:])
        folders = [self.control, self.server, self.player]
        def compile_image(output, script):
            subprocess.run([str(compiler), '/nologo', '/target:winexe', '/out:' + str(output),
                            '/resource:' + str(script) + ',FirewallPreflight.ps1', str(source)], check=True)
        for folder, name in zip(folders, release.LAUNCHERS.values()):
            compile_image(folder / name, resource)
        self.assertEqual(release.embedded_firewall(*folders), self.fixture_guard())
        for folder, name in zip(folders, release.LAUNCHERS.values()):
            image = folder / name
            original = image.read_bytes()
            compile_image(image, stale)
            with self.subTest(image=name), self.assertRaisesRegex(ValueError, 'Outdated embedded firewall check'):
                release.embedded_firewall(*folders)
            image.write_bytes(original)

    @patch.object(release, 'embedded_firewall')
    def test_field_kit_binds_exact_files_and_publishes_only_once(self, guard):
        guard.return_value = self.fixture_guard()
        game, windows = release.verify_windows(self.control, self.server, self.player)
        apk = self.root / 'sample.apk'
        self.write_native_apk(apk)
        receipt = apk.with_suffix('.receipt.json')
        self.write(self.root, receipt.name, {'artifact': apk.name})
        report = {'windows': windows, 'game': game, 'quest': {'sha256': release.digest(apk),
                  'receiptSha256': release.digest(receipt)}}
        destination = self.root / 'delivery.zip'
        def package():
            release.write_field_kit(destination, self.control, self.server, self.player, apk, report)

        for path in [self.control / 'control-package.json', self.server / 'Runtime/VrCommand.exe', receipt, apk]:
            original = path.read_bytes()
            path.write_bytes(original + b'\n')
            with self.subTest(path=path), self.assertRaisesRegex(ValueError, 'changed before field kit'):
                package()
            self.assertFalse(destination.exists())
            path.write_bytes(original)
        guard.return_value['launchers']['Launch-Server.exe'] = '0' * 64
        with self.assertRaisesRegex(ValueError, 'launcher differs'):
            package()
        self.assertFalse(destination.exists())
        guard.return_value = self.fixture_guard()
        package()
        with zipfile.ZipFile(destination) as archive:
            self.assertEqual(json.loads(archive.read('venue-release.json')), report)
            self.assertEqual(archive.read('Quest/sample.apk'), apk.read_bytes())
            self.assertEqual(archive.read('scripts/check-windows-firewall-notifications.ps1'),
                             (Path(release.__file__).parent / 'check-windows-firewall-notifications.ps1').read_bytes())
            self.assertEqual(archive.read('scripts/check-lan-udp.ps1'),
                             Path(release.__file__).with_name('check-lan-udp.ps1').read_bytes())
            extracted = self.root / 'field'
            archive.extractall(extracted)
        scripts = extracted / 'scripts'
        for name in ('windows_firewall.py', 'analyze-world-journal.py', 'capture-quest-field-log.py', 'quest_adb.py',
                     'watch-room-environment.ps1'):
            self.assertEqual((scripts / name).read_bytes(), Path(release.__file__).with_name(name).read_bytes())
        capture = subprocess.run([sys.executable, '-E', '-s', '-B', str(scripts / 'capture-quest-field-log.py'), '--help'],
                                 cwd=self.root, capture_output=True, text=True, timeout=15)
        self.assertEqual(0, capture.returncode, capture.stderr)
        self.assertIn('--check-capture', capture.stdout)
        # Run from the installation, with no source checkout on the import path.
        for name in ('prepare-venue-network-plan.py', 'check-venue-udp-preflight.py', 'start-verified-venue.py',
                     'prepare-venue-field-manifest.py', 'prepare-venue-stages.py'):
            with self.subTest(entry=name):
                result = subprocess.run([sys.executable, '-I', '-B', str(scripts / name), '--help'],
                                        cwd=self.root, capture_output=True, text=True, timeout=15)
                self.assertEqual(0, result.returncode, result.stderr)
        before = release.digest(destination)
        with self.assertRaisesRegex(ValueError, 'new field kit ZIP path'):
            package()
        self.assertEqual(release.digest(destination), before)
        probe = self.root / 'probe.apk'
        probe.write_bytes(b'diagnostic fixture')
        optional_kit = self.root / 'with-probe.zip'
        with self.assertRaisesRegex(ValueError, 'changed before field kit'):
            release.write_field_kit(optional_kit, self.control, self.server, self.player, apk, report, probe=probe)
        self.assertFalse(optional_kit.exists())
        with patch.object(release.quest_probe, 'APK_SHA256', release.digest(probe)):
            release.write_field_kit(optional_kit, self.control, self.server, self.player, apk, report, probe=probe)
        with zipfile.ZipFile(optional_kit) as archive:
            self.assertEqual(archive.read('Quest/Diagnostics/' + release.quest_probe.APK_NAME), probe.read_bytes())
            for name in ('install-quest-udp-probe.py', 'probe-quest-udp.py', 'probe-quest-venue.py', 'quest_adb.py'):
                self.assertEqual(archive.read('scripts/' + name), Path(release.__file__).with_name(name).read_bytes())

    @patch.object(release, 'embedded_firewall')
    def test_optional_simulator_uses_its_checked_manifest_and_guarded_mock(self, guard):
        guard.return_value = self.fixture_guard()
        tool = release.hardware_package
        folder = self.root / 'hardware'
        for name in [*tool.FILES, 'example.json', 'README.txt']:
            self.write(folder, name, 'fixture')
        for name in [*tool.MOCK_FIREWALL_FILES, tool.MOCK_IPC_FILE, 'mock-device.py']:
            source = 'hardware-mock-peer.py' if name == 'mock-device.py' else name
            shutil.copyfile(Path(release.__file__).with_name(source), folder / name)
        manifest = {'schemaVersion': 1, 'mode': 'OfflineAndLiveSimulation', 'toolVersion': tool.VERSION,
                    'files': {p.name: {'bytes': p.stat().st_size, 'sha256': release.digest(p)} for p in folder.iterdir()}}
        manifest_file = folder / 'hardware-package.json'
        self.write(folder, manifest_file.name, manifest)
        proof = release.verify_hardware(folder)
        self.assertEqual(proof['manifestSha256'], release.digest(manifest_file))
        self.assertEqual(proof['files'], 11)
        game, windows = release.verify_windows(self.control, self.server, self.player)
        apk = self.root / 'sample.apk'
        self.write_native_apk(apk)
        receipt = apk.with_suffix('.receipt.json')
        self.write(self.root, receipt.name, {'artifact': apk.name})
        report = {'windows': windows, 'game': game, 'hardwareSimulator': proof,
                  'quest': {'sha256': release.digest(apk), 'receiptSha256': release.digest(receipt)}}
        kit = self.root / 'with-simulator.zip'
        release.write_field_kit(kit, self.control, self.server, self.player, apk, report, folder)
        with zipfile.ZipFile(kit) as archive:
            entries = {name.removeprefix('VRCommand-HardwareSimulator/') for name in archive.namelist()
                       if name.startswith('VRCommand-HardwareSimulator/')}
            self.assertEqual(entries, {*manifest['files'], manifest_file.name})
            self.assertEqual(json.loads(archive.read('venue-release.json'))['hardwareSimulator'], proof)
        peer = folder / 'mock-device.py'
        peer.write_bytes(b'changed')
        refused = self.root / 'changed-simulator.zip'
        with self.assertRaisesRegex(ValueError, 'File changed before field kit'):
            release.write_field_kit(refused, self.control, self.server, self.player, apk, report, folder)
        self.assertFalse(refused.exists())
        with self.assertRaisesRegex(ValueError, 'integrity mismatch'):
            release.verify_hardware(folder)
        manifest['files'][peer.name] = {'bytes': peer.stat().st_size, 'sha256': release.digest(peer)}
        self.write(folder, manifest_file.name, manifest)
        with self.assertRaisesRegex(ValueError, 'different mock device entry point'):
            release.verify_hardware(folder)

    @unittest.skipUnless(shutil.which('pwsh'), 'PowerShell is required for the field workstation check')
    def test_workstation_checks_the_selected_copy_against_the_delivery_digest(self):
        kit = self.root / 'kit.zip'
        with zipfile.ZipFile(kit, 'w') as archive:
            archive.writestr('VRCommand-Player/Data/Player.bin', b'original')
            archive.writestr('Quest/game.apk', b'other role')
        local = self.root / 'installed'
        self.write(local, 'Data/Player.bin', 'original')
        script = Path(release.__file__).with_name('check-field-install.ps1')
        expected = release.digest(kit)

        def run(digest=expected):
            return subprocess.run(['pwsh', '-NoProfile', '-NonInteractive', '-File', str(script),
                                   '-Role', 'Player', '-InstallDirectory', str(local), '-Archive', str(kit),
                                   '-ArchiveSha256', digest], capture_output=True, encoding='utf-8', timeout=30)

        ok = run()
        self.assertEqual(ok.returncode, 0, ok.stderr)
        self.assertEqual(json.loads(ok.stdout), {'verified': True, 'scope': 'installed-files', 'role': 'Player',
                                               'files': 1, 'archiveSha256': expected})
        def rejected(message, digest=expected):
            result = run(digest)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn(message, result.stderr)
            self.assertFalse(result.stdout.strip())
        rejected('Archive SHA-256 differs', '0' * 64)
        self.write(local, 'extra.txt', 'unexpected')
        rejected('Unexpected package file')
        (local / 'extra.txt').unlink()
        self.write(local, 'Data/Player.bin', 'modified')
        rejected('Package file content differs')
        (local / 'Data/Player.bin').unlink()
        rejected('Missing package file')

    def test_individually_valid_player_with_replaced_runtime_is_not_a_pair(self):
        self.write(self.player, 'VrCommand.exe', 'different but manifest-consistent game')
        self.manifest(self.player, 'player-package.json', {'version': 1, 'platform': 'Windows-x64', 'build': self.source})
        with self.assertRaisesRegex(ValueError, r'runtime files differ \(1\): VrCommand\.exe'):
            release.verify_windows(self.control, self.server, self.player)

    def test_windows_build_mismatch_lists_only_changed_identity_fields(self):
        different = dict(self.source, sourceFingerprint='c' * 64, playerPrefabId='GlobalObjectId_V1-1-other')
        self.write(self.player, 'build-receipt.json', different)
        self.manifest(self.player, 'player-package.json', {'version': 1, 'platform': 'Windows-x64', 'build': different})
        with self.assertRaisesRegex(ValueError, r'differs: sourceFingerprint, playerPrefabId$'):
            release.verify_windows(self.control, self.server, self.player)

    def test_player_with_unlisted_files_is_rejected(self):
        self.write(self.player, 'unlisted.json', {})
        with self.assertRaisesRegex(ValueError, 'unlisted files'):
            release.verify_windows(self.control, self.server, self.player)

    def test_player_manifest_replacement_during_verification_is_rejected(self):
        verify = release.player_package.verify

        def replace_after_verifying(folder, *, manifest_bytes):
            checked = verify(folder, manifest_bytes=manifest_bytes)
            (folder / 'player-package.json').write_bytes(manifest_bytes + b'\n')
            return checked

        with patch.object(release.player_package, 'verify', side_effect=replace_after_verifying):
            with self.assertRaisesRegex(ValueError, 'manifest changed during verification'):
                release.verify_windows(self.control, self.server, self.player)

    def test_server_manifest_replacement_during_verification_is_rejected(self):
        verify = release.server_package.verify

        def replace_after_verifying(folder, *, manifest_bytes):
            checked = verify(folder, manifest_bytes=manifest_bytes)
            (folder / 'server-package.json').write_bytes(manifest_bytes + b'\n')
            return checked

        with patch.object(release.server_package, 'verify', side_effect=replace_after_verifying):
            with self.assertRaisesRegex(ValueError, 'server manifest changed during verification'):
                release.verify_windows(self.control, self.server, self.player)

    def test_quest_uses_original_receipt_bytes_and_build_identity(self):
        apk = self.root / 'game.apk'
        self.write_native_apk(apk)
        receipt = {'artifact': apk.name, 'bytes': apk.stat().st_size, 'sha256': release.digest(apk),
                   'version': '0.49.0', 'versionCode': 63, 'architecture': 'arm64-v8a',
                   'source': dict(self.source, target='Android')}
        self.write(self.root, 'game.receipt.json', receipt)
        game = release.identity(self.source, 'StandaloneWindows64')
        with self.assertRaisesRegex(ValueError, r'build source or network identity differs: sourceFingerprint$'):
            release.verify_quest(apk, self.root, self.root, dict(game, sourceFingerprint='b' * 64))
        apk.write_bytes(b'wrong APK')
        with self.assertRaisesRegex(ValueError, 'original release receipt'):
            release.verify_quest(apk, self.root, self.root, game)

    def test_verified_quest_metadata_must_match_fields_in_original_receipt(self):
        apk = self.root / 'game.apk'
        self.write_native_apk(apk)
        for name in ('build-tools/36.0.0/aapt2', 'build-tools/36.0.0/aapt2.exe', 'build-tools/36.0.0/lib/apksigner.jar', 'bin/java', 'bin/java.exe'):
            self.write(self.root, name, 'fixture')
        meta = {'applicationId': release.QUEST_APP, 'version': '0.49.0', 'versionCode': 63, 'architecture': 'arm64-v8a',
                'minSdk': 32, 'targetSdk': 35, 'signatureV2': True, 'signerSha256': 'e' * 64}
        receipt = {'artifact': apk.name, 'bytes': apk.stat().st_size, 'sha256': release.digest(apk),
                   'source': dict(self.source, target='Android'), 'version': meta['version'],
                   'versionCode': meta['versionCode'], 'architecture': meta['architecture']}
        game = release.identity(self.source, 'StandaloneWindows64')
        with (patch.object(release.subprocess, 'run', **{'return_value.stdout': b''}),
              patch.object(release, 'quest_metadata', return_value=meta),
              patch.object(release, 'quest_manifest_metadata', return_value={'immersiveLauncher': True, 'extractNativeLibs': True})):
            for accepted in (receipt, dict(receipt, **meta)):
                self.write(self.root, 'game.receipt.json', accepted)
                result = release.verify_quest(apk, self.root, self.root, game)
                self.assertEqual(result['signerSha256'], 'e' * 64)
                self.assertTrue(result['androidManifest']['immersiveLauncher'])
                self.assertEqual(result['nativeLibraries']['arm64ElfLibrariesVerified'], 7)
                self.assertNotIn('buildEnabledInteractionProfiles', result)
            for field, value in [('signerSha256', 'f' * 64), ('signatureV2', 1), ('minSdk', 31),
                                 ('targetSdk', 34), ('applicationId', 'com.example.other')]:
                with self.subTest(field=field), self.assertRaisesRegex(ValueError, f'Quest APK {field} differs'):
                    self.write(self.root, 'game.receipt.json', {**receipt, **meta, field: value})
                    release.verify_quest(apk, self.root, self.root, game)

            touch = ['UnityEngine.XR.OpenXR.Features.Interactions.' + name for name in
                     ('MetaQuestTouchPlusControllerProfile', 'OculusTouchControllerProfile')]
            modern_meta = dict(meta, version='0.50.13', versionCode=78)
            modern_receipt = dict(receipt, version=modern_meta['version'], versionCode=78)
            with patch.object(release, 'quest_metadata', return_value=modern_meta):
                self.write(self.root, 'game.receipt.json', modern_receipt)
                with self.assertRaisesRegex(ValueError, 'OpenXR build receipts'):
                    release.verify_quest(apk, self.root, self.root, game)
                modern_receipt['source'] = dict(receipt['source'], gameVersion=modern_meta['version'],
                                                enabledInteractionProfiles=touch, apkSha256=receipt['sha256'], androidVersionCode=78)
                self.write(self.root, 'game.receipt.json', modern_receipt)
                result = release.verify_quest(apk, self.root, self.root, dict(game, gameVersion=modern_meta['version']))
                self.assertEqual(result['buildEnabledInteractionProfiles'], touch)
                for changes in ({'apkSha256': None}, {'androidVersionCode': 77}, {'androidVersionCode': 78.0}):
                    with self.subTest(changes=changes), self.assertRaisesRegex(ValueError, 'original Unity build output'):
                        bad_source = dict(modern_receipt['source'], **changes)
                        self.write(self.root, 'game.receipt.json', dict(modern_receipt, source=bad_source))
                        release.verify_quest(apk, self.root, self.root, dict(game, gameVersion=modern_meta['version']))

            original_native_check = release.quest_native_libraries

            def replace_apk(*args, **kwargs):
                result = original_native_check(*args, **kwargs)
                apk.write_bytes(b'replaced after verification')
                return result

            self.write(self.root, 'game.receipt.json', receipt)
            with patch.object(release, 'quest_native_libraries', side_effect=replace_apk), \
                    self.assertRaisesRegex(ValueError, 'changed during verification'):
                release.verify_quest(apk, self.root, self.root, game)

    def test_publish_quest_receipt_preserves_previous_on_failed_or_changed_build(self):
        publisher = release.local_module('complete-quest-build')
        apk = self.root / 'game.apk'
        self.write_native_apk(apk)
        profiles = ['UnityEngine.XR.OpenXR.Features.Interactions.' + name for name in
                    ('MetaQuestTouchPlusControllerProfile', 'OculusTouchControllerProfile')]
        source = dict(self.source, target='Android', outputPath=str(apk), gameVersion='0.50.13',
                      androidVersionCode=78, apkSha256=release.digest(apk), enabledInteractionProfiles=profiles)
        meta = {'version': '0.50.13', 'versionCode': 78, 'signerSha256': 'b' * 64, 'architecture': 'arm64-v8a',
                'signatureV2': True, 'minSdk': 32, 'targetSdk': 35, 'applicationId': release.QUEST_APP}
        self.write(self.root, 'build-receipt.json', source)
        with patch.object(publisher.release, 'inspect_quest', return_value=(meta, {}, {})) as inspect:
            output = publisher.complete(apk, self.root, self.root)
            original = output.read_bytes()
            self.assertEqual(json.loads(original), dict(meta, source=source, sha256=source['apkSha256'],
                                                        artifact=apk.name, bytes=apk.stat().st_size))
            game = dict(release.identity(self.source, 'StandaloneWindows64'), gameVersion='0.50.13')
            verified = publisher.release.verify_quest(apk, self.root, self.root, game)
            self.assertEqual(verified['buildEnabledInteractionProfiles'], profiles)
            self.assertEqual(verified['receiptSha256'], hashlib.sha256(original).hexdigest())
            for changes in ({'androidVersionCode': 79}, {'apkSha256': 'c' * 64}, {'outputPath': 'other.apk'},
                            {'enabledInteractionProfiles': []}):
                with self.subTest(changes=changes), self.assertRaises(ValueError):
                    self.write(self.root, 'build-receipt.json', dict(source, **changes))
                    publisher.complete(apk, self.root, self.root)
                self.assertEqual(output.read_bytes(), original)
            self.write(self.root, 'build-receipt.json', source)

            def replace_apk(*_):
                apk.write_bytes(b'next build')
                return meta, {}, {}

            inspect.side_effect = replace_apk
            with self.assertRaisesRegex(ValueError, 'changed during verification'):
                publisher.complete(apk, self.root, self.root)
            self.assertEqual(output.read_bytes(), original)

    def test_native_abi_is_checked_against_library_contents(self):
        apk = self.root / 'game.apk'
        cases = (
            ({'replacement': lambda data: data[:18] + struct.pack('<H', 62) + data[20:]}, 'ARM64 ELF shared object'),
            ({'replacement': lambda data: data[:16] + struct.pack('<H', 2) + data[18:]}, 'ELF shared object'),
            ({'replacement': lambda data: data[:63]}, 'ARM64 ELF shared object'),
            ({'replacement': lambda data: data[:120]}, 'invalid ELF program headers'),
            ({'replacement': lambda data: data[:-1]}, 'invalid ELF program headers'),
            ({'replacement': lambda data: data[:120] + bytes(4) + data[124:]}, 'invalid ELF program headers'),
            ({'omit': 'libUnityARFoundationMeta.so'}, r'missing required native libraries: libUnityARFoundationMeta\.so'),
            ({'extra': 'lib/x86_64/libExtra.so'}, 'outside its ARM64 ABI directory'),
        )
        for options, diagnostic in cases:
            with self.subTest(options=options):
                self.write_native_apk(apk, **options)
                with self.assertRaisesRegex(ValueError, diagnostic):
                    release.quest_native_libraries(apk, extract_native_libs=True)
        with self.assertWarnsRegex(UserWarning, 'Duplicate name'):
            self.write_native_apk(apk, extra='lib/arm64-v8a/libUnityOpenXR.so')
        with self.assertRaisesRegex(ValueError, 'duplicate native library'):
            release.quest_native_libraries(apk, extract_native_libs=True)

    def test_native_libraries_match_extraction_or_direct_loading(self):
        apk = self.root / 'game.apk'
        self.write_native_apk(apk, compression=zipfile.ZIP_DEFLATED)
        self.assertEqual(release.quest_native_libraries(apk, extract_native_libs=True)['arm64ElfLibrariesVerified'], 7)
        with self.assertRaisesRegex(ValueError, 'directly loaded native library is compressed'):
            release.quest_native_libraries(apk, extract_native_libs=False)

        self.write_native_apk(apk)
        with self.assertRaisesRegex(ValueError, 'not aligned to 4 KiB'):
            release.quest_native_libraries(apk, extract_native_libs=False)
        for alignment in (4096, 16384):
            with self.subTest(alignment=alignment):
                self.write_native_apk(apk, alignment=alignment)
                summary = release.quest_native_libraries(apk, extract_native_libs=False)
                self.assertEqual(summary['arm64ElfLibrariesVerified'], 7)
                self.assertEqual(summary['directLoadAlignmentBytes'], 4096)

        with zipfile.ZipFile(apk) as archive:
            offset = archive.getinfo('lib/arm64-v8a/libmain.so').header_offset
        with apk.open('r+b') as data:
            data.seek(offset + 8)
            data.write(struct.pack('<H', zipfile.ZIP_DEFLATED))
        with self.assertRaisesRegex(ValueError, 'invalid local ZIP header'):
            release.quest_native_libraries(apk, extract_native_libs=False)

    def test_quest_metadata_accepts_arm64_and_verified_v2_only(self):
        badging = ("package: name='com.vrcommand.quest' versionCode='63' versionName='0.49.0'\n"
                   "minSdkVersion:'32'\ntargetSdkVersion:'35'\napplication-debuggable\nnative-code: 'arm64-v8a'\n")
        signing = ('Verified using v2 scheme (APK Signature Scheme v2): true\n'
                   f"Signer #1 certificate SHA-256 digest: {'e' * 64}\n")
        result = release.quest_metadata(badging, signing)
        self.assertEqual((result['versionCode'], result['signerSha256']), (63, 'e' * 64))
        for altered in (badging.replace('arm64-v8a', 'x86'), badging.replace('32', '31'),
                        badging.replace('com.vrcommand.quest', 'com.vrcommand.udpprobe'),
                        badging.replace('application-debuggable', '')):
            with self.subTest(badging=altered), self.assertRaises(ValueError):
                release.quest_metadata(altered, signing)
        with self.assertRaisesRegex(ValueError, 'v2 signature'):
            release.quest_metadata(badging, signing.replace('true', 'false'))

    def test_compiled_quest_manifest_requires_the_same_vr_launcher_and_mr_declarations(self):
        badging = "launchable-activity: name='com.vrcommand.quest.PlayerActivity'  label='' icon=''\n"
        tree = '''N: android=http://schemas.android.com/apk/res/android (line=1)
  E: manifest (line=1)
    E: uses-feature (line=3)
      A: android:name="android.hardware.vr.headtracking"
      A: android:required=true
      A: android:version=1
    E: uses-feature (line=6)
      A: android:name="com.oculus.feature.PASSTHROUGH"
    E: uses-permission (line=8)
      A: android:name="android.permission.INTERNET"
    E: application (line=10)
      E: meta-data (line=11)
        A: android:name="com.oculus.supportedDevices"
        A: android:value="quest2|eureka|quest3s" (Raw: "quest2|eureka|quest3s")
      E: activity (line=14)
        A: http://schemas.android.com/apk/res/android:name(0x01010003)=".PlayerActivity" (Raw: ".PlayerActivity")
        A: android:exported=true
        E: intent-filter (line=16)
          E: category (line=17)
            A: android:name="android.intent.category.LAUNCHER"
          E: action (line=19)
            A: android:name="android.intent.action.MAIN"
          E: category (line=21)
            A: android:name="com.oculus.intent.category.VR"
'''
        summary = release.quest_manifest_metadata(badging, tree)
        self.assertEqual(summary['launchActivity'], 'com.vrcommand.quest.PlayerActivity')
        self.assertEqual(summary['quest3DeviceIdentifier'], 'eureka')
        self.assertTrue(summary['extractNativeLibs'])
        direct = tree.replace('    E: application (line=10)', '    E: application (line=10)\n      A: android:extractNativeLibs=false')
        self.assertFalse(release.quest_manifest_metadata(badging, direct)['extractNativeLibs'])
        self.assertEqual(release.quest_manifest_metadata(badging, tree.replace('eureka', 'quest3'))['quest3DeviceIdentifier'], 'quest3')
        split_vr_filter = tree.replace('          E: category (line=21)', '        E: intent-filter (line=21)\n          E: category (line=22)')
        for candidate, error in (
            (split_vr_filter, 'single MAIN filter'),
            (tree.replace('com.oculus.intent.category.VR', 'com.oculus.intent.category.2D'), 'Meta VR categories'),
            (tree.replace('android:exported=true', 'android:exported=false'), 'enabled and exported'),
            (tree.replace('android:required=true', 'android:required=false'), 'version 1 head tracking'),
            (tree.replace('quest2|eureka|quest3s', 'quest2|quest3s'), 'declare Quest 3 support'),
            (tree.replace('com.oculus.feature.PASSTHROUGH', 'com.oculus.feature.OTHER'), 'passthrough feature declaration'),
            (tree.replace('android.permission.INTERNET', 'android.permission.ACCESS_NETWORK_STATE'), 'Internet permission'),
            (direct.replace('extractNativeLibs=false', 'extractNativeLibs=@0x7f010024'), 'readable extractNativeLibs'),
        ):
            with self.subTest(error=error), self.assertRaisesRegex(ValueError, error):
                release.quest_manifest_metadata(badging, candidate)
