import json
import os
from pathlib import Path
import select
import shutil
import socket
import subprocess
import sys
import tempfile
from threading import Thread
import unittest


SCRIPT = Path(__file__).resolve().parents[1] / 'scripts/check-quest-usb.ps1'
sys.path.insert(0, str(SCRIPT.parent))
USB_ROOT = r'USB\VID_2833&PID_5011\fixture-serial'
USB_PORTABLE = r'USB\VID_2833&PID_5011&MI_00\generated&0&0000'
USB_ADB = r'USB\VID_2833&PID_5011&MI_04\generated&0&0004'
ADB_DESCRIPTOR = r'USB\Class_ff&SubClass_42&Prot_01'

PNP_FIXTURE = r'''
$fixture = $env:VR_QUEST_USB_FIXTURE | ConvertFrom-Json
function Get-PnpDevice([switch]$PresentOnly, [string]$ErrorAction) {
    if (-not $PresentOnly -or $fixture.pnpUnavailable) { throw 'Unobservable PnP fixture.' }
    $fixture.nodes
}
function Get-PnpDeviceProperty([string]$InstanceId, [string]$KeyName, [string]$ErrorAction) {
    $node = $fixture.nodes | Where-Object InstanceId -EQ $InstanceId
    if ($KeyName -eq 'DEVPKEY_Device_CompatibleIds') { [pscustomobject]@{ Data = $node.descriptors } }
    elseif ($KeyName -eq 'DEVPKEY_Device_ProblemCode') { [pscustomobject]@{ Data = $node.problem } }
    elseif ($KeyName -eq 'DEVPKEY_Device_Parent') { [pscustomobject]@{ Data = $node.parent } }
    else { throw 'Unexpected device property request.' }
}
'''


def node(instance, descriptors, *, kind='USB', problem=0, parent=None):
    return dict(InstanceId=instance, Class=kind, descriptors=descriptors, problem=problem, parent=parent)


def adb_reply(text):
    payload = text.encode('ascii')
    return f'OKAY{len(payload):04x}'.encode('ascii') + payload


@unittest.skipUnless(shutil.which('pwsh'), 'PowerShell is required')
class QuestUsbTests(unittest.TestCase):
    def diagnose(self, nodes, reply, *, unobservable=False, seats=None):
        from windows_firewall import WindowsFirewallLaunchError, require_silent_windows_launch

        requests = []
        local_socket = os.name == 'nt' and os.environ.get('VR_COMMAND_UNATTENDED') == '1'
        if os.name == 'nt' and not local_socket:
            try:
                require_silent_windows_launch(sys.executable)
            except WindowsFirewallLaunchError:
                local_socket = True
        family = 1 if local_socket else socket.AF_INET
        with tempfile.TemporaryDirectory() as directory, socket.socket(family, socket.SOCK_STREAM) as server:
            options = {}
            if local_socket:
                from windows_ipc_api import accept_unix, bind_unix, unix_address
                address = Path(directory).resolve() / 'adb.sock'
                bind_unix(server, unix_address(address))
                options['VR_QUEST_USB_SOCKET'] = str(address)
            else:
                server.bind(('127.0.0.1', 0))
                options['VR_QUEST_USB_PORT'] = str(server.getsockname()[1])
            if reply is not None:
                server.listen(1)
                server.settimeout(8)

                def serve():
                    if not select.select([server], [], [], 8)[0]:
                        return
                    connection = accept_unix(server) if local_socket else server.accept()[0]
                    with connection as client, client.makefile('rb') as stream:
                        client.settimeout(3)
                        size = stream.read(4)
                        requests.append(size + stream.read(int(size, 16)))
                        for start in range(0, len(reply), 3):
                            client.sendall(reply[start:start + 3])

                worker = Thread(target=serve, daemon=True)
                worker.start()
            command = PNP_FIXTURE + '\n& $env:VR_QUEST_USB_SCRIPT -AdbServerPort ([int]$env:VR_QUEST_USB_PORT)'
            if seats:
                command = PNP_FIXTURE + '''
. $env:VR_QUEST_USB_SCRIPT
Write-QuestUsbReport (Get-QuestUsbReport (Read-ExistingAdbInventory ([int]$env:VR_QUEST_USB_PORT)) $fixture.seats.Count $fixture.seats)
'''
            if local_socket:
                command = PNP_FIXTURE + '''
. $env:VR_QUEST_USB_SCRIPT
$socket = [Net.Sockets.Socket]::new('Unix', 'Stream', 'Unspecified')
try {
    try {
        $socket.Connect([Net.Sockets.UnixDomainSocketEndPoint]::new($env:VR_QUEST_USB_SOCKET))
        $stream = [Net.Sockets.NetworkStream]::new($socket)
        try { $inventory = Read-AdbInventoryStream $stream } finally { $stream.Dispose() }
    } catch [Net.Sockets.SocketException] { $inventory = @{ Status = 'unreachable'; Entries = @{}; Unidentified = 0 } }
    Write-QuestUsbReport (Get-QuestUsbReport $inventory $fixture.seats.Count $fixture.seats)
} finally { $socket.Dispose() }
'''
            result = subprocess.run(['pwsh', '-NoProfile', '-NonInteractive', '-Command', command],
                                    env={**os.environ, **options, 'VR_QUEST_USB_SCRIPT': str(SCRIPT),
                                         'VR_QUEST_USB_FIXTURE': json.dumps(dict(nodes=nodes, pnpUnavailable=unobservable, seats=seats))},
                                    capture_output=True, encoding='utf-8', timeout=12)
            if reply is not None:
                worker.join(timeout=4)
                self.assertFalse(worker.is_alive())
                self.assertEqual(requests, [b'000ehost:devices-l'])
        self.assertEqual(result.returncode, 0, result.stderr)
        for value in ('fixture-serial', 'generated&', '172.16.1.87', 'ADB INTERNAL MESSAGE'):
            self.assertNotIn(value, result.stdout + result.stderr)
        return json.loads(result.stdout)

    def test_mtp_and_unrelated_adb_do_not_count_as_meta_debugging(self):
        root = node(USB_ROOT, [r'USB\COMPOSITE'])
        mtp = node(USB_PORTABLE, [r'USB\MS_COMP_MTP'], kind='WPD')
        other = node(r'USB\VID_1234&PID_5678\other', [ADB_DESCRIPTOR])
        reply = adb_reply('172.16.1.87:5555\tdevice product:other model:Other\n')
        result = self.diagnose([root, mtp, other], reply)
        self.assertEqual(result['status'], 'meta-usb-without-adb-interface')
        self.assertEqual(result['windows'], dict(observed=True, metaUsbNodes=2, portableMediaInterfaces=1, adbInterfaces=0,
                                                adbInterfacesWithProblems=0, unknownInterfaceDescriptors=0, unknownAdbDriverStates=0))
        self.assertEqual(result['adb']['unmatchedEntries'], 1)
        self.assertEqual(result['status'], self.diagnose([root, mtp], None)['status'])

    def test_model_hints_are_bound_to_unique_connected_usb_seats(self):
        seats = [dict(roomId=r, seat=s, serial=f'fixture-serial{r}{s}') for r in range(1, 6) for s in range(1, 6)]
        nodes = [node(USB_ROOT + item['serial'][-2:], [ADB_DESCRIPTOR]) for item in seats]
        observations = {
            (1, 2): 'device model:Quest_3S', (2, 5): 'device model:Quest_3 model:Quest_3',
            (3, 3): 'device', (4, 4): 'unauthorized model:Quest_3', (5, 1): 'device model:',
            (5, 2): 'device model:PRIVATE-LABEL', (5, 5): 'device model:Quest_3',
        }
        rows = [f"{row['serial']} {observations.get((row['roomId'], row['seat']), 'device model:Quest_3')} transport_id:{i}"
                for i, row in enumerate(seats, 1)]
        rows.extend(['172.16.1.87:5555 device model:Quest_3 transport_id:26',
                     '(no serial number) unauthorized transport_id:25'])
        report = self.diagnose(nodes, adb_reply('\n'.join(rows) + '\n'), seats=seats)
        counts = report['adb']['connectedModelHints']
        self.assertEqual(counts, {'quest-3': 18, 'other-model': 2, 'unknown': 3})
        self.assertEqual(report['mapped']['connected'], 23)
        by_seat = {(s['roomId'], s['seat']): s for s in report['mapped']['seats']}
        for seat, metadata in observations.items():
            expected = 'other-model' if seat in [(1, 2), (5, 2)] else None
            self.assertEqual(by_seat[seat].get('modelHint'), expected, metadata)
        self.assertEqual(by_seat[1, 1]['modelHint'], 'quest-3')
        self.assertEqual(by_seat[5, 5]['state'], 'transport-ambiguous')
        self.assertNotIn('PRIVATE-LABEL', json.dumps(report))

    def test_correlates_usb_states_and_never_counts_duplicate_rows_as_ready(self):
        nodes = [node(USB_ROOT, [r'USB\COMPOSITE']), node(USB_ADB, [ADB_DESCRIPTOR])]
        for state in ('device', 'unauthorized', 'offline', 'bootloader'):
            with self.subTest(state=state):
                reply = adb_reply(f'{"FIXTURE-SERIAL":<22} {state} usb:2-3 transport_id:4\n172.16.1.87:5555\tdevice\n'
                                  f'{"(no serial number)":<22} no permissions transport_id:12\n')
                result = self.diagnose(nodes, reply)
                expected = state if state != 'bootloader' else 'other'
                self.assertEqual(result['status'], 'adb-usb-' + expected)
                self.assertEqual(result['adb']['matchingMetaUsb'][expected], 1)
                self.assertEqual(result['adb']['unmatchedEntries'], 2)
        duplicate = adb_reply('fixture-serial\tdevice\nFIXTURE-SERIAL\tdevice\n')
        self.assertEqual(self.diagnose(nodes, duplicate)['status'], 'adb-usb-other')
        second = node(r'USB\VID_2833&PID_5346\another', [ADB_DESCRIPTOR])
        mixed = adb_reply('fixture-serial device\nanother unauthorized\n')
        self.assertEqual(self.diagnose([*nodes, second], mixed)['status'], 'adb-usb-mixed-states')

    def test_distinguishes_driver_error_server_error_and_unknown_usb_evidence(self):
        root = node(USB_ROOT, [r'USB\COMPOSITE'])
        interface = node(USB_ADB, [r'USB\COMPAT_VID_2833&Class_ff&SubClass_42&Prot_01'], problem=None)
        ready = adb_reply('')
        unavailable = self.diagnose([root, interface], None)
        self.assertEqual(unavailable['status'], 'adb-server-inventory-unavailable')
        self.assertEqual(unavailable['adb']['server'], 'unreachable')
        self.assertEqual(unavailable['windows']['unknownAdbDriverStates'], 1)
        invalid = self.diagnose([root, interface], b'OKAYzzzzADB INTERNAL MESSAGE')
        self.assertEqual(invalid['adb']['server'], 'invalid-response')
        self.assertEqual(self.diagnose([root, interface], ready)['status'], 'adb-usb-transport-unmatched')
        self.assertEqual(self.diagnose([root, dict(interface, problem=28)], ready)['status'], 'adb-usb-driver-problem')
        self.assertEqual(self.diagnose([root, dict(interface, descriptors=[])], ready)['status'], 'meta-usb-interface-descriptors-incomplete')
        self.assertEqual(self.diagnose([], ready)['status'], 'meta-usb-not-enumerated')
        self.assertEqual(self.diagnose([], ready, unobservable=True)['status'], 'windows-usb-inventory-unavailable')

    def test_mapped_alias_must_match_the_case_used_by_adb_for_deployment(self):
        seats = [dict(roomId=room, seat=seat, serial=f'fixture-serial{room}{seat}')
                 for room in range(1, 6) for seat in range(1, 6)]
        nodes = [node(USB_ROOT.upper() + row['serial'][-2:], [ADB_DESCRIPTOR]) for row in seats]
        rows = ''.join(f"{row['serial']} device transport_id:{i}\n" for i, row in enumerate(seats, 1))
        seats[-1]['serial'] = seats[-1]['serial'].upper()
        report = self.diagnose(nodes, adb_reply(rows), seats=seats)
        self.assertTrue(report['group']['allExpectedInDeviceState'])
        self.assertEqual(report['mapped']['seats'][-1], dict(roomId=5, seat=5, state='adb-serial-case-mismatch'))
        self.assertEqual(report['mapped']['connected'], 24)
        self.assertFalse(report['mapped']['allInDeviceState'])
        seats[-1]['serial'] = seats[-1]['serial'].lower()
        corrected = self.diagnose(nodes, adb_reply(rows), seats=seats)
        self.assertTrue(corrected['mapped']['allInDeviceState'])
        self.assertEqual(corrected['mapped']['connected'], 25)

    def test_only_a_unique_usable_transport_counts_as_connected(self):
        nodes = [node(USB_ROOT, [ADB_DESCRIPTOR])]
        for fields, other, state in [
                ('', '', 'transport-unavailable'),
                ('transport_id:9223372036854775808', '', 'transport-unavailable'),
                ('transport_id:4 transport_id:5', '', 'transport-unavailable'),
                ('transport_id:4', '(no serial number) no permissions transport_id:4', 'transport-ambiguous'),
                ('transport_id:4', 'unassigned offline transport_id:4 transport_id:7', 'transport-ambiguous'),
                ('transport_id:9223372036854775807', 'unassigned device transport_id:7', 'device')]:
            with self.subTest(fields=fields, other=other):
                report = self.diagnose(nodes, adb_reply(f'fixture-serial device {fields}\n{other}\n'))
                self.assertEqual(report['status'], 'adb-usb-' + state)
                self.assertEqual(report['adb']['matchingMetaUsb']['device'], int(state == 'device'))


@unittest.skipUnless(shutil.which('pwsh'), 'PowerShell is required')
class QuestUsbGroupTests(unittest.TestCase):
    def snapshot(self, roots, entries, expected, *, server='reachable', unobservable=False, seats=None, nodes=None, models=None, strict=False):
        if nodes is None:
            nodes = [node(root, [ADB_DESCRIPTOR]) for root in roots] + [node(USB_PORTABLE, ['USB\\MS_COMP_MTP'])]
        fixture = dict(nodes=nodes, pnpUnavailable=unobservable, expected=expected, strict=strict,
                       inventory=dict(Status=server, Entries=entries, Unidentified=0), seats=seats)
        if models is not None:
            fixture['inventory']['ModelHints'] = models
        command = PNP_FIXTURE + '''
. $env:VR_QUEST_USB_SCRIPT
$inventory = ($env:VR_QUEST_USB_FIXTURE | ConvertFrom-Json -AsHashtable).inventory
$report = Get-QuestUsbReport $inventory $fixture.expected $fixture.seats -RequireQuest3ModelHint:$fixture.strict
Write-QuestUsbReport $report
Write-QuestUsbReport $report -Summary
'''
        result = subprocess.run(['pwsh', '-NoProfile', '-NonInteractive', '-Command', command],
                                env={**os.environ, 'VR_QUEST_USB_SCRIPT': str(SCRIPT), 'VR_QUEST_USB_FIXTURE': json.dumps(fixture)},
                                capture_output=True, encoding='utf-8', timeout=15, check=True)
        self.assertNotIn('fixture-serial', result.stdout.lower())
        self.assertNotIn('generated&', result.stdout)
        self.assertNotIn('172.16.1.87', result.stdout)
        snapshot, summary = result.stdout.split('\n', 1)
        return json.loads(snapshot), summary

    def test_unmapped_quest3_count_requires_exact_usb_count_state_and_model(self):
        ids = [f'fixture-serial{i}' for i in range(25)]
        roots = [USB_ROOT + str(i) for i in range(25)]
        states = dict.fromkeys(ids, 'device')
        models = dict.fromkeys(ids, 'quest-3')
        wireless = '172.16.1.87:5555'
        for expected, last_model, last_state, server, verdict in [
            (25, 'quest-3', 'device', 'reachable', True),
            (24, 'quest-3', 'device', 'reachable', False),
            (25, 'other-model', 'device', 'reachable', False),
            (25, None, 'device', 'reachable', False),
            (25, 'quest-3', 'unauthorized', 'reachable', False),
            (25, None, None, 'unreachable', None),
        ]:
            with self.subTest(expected=expected, model=last_model, state=last_state, server=server):
                hints = {**models, wireless: 'quest-3'}
                if last_model:
                    hints[ids[-1]] = last_model
                else:
                    del hints[ids[-1]]
                entries = {**states, ids[-1]: last_state, wireless: 'device'} if last_state else {}
                report, summary = self.snapshot(roots, entries, expected, models=hints, server=server, strict=True)
                self.assertIs(report['group']['allExpectedQuest3ModelHints'], verdict)
                self.assertEqual('每台的 ADB 型號提示均為 Quest 3' in summary, verdict is True)
                self.assertEqual('無法核對本批 Quest 3' in summary, verdict is None)

    def test_count_entry_returns_nonzero_without_usb_roots_but_snapshot_remains_readable(self):
        for option, code in [('-CheckQuest3Count', 1), ('-ExpectedDevices', 0)]:
            cmd = PNP_FIXTURE + f'\n& $env:VR_QUEST_USB_SCRIPT {option} 1\nexit $LASTEXITCODE'
            result = subprocess.run(['pwsh', '-NonInteractive', '-NoProfile', '-Command', cmd],
                                    env={**os.environ, 'VR_QUEST_USB_SCRIPT': str(SCRIPT),
                                         'VR_QUEST_USB_FIXTURE': json.dumps({'nodes': []})},
                                    capture_output=True, encoding='utf-8', timeout=15)
            self.assertEqual(result.returncode, code, result.stderr)
            group = json.loads(result.stdout)['group']
            self.assertEqual('allExpectedQuest3ModelHints' in group, option == '-CheckQuest3Count')
            self.assertIsNot(group.get('allExpectedQuest3ModelHints'), True)

    def test_count_entry_returns_success_only_for_the_selected_batch(self):
        cmd = PNP_FIXTURE + '''
function Read-FixtureInventory([int]$Port) {
    if ($Port -ne 5037) { throw 'Unexpected inventory port' }
    ($env:VR_QUEST_USB_FIXTURE | ConvertFrom-Json -AsHashtable).inventory
}
Set-Alias Read-ExistingAdbInventory Read-FixtureInventory
& $env:VR_QUEST_USB_SCRIPT -CheckQuest3Count 1 -Summary
exit $LASTEXITCODE
'''
        for model, code in [('quest-3', 0), ('other-model', 1)]:
            fixture = dict(nodes=[node(USB_ROOT, [ADB_DESCRIPTOR])], inventory=dict(
                Status='reachable', Entries={'fixture-serial': 'device'}, ModelHints={'fixture-serial': model}, Unidentified=0))
            result = subprocess.run(['pwsh', '-NonInteractive', '-NoProfile', '-Command', cmd],
                                    env={**os.environ, 'VR_QUEST_USB_SCRIPT': str(SCRIPT),
                                         'VR_QUEST_USB_FIXTURE': json.dumps(fixture)},
                                    capture_output=True, encoding='utf-8', timeout=15)
            self.assertEqual(result.returncode, code, result.stderr)
            self.assertIn('每台的 ADB 型號提示均為 Quest 3' if code == 0 else '未通過', result.stdout)
            self.assertNotIn('fixture-serial', result.stdout)

    def test_summary_names_the_seat_with_a_different_headset(self):
        seats = [dict(roomId=i, seat=1, serial=f'fixture-serial{i}') for i in range(1, 4)]
        report, summary = self.snapshot([USB_ROOT + str(i) for i in range(1, 4)],
                                        {s['serial']: 'device' for s in seats}, 3, seats=seats,
                                        models={'fixture-serial1': 'quest-3', 'fixture-serial2': 'other-model'})
        self.assertTrue(report['group']['allExpectedInDeviceState'])
        self.assertIn('Quest 3 有 1 台、其他型號 1 台、無法辨識 1 台', summary)
        for room, message in [(1, 'ADB 型號提示為 Quest 3'), (2, 'ADB 回報其他型號'), (3, 'ADB 型號未確認')]:
            self.assertIn(f'第 {room} 房第 1 席：已連線（{message}', summary)

    def test_mapped_seats_report_only_their_own_usb_connection(self):
        seats = [dict(roomId=room, seat=seat, serial=f'fixture-serial{room}{seat}')
                 for room in range(1, 6) for seat in range(1, 6)]
        roots = [USB_ROOT + row['serial'][-2:] for row in seats]
        entries = {row['serial']: 'device' for row in seats}
        full, _ = self.snapshot(roots, entries, 0, seats=seats)
        self.assertEqual(full['mapped']['connected'], 25)
        self.assertIs(full['mapped']['allInDeviceState'], True)
        self.assertEqual(full['mapped']['seats'], [dict(roomId=s['roomId'], seat=s['seat'], state='device') for s in seats])
        entries.update({'fixture-serial11': 'unauthorized', 'fixture-serial12': 'offline', 'fixture-serial13': 'other'})
        del entries['fixture-serial14']
        # The unassigned, connected fifth-room device cannot fill a different missing seat.
        roots.pop(4)
        mapped, summary = self.snapshot(roots, entries, 0, seats=seats[:5])
        self.assertEqual([s['state'] for s in mapped['mapped']['seats']],
                         ['unauthorized', 'offline', 'other', 'adb-not-listed', 'usb-not-found'])
        self.assertEqual(mapped['mapped']['connected'], 0)
        self.assertIs(mapped['mapped']['allInDeviceState'], False)
        self.assertIn('第 1 房第 1 席：待頭盔授權', summary)

    def test_missing_transports_show_only_interfaces_observed_for_that_seat(self):
        seats = [dict(roomId=room, seat=1, serial=f'fixture-serial{room}') for room in range(1, 6)]
        roots = [USB_ROOT + str(room) for room in range(1, 6)]
        # Common product and interface IDs; only the Windows parent identifies each physical device.
        nodes = [node(USB_ADB, [ADB_DESCRIPTOR], parent=roots[1].lower(), problem=28),
                 node(USB_PORTABLE, [r'USB\MS_COMP_MTP'], parent=roots[0]),
                 node(USB_ADB + 'x', [ADB_DESCRIPTOR], parent=roots[2], problem=None),
                 node(USB_ADB + 'y', [ADB_DESCRIPTOR], parent=roots[3].replace('5011', '5346'), problem=28),
                 node(USB_ADB + 'z', [ADB_DESCRIPTOR], parent=None, problem=28),
                 *(node(root, [r'USB\COMPOSITE']) for root in roots[:4]), node(roots[4], [ADB_DESCRIPTOR])]
        for server, state in [('reachable', 'adb-not-listed'), ('unreachable', 'adb-inventory-unavailable')]:
            report, summary = self.snapshot([], {}, 0, nodes=nodes, seats=seats, server=server)
            rows = report['mapped']['seats']
            self.assertEqual([row['state'] for row in rows], [state] * 5)
            self.assertEqual([row.get('windowsEvidence') for row in rows], [
                ['portable-media'], ['adb-interface', 'adb-driver-problem'],
                ['adb-interface', 'adb-driver-state-unknown'], None, ['adb-interface']])
            self.assertIn('檔案傳輸介面', next(line for line in summary.splitlines() if '第 1 房第 1 席' in line))
            self.assertIn('驅動程式有問題', next(line for line in summary.splitlines() if '第 2 房第 1 席' in line))
            self.assertFalse(report['mapped']['allInDeviceState'])

    def test_driver_problem_codes_follow_the_interface_parent_and_keep_the_adb_state(self):
        seats = [dict(roomId=room, seat=1, serial=f'fixture-serial{room}') for room in range(1, 6)]
        roots = [USB_ROOT + str(room) for room in range(1, 6)]
        nodes = [node(root, [r'USB\COMPOSITE']) for root in roots]
        for i, (room, code) in enumerate([(2, 28), (1, 22), (2, 10), (2, 28), (3, 0), (4, 99), (5, None)]):
            nodes.append(node(USB_ADB + str(i), [ADB_DESCRIPTOR], parent=roots[room - 1], problem=code))
        nodes.append(node(USB_PORTABLE, [r'USB\MS_COMP_MTP'], parent=roots[2], problem=31))
        report, summary = self.snapshot([], {'fixture-serial1': 'offline'}, 5, nodes=nodes, seats=seats)
        self.assertEqual(report['windows']['adbProblemCodes'], [10, 22, 28, 99])
        self.assertEqual(report['windows']['adbInterfacesWithProblems'], 5)
        self.assertEqual([s.get('adbProblemCodes') for s in report['mapped']['seats']], [[22], [10, 28], None, [99], None])
        self.assertEqual(report['mapped']['seats'][0]['state'], 'offline')
        for room, message in [(1, '代碼 22（裝置已停用）'), (2, '代碼 10（裝置啟動失敗）、代碼 28（尚未安裝驅動程式）'), (4, '代碼 99')]:
            self.assertIn(message, next(line for line in summary.splitlines() if f'第 {room} 房第 1 席' in line))
        self.assertIn('1 個檔案傳輸介面、7 個 USB 偵錯介面', summary)

    def test_transport_problems_identify_the_two_affected_seats_in_a_full_venue(self):
        seats = [dict(roomId=room, seat=seat, serial=f'fixture-serial{room}{seat}')
                 for room in range(1, 6) for seat in range(1, 6)]
        entries = {row['serial']: 'device' for row in seats}
        entries.update({'fixture-serial31': 'transport-unavailable', 'fixture-serial55': 'transport-ambiguous'})
        roots = [USB_ROOT + row['serial'][-2:] for row in seats]
        report, summary = self.snapshot(roots, entries, 25, seats=seats)
        self.assertEqual(report['mapped']['connected'], 23)
        self.assertFalse(report['mapped']['allInDeviceState'])
        self.assertFalse(report['group']['allExpectedInDeviceState'])
        self.assertIn('第 3 房第 1 席：缺少可用的 ADB 連線編號', summary)
        self.assertIn('第 5 房第 5 席：ADB 連線編號重複', summary)

    def test_ambiguous_missing_and_wireless_seats(self):
        serials = ['fixture-serial1', 'FIXTURE-SERIAL1', 'fixture-serial', '172.16.1.87:5555', 'fixture-serial2']
        seats = [dict(roomId=1, seat=i, serial=s) for i, s in enumerate(serials, 1)]
        roots = [USB_ROOT, USB_ROOT.replace('5011', '5346'), USB_ROOT + '1', USB_ROOT + '2']
        for server, missing, last in [('unreachable', False, 'adb-inventory-unavailable'),
                                      ('reachable', True, 'usb-inventory-unavailable')]:
            report, _ = self.snapshot(roots, {}, 0, server=server, unobservable=missing, seats=seats)
            states = [s['state'] for s in report['mapped']['seats']]
            self.assertEqual(states, ['ambiguous-map', 'ambiguous-map', 'usb-inventory-unavailable' if missing else
                                      'ambiguous-usb', 'not-usb-serial', last])
            self.assertFalse(report['mapped']['allInDeviceState'])

    def test_model_requirement_at_deployment_entry_uses_only_mapped_seats(self):
        seats = [dict(roomId=r, seat=s, serial=f'fixture-serial{r}{s}') for r in range(1, 6) for s in range(1, 6)]
        ids = [row['serial'] for row in seats] + ['fixture-serial-spare']
        nodes = [node(USB_ROOT.replace('fixture-serial', serial), [ADB_DESCRIPTOR]) for serial in ids]
        with tempfile.TemporaryDirectory() as directory:
            folder = Path(directory)
            for name in ('deploy-quest.ps1', 'quest-adb-process.ps1'):
                shutil.copyfile(SCRIPT.with_name(name), folder / name)
            # Run the normal deployment entry with only the incoming device inventories replaced.
            (folder / SCRIPT.name).write_text(
                '. $env:VR_QUEST_USB_SCRIPT\nfunction Read-ExistingAdbInventory([int]$Port) {\n'
                '    ($env:VR_QUEST_USB_FIXTURE | ConvertFrom-Json -AsHashtable).inventory\n}\n', encoding='utf-8')
            device_map = folder / 'seats.json'
            device_map.write_text(json.dumps(dict(version=1, seats=seats)), encoding='utf-8')
            for room, strict, last_model, last_state, expected_exit in [
                (None, True, 'quest-3', 'device', 0), (None, True, 'other-model', 'device', 1),
                (None, True, None, 'device', 1), (None, True, 'quest-3', 'offline', 1),
                (None, False, 'other-model', 'device', 0),
                (1, True, 'quest-3', 'offline', 0), (5, True, 'quest-3', 'offline', 1),
                (5, True, 'other-model', 'device', 1), (5, False, 'other-model', 'device', 0),
            ]:
                with self.subTest(room=room, strict=strict, model=last_model, state=last_state):
                    states = dict.fromkeys(ids, 'device')
                    models = dict.fromkeys(ids, 'quest-3')
                    last = seats[-1]['serial']
                    states[last] = last_state
                    if last_model:
                        models[last] = last_model
                    else:
                        del models[last]
                    inventory = dict(Status='reachable', Entries=states, ModelHints=models, Unidentified=0)
                    cmd = PNP_FIXTURE + '\n& $env:VR_DEPLOY_SCRIPT -CheckSeatUsb -DeviceMap $env:VR_TEST_MAP'
                    if room:
                        cmd += f' -RoomId {room}'
                    if strict:
                        cmd += ' -RequireQuest3ModelHint'
                    result = subprocess.run(['pwsh', '-NonInteractive', '-NoProfile', '-Command', cmd + '\nexit $LASTEXITCODE'],
                                            env={**os.environ, 'VR_QUEST_USB_SCRIPT': str(SCRIPT),
                                                 'VR_DEPLOY_SCRIPT': str(folder / 'deploy-quest.ps1'), 'VR_TEST_MAP': str(device_map),
                                                 'VR_QUEST_USB_FIXTURE': json.dumps(dict(nodes=nodes, inventory=inventory))},
                                            capture_output=True, encoding='utf-8', timeout=15)
                    self.assertEqual(result.returncode, expected_exit, result.stderr)
                    self.assertNotIn('fixture-serial', result.stdout + result.stderr)
                    mapped = json.loads(result.stdout)['mapped']
                    self.assertEqual(mapped.get('roomId'), room)
                    wanted = [(row['roomId'], row['seat']) for row in seats if room is None or row['roomId'] == room]
                    self.assertEqual([(row['roomId'], row['seat']) for row in mapped['seats']], wanted)
                    affected = (5, 5) in wanted
                    self.assertEqual(mapped['allInDeviceState'], last_state == 'device' or not affected)
                    if strict:
                        self.assertEqual(mapped['modelCheck'], dict(
                            quest3=len(wanted) - int(expected_exit != 0), otherModel=int(affected and last_model == 'other-model'),
                            unknownModel=int(affected and last_model is None), unconnected=int(affected and last_state == 'offline'),
                            allQuest3=expected_exit == 0))
                    else:
                        self.assertNotIn('modelCheck', mapped)

    def test_deployment_entry_reads_existing_map_and_returns_incomplete(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'devices.json'
            rows = [dict(roomId=5, seat=2, serial='fixture-serial'), dict(roomId=1, seat=3, serial='fixture-serial3')]
            path.write_text(json.dumps(dict(version=1, seats=rows)), encoding='utf-8')
            cmd = PNP_FIXTURE + '\n& $env:VR_DEPLOY_SCRIPT -CheckSeatUsb -DeviceMap $env:VR_TEST_MAP\nexit $LASTEXITCODE'
            env = {**os.environ, 'VR_DEPLOY_SCRIPT': str(SCRIPT.with_name('deploy-quest.ps1')),
                   'VR_TEST_MAP': str(path), 'VR_QUEST_USB_FIXTURE': json.dumps(dict(nodes=[]))}
            result = subprocess.run(['pwsh', '-NonInteractive', '-NoProfile', '-Command', cmd], env=env,
                                    capture_output=True, encoding='utf-8', timeout=15)
            self.assertEqual(result.returncode, 1, result.stderr)
            self.assertNotIn('fixture-serial', result.stdout + result.stderr)
            self.assertEqual(json.loads(result.stdout)['mapped']['seats'], [
                dict(roomId=1, seat=3, state='usb-not-found'), dict(roomId=5, seat=2, state='usb-not-found')])

            env['VR_QUEST_USB_FIXTURE'] = json.dumps(dict(nodes=[
                node(USB_ROOT, [r'USB\COMPOSITE']), node(USB_ADB, [ADB_DESCRIPTOR], parent=USB_ROOT, problem=28)]))
            diagnosed = subprocess.run(['pwsh', '-NonInteractive', '-NoProfile', '-Command', cmd], env=env,
                                       capture_output=True, encoding='utf-8', timeout=15)
            self.assertEqual(diagnosed.returncode, 1, diagnosed.stderr)
            missing, detected = json.loads(diagnosed.stdout)['mapped']['seats']
            self.assertNotIn('windowsEvidence', missing)
            self.assertNotIn('adbProblemCodes', missing)
            self.assertEqual((detected['roomId'], detected['seat']), (5, 2))
            self.assertEqual(detected['windowsEvidence'], ['adb-interface', 'adb-driver-problem'])
            self.assertEqual(detected['adbProblemCodes'], [28])
            self.assertNotIn('fixture-serial', diagnosed.stdout + diagnosed.stderr)

            rows[1]['serial'] = rows[0]['serial'].upper()
            path.write_text(json.dumps(dict(version=1, seats=rows)), encoding='utf-8')
            for room, states in [(1, ['ambiguous-map']), (3, [])]:
                scoped = cmd.replace('-CheckSeatUsb', f'-CheckSeatUsb -RoomId {room} -RequireQuest3ModelHint')
                result = subprocess.run(['pwsh', '-NonInteractive', '-NoProfile', '-Command', scoped], env=env,
                                        capture_output=True, encoding='utf-8', timeout=15)
                self.assertEqual(result.returncode, 1, result.stderr)
                mapped = json.loads(result.stdout)['mapped']
                self.assertEqual(mapped['roomId'], room)
                self.assertEqual([row['state'] for row in mapped['seats']], states)
                self.assertFalse(mapped['allInDeviceState'])
                self.assertFalse(mapped['modelCheck']['allQuest3'])

    def test_partial_inventory_including_wireless_and_ambiguous_devices(self):
        five = [USB_ROOT + str(i) for i in range(5)]
        one, _ = self.snapshot(five, {'fixture-serial0': 'device'}, 5)
        self.assertEqual(one['status'], 'adb-usb-partial-inventory')
        self.assertEqual(one['group']['unmatchedUsbRoots'], 4)
        self.assertFalse(one['group']['allExpectedInDeviceState'])
        roots = [USB_ROOT + str(i) for i in range(3)]
        # Two further physical roots share a serial and cannot establish a unique USB match.
        roots.extend([USB_ROOT, USB_ROOT.replace('5011', '5346')])
        report, summary = self.snapshot(roots, {'FIXTURE-SERIAL0': 'device', 'fixture-serial1': 'unauthorized',
                                                'fixture-serial': 'device', '172.16.1.87:5555': 'device'}, 5)
        self.assertEqual(report['status'], 'adb-usb-partial-inventory')
        self.assertEqual(report['group'], dict(expected=5, metaUsbRoots=5, matchedRoots=2, unmatchedUsbRoots=3,
                                               allExpectedInDeviceState=False))
        self.assertEqual(report['adb']['unmatchedEntries'], 2)
        self.assertIn('已連線 1、待授權 1', summary)
        self.assertIn('3 台無法對應', summary)

    def test_full_group_must_match_the_requested_size_and_state(self):
        roots = [USB_ROOT + str(i) for i in range(25)]
        entries = {'fixture-serial' + str(i): 'device' for i in range(25)}
        for expected, state, ready in [(25, 'device', True), (24, 'device', False), (25, 'offline', False)]:
            with self.subTest(expected=expected, state=state):
                report, summary = self.snapshot(roots, {**entries, 'fixture-serial0': state}, expected)
                self.assertEqual(report['group']['matchedRoots'], 25)
                self.assertEqual(report['group']['allExpectedInDeviceState'], ready)
                self.assertEqual('已核對預期台數及 USB 偵錯連線' in summary, ready)

    def test_unknown_inventories(self):
        for server, missing_windows in [('unreachable', False), ('invalid-response', False), ('reachable', True)]:
            with self.subTest(server=server, missing_windows=missing_windows):
                report, summary = self.snapshot([USB_ROOT], {}, 1, server=server, unobservable=missing_windows)
                self.assertEqual(report['group']['metaUsbRoots'], None if missing_windows else 1)
                self.assertIsNone(report['group']['matchedRoots'])
                self.assertIsNone(report['group']['unmatchedUsbRoots'])
                self.assertIsNone(report['group']['allExpectedInDeviceState'])
                self.assertIn('無法比對', summary)
