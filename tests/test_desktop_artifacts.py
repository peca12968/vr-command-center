"""Actual concurrent observation reads and Windows writer-lease copy fencing."""
import ctypes
from ctypes import wintypes
from contextlib import redirect_stderr
import importlib.util
import io
import json
import os
from pathlib import Path
import runpy
import sys
import tempfile
import threading
import time
from types import SimpleNamespace
import unittest
from unittest.mock import call, patch

ROOT=Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'scripts'))
spec=importlib.util.spec_from_file_location('artifact_venue',ROOT/'scripts/start-desktop-venue.py')
venue=importlib.util.module_from_spec(spec);spec.loader.exec_module(venue)


class ArtifactTests(unittest.TestCase):
    def directory(self):return tempfile.TemporaryDirectory(prefix='vr-artifacts-')
    def guard(self,path):
        self.assertEqual(path.parent,Path(tempfile.gettempdir()).resolve());self.assertTrue(path.name.startswith('vr-artifacts-'))

    def test_packaged_api_uses_the_approved_program_and_its_original_assembly(self):
        with self.directory() as temporary:
            root = Path(temporary).resolve()
            exe = root / 'VrCommand.Api.exe'
            dll = root / 'VrCommand.Api.dll'
            exe.touch()
            args = SimpleNamespace(api_exe=exe)
            with self.assertRaisesRegex(ValueError, 'alongside VrCommand.Api.dll'):
                venue.api_command(args)
            dll.touch()
            self.assertEqual(([str(exe)], root, dll), venue.api_command(args))

    def test_api_preflight_uses_the_program_that_will_listen(self):
        from local_api import checked_api_command
        from windows_firewall import WindowsFirewallLaunchError

        with self.directory() as temporary:
            root = Path(temporary).resolve()
            exe = root / 'VrCommand.Api.exe'
            dll = root / 'VrCommand.Api.dll'
            dotnet = root / 'dotnet.exe'
            for file in (exe, dll, dotnet):
                file.touch()
            with (patch('local_api.shutil.which', return_value=str(dotnet)),
                  patch('windows_firewall.require_silent_windows_launch') as check):
                check.side_effect = WindowsFirewallLaunchError('Blocked API host')
                with self.assertRaisesRegex(WindowsFirewallLaunchError, 'Blocked API host'):
                    checked_api_command(SimpleNamespace(api_dll=dll))
                check.assert_called_once_with(str(dotnet))

                check.reset_mock(side_effect=True)
                self.assertEqual(([str(exe)], root, dll), checked_api_command(SimpleNamespace(api_exe=exe)))
                check.assert_called_once_with(str(exe))

    @unittest.skipUnless(os.name == 'nt', 'Windows launch preflight')
    def test_blocked_relay_checks_the_actual_python_process_and_stops_validation(self):
        firewall_spec = importlib.util.spec_from_file_location('windows_firewall', ROOT / 'scripts/windows_firewall.py')
        windows_firewall = importlib.util.module_from_spec(firewall_spec)
        firewall_spec.loader.exec_module(windows_firewall)

        def check(program):
            if program == sys.executable:
                raise windows_firewall.WindowsFirewallLaunchError('Blocked relay')

        args = SimpleNamespace(player_exe=Path(sys.executable))
        with (patch.dict(sys.modules, windows_firewall=windows_firewall),
              patch.object(venue, 'api_command'), patch.object(venue.subprocess, 'run') as run,
              patch.object(windows_firewall, 'require_silent_windows_launch', side_effect=check) as verify):
            with self.assertRaisesRegex(windows_firewall.WindowsFirewallLaunchError, 'Blocked relay'):
                venue.verify_player(args, python_listener=True)
            self.assertEqual(verify.call_args_list, [call(args.player_exe), call(sys.executable)])
            run.assert_not_called()

    @unittest.skipUnless(os.name == 'nt', 'Windows launch preflight')
    def test_diagnostic_commands_reject_a_blocked_relay_before_creating_the_venue(self):
        from windows_firewall import WindowsFirewallLaunchError

        cases = (
            ('check-desktop-journal-recovery', lambda script: (script.fixture.vm, script.fixture, 'SealVenue'),
             ['--before-build', 'before', '--after-build', 'after']),
            ('check-desktop-pose-trace', lambda script: (script.venue_module, script, 'TraceVenue'), []),
            ('check-pose-continuity', lambda script: (script.multi.vm, script.multi, 'DiagnosticVenue'), []),
        )
        with self.directory() as temporary:
            player = Path(temporary) / 'VrCommand.exe'
            player.touch()

            def check(program):
                if program == sys.executable:
                    raise WindowsFirewallLaunchError('Blocked Python listener')

            for name, fixture, options in cases:
                with self.subTest(command=name):
                    spec = importlib.util.spec_from_file_location(name, ROOT / 'scripts' / (name + '.py'))
                    script = importlib.util.module_from_spec(spec)
                    spec.loader.exec_module(script)
                    verifier, owner, factory_name = fixture(script)
                    arguments = [name, '--runtime-root', temporary, '--player-exe', str(player),
                                 '--api-dll', str(Path(temporary) / 'VrCommand.Api.dll'), *options]
                    with (patch.object(sys, 'argv', arguments), patch.object(verifier, 'api_command'),
                          patch.object(owner, factory_name) as factory,
                          patch('windows_firewall.require_silent_windows_launch', side_effect=check) as verify,
                          redirect_stderr(io.StringIO()) as stderr):
                        with self.assertRaises(SystemExit) as stopped:
                            script.main()
                    self.assertEqual(stopped.exception.code, 2)
                    self.assertIn('Blocked Python listener', stderr.getvalue())
                    self.assertEqual(verify.call_args_list, [call(player), call(sys.executable)])
                    factory.assert_not_called()

    @unittest.skipUnless(os.name == 'nt', 'Windows native fixture entry points')
    def test_fixture_runtime_defaults_to_artifacts_and_honors_an_explicit_root(self):
        cases = (
            ('start-desktop-venue.py', 'desktop-venue'),
            ('smoke-unity-player.py', 'unity-player-smoke'),
        )
        for script, family in cases:
            for option in (None, '--runtime-on-artifact-drive', '--runtime-root'):
                with self.subTest(script=script, option=option), self.directory() as temporary:
                    root = Path(temporary).resolve()
                    self.guard(root)
                    player = root / 'VrCommand.exe'
                    player.touch()
                    custom = root / 'separate-runtime'
                    local_app_data = root / 'local-app-data'
                    args = [script, '--player-exe', str(player)]
                    if option:
                        args.append(option)
                    if option == '--runtime-root':
                        args.append(str(custom))

                    # Stop at the first socket so the real CLI and storage setup
                    # run without a listener, API process, or Unity player.
                    with (patch.dict(os.environ, LOCALAPPDATA=str(local_app_data)),
                          patch.object(sys, 'argv', args),
                          patch('windows_firewall.require_silent_windows_launch'),
                          patch('local_api.checked_api_command', return_value=([], root, player)),
                          patch('socket.socket', side_effect=RuntimeError('offline test stops before networking'))):
                        with self.assertRaisesRegex(RuntimeError, 'offline test stops before networking'):
                            if family == 'desktop-venue':
                                with patch.object(venue, 'ROOT', root), patch.object(venue, 'verify_player'):
                                    venue.main()
                            else:
                                script_copy = root / 'scripts' / script
                                script_copy.parent.mkdir()
                                script_copy.write_bytes((ROOT / 'scripts' / script).read_bytes())
                                runpy.run_path(str(script_copy), run_name='__main__')

                    self.assertFalse(local_app_data.exists())
                    run, = (root / 'artifacts' / family).iterdir()
                    self.assertTrue((run / 'keys.json').is_file())
                    if option == '--runtime-root':
                        self.assertTrue((custom / run.name).is_dir())
                    else:
                        self.assertFalse(custom.exists())

    def test_concurrent_reader_sees_only_complete_json_and_no_temporary_files_remain(self):
        with self.directory() as temporary:
            root=Path(temporary).resolve();self.guard(root);path=root/'status.json';venue.atomic_json(path,{'sequence':0})
            stop=threading.Event();started=threading.Event();errors=[];seen=[]
            def reader():
                while not stop.is_set():
                    try:seen.append(venue.read_json(path)['sequence']);started.set()
                    except Exception as error:errors.append(type(error).__name__)
            child=threading.Thread(target=reader);child.start()
            try:
                self.assertTrue(started.wait(5))
                for sequence in range(1,31):venue.atomic_json(path,{'sequence':sequence,'padding':'x'*8192})
            finally:stop.set();child.join(timeout=5)
            self.assertFalse(child.is_alive());self.assertEqual(errors,[]);self.assertTrue(seen)
            self.assertEqual(json.loads(path.read_text())['sequence'],30);self.assertEqual([p.name for p in root.iterdir()],['status.json'])

    def test_snapshot_never_overwrites_existing_forensic_copy_or_recurses_into_source(self):
        with self.directory() as temporary:
            root=Path(temporary).resolve();self.guard(root);source=root/'source';source.mkdir();(source/'data.bin').write_bytes(b'original')
            destination=root/'snapshot';destination.mkdir();(destination/'witness').write_text('keep')
            with self.assertRaises(FileExistsError):venue.snapshot_runtime(source,destination)
            self.assertEqual((destination/'witness').read_text(),'keep')
            with self.assertRaises(ValueError):venue.snapshot_runtime(source,source/'nested')

    def test_persistently_malformed_json_is_not_hidden_by_sharing_retry(self):
        with self.directory() as temporary:
            root=Path(temporary).resolve();self.guard(root);path=root/'corrupt.json';path.write_text('{broken')
            with self.assertRaises(json.JSONDecodeError):venue.read_json(path)

    def test_venue_artifact_path_cannot_escape_its_owned_run_directory(self):
        with self.directory() as temporary:
            root=Path(temporary).resolve();self.guard(root);owner=object.__new__(venue.Venue);owner.directory=root
            with self.assertRaises(ValueError):owner.save('../outside.json',{'invalid':True})
            self.assertEqual(list(root.iterdir()),[])

    @unittest.skipUnless(os.name=='nt','Actual Windows exclusive file sharing test')
    def test_snapshot_waits_for_an_owned_exclusive_writer_lease_before_first_copy(self):
        with self.directory() as temporary:
            root=Path(temporary).resolve();self.guard(root);source=root/'source';(source/'missions').mkdir(parents=True)
            lease=source/'missions/.library-writer.lock';lease.write_bytes(b'');(source/'payload.bin').write_bytes(b'closed data')
            api=ctypes.WinDLL('kernel32',use_last_error=True)
            api.CreateFileW.argtypes=[wintypes.LPCWSTR,wintypes.DWORD,wintypes.DWORD,ctypes.c_void_p,wintypes.DWORD,wintypes.DWORD,wintypes.HANDLE]
            api.CreateFileW.restype=wintypes.HANDLE;api.CloseHandle.argtypes=[wintypes.HANDLE];api.CloseHandle.restype=wintypes.BOOL
            handle=api.CreateFileW(str(lease),0x80000000,0,None,3,0,None)
            self.assertNotIn(handle,(None,ctypes.c_void_p(-1).value))
            def release():time.sleep(.2);api.CloseHandle(handle)
            writer=threading.Thread(target=release);writer.start();started=time.monotonic()
            try:venue.snapshot_runtime(source,root/'snapshot')
            finally:writer.join(timeout=5)
            self.assertGreaterEqual(time.monotonic()-started,.15)
            self.assertEqual((root/'snapshot/payload.bin').read_bytes(),b'closed data');self.assertTrue((root/'snapshot/missions/.library-writer.lock').exists())


if __name__=='__main__':unittest.main()
