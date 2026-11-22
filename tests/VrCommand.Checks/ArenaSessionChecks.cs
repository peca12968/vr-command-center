using System.Text.Json;
using VrCommand.Core;
using VrCommand.Simulation;

internal static class ArenaSessionChecks
{
    internal static void Run(Action<bool, string> check, string directory)
    {
        void Reject<T>(Action action, string message) where T : Exception
        {
            try { action(); } catch (T) { check(true, message); return; }
            throw new Exception("Expected " + typeof(T).Name + ": " + message);
        }
        var store = new MissionStore(Path.Combine(directory, "arena-adapter"));
        var mission = store.Create(new("Combat adapter", "No headset attached", 900,
            new(ExperienceMode.VR, Weather.Clear, TimeOfDay.Day, false), new(1, EnemyBehavior.Hold, false),
            [new("barrel", new(0, 0, 0), 0), new("sandbag", new(2, 0, 2), 45)]));
        var manager = new SessionManager();
        var managed = manager.Create(SessionMode.Independent, [3], mission);
        var player = Guid.NewGuid(); manager.Join(managed.Id, player, "Alpha", 3, HeadsetKind.Quest3);
        ManagementSnapshot Snapshot() => JsonSerializer.Deserialize<ManagementSnapshot>(JsonSerializer.Serialize(manager.Get(managed.Id), JsonFormat.Options),
            new JsonSerializerOptions(JsonFormat.Options) { IncludeFields = true })!;
        var admission = manager.Get(managed.Id).Players.Single().AdmissionId;
        var adapter = new ArenaSession(); adapter.Apply(Snapshot());
        check(adapter.World.Snapshot().Players.Single().Id == player && !adapter.World.Snapshot().Players.Single().Connected,
            "Real management JSON creates the admitted roster as inactive bodies until an authenticated connection sends pose");
        check(adapter.Props.Length == 2 && adapter.Props[0].Kind == PropKind.Barrel && adapter.Props[1].Yaw == 45
            && adapter.Props[1].HalfSize.Equals(new Vec3(1, .45f, .35f)),
            "Mission placements use the exact shared collision geometry and rotation");
        Reject<ArgumentException>(() => adapter.Apply(new()), "Incomplete management snapshot cannot create a playable world");
        var invalid = Snapshot(); invalid.environment.mode = "MR";
        Reject<InvalidOperationException>(() => adapter.Apply(invalid), "A live VR server cannot be switched into MR by a management snapshot");
        invalid.environment.mode = "Unsupported";
        Reject<ArgumentException>(() => adapter.Apply(invalid), "Unknown experience modes cannot initialize an arena");
        invalid = Snapshot(); invalid.mission.definition.props[0].assetId = "unknown";
        Reject<ArgumentException>(() => adapter.Apply(invalid), "Unknown assets cannot silently acquire arbitrary collision shapes");
        check(adapter.Connect(17, player, 3, 0, admission), "Validated ticket identity binds its exact room and seat to a transport connection");
        check(!adapter.Connect(18, player, 3, 0, admission) && !adapter.Connect(18, Guid.NewGuid(), 3, 0, admission) && !adapter.Connect(18, player, 2, 0, admission),
            "Duplicate, unknown and cross-room admission bindings are rejected");
        var head = ArenaSession.Spawn(3, 0);
        var target = adapter.World.Snapshot().Enemies[0].Feet + new Vec3(0, .9f, 0);
        var forward = (target - head).Normalized();
        var mixedSnapshot = Snapshot(); mixedSnapshot.environment.mode = "MR";
        var mixed = new ArenaSession(); mixed.Apply(mixedSnapshot);
        check(mixed.IsMixedReality && mixed.Connect(17, player, 3, 0, admission)
            && !mixed.Pose(17, head, head, forward, 0)
            && mixed.Pose(17, head, head, forward, 0, tracked: true)
            && !mixed.Weapon(17, 1, false, 0),
            "A preparing MR arena accepts bound tracked poses, rejects desktop poses and blocks weapons");
        var original = ArenaConnectionProfile.Encode("v2.opaque", 0);
        check(original.SequenceEqual(System.Text.Encoding.UTF8.GetBytes("v2.opaque"))
            && ArenaConnectionProfile.TryDecode(original, out var normalTicket, out var normalRoom, out var normalHash)
            && normalTicket == "v2.opaque" && normalRoom == 0 && normalHash is null,
            "VR preserves the original opaque admission payload");
        var hash = new string('a', 64);
        var otherHash = new string('b', 64);
        check(ArenaConnectionProfile.TryDecode(ArenaConnectionProfile.Encode("v2.opaque", 3, hash), out var mrTicket, out var mrRoom, out var mrHash)
            && mrTicket == "v2.opaque" && ArenaConnectionProfile.Matches(true, mrRoom, 3, "Quest3", mrHash, hash)
            && !ArenaConnectionProfile.Matches(true, mrRoom, 3, "Quest3", mrHash, otherHash)
            && !ArenaConnectionProfile.Matches(true, mrRoom, 3, "Quest3", mrHash, null)
            && !ArenaConnectionProfile.Matches(true, mrRoom, 4, "Quest3", mrHash, hash)
            && !ArenaConnectionProfile.Matches(true, mrRoom, 3, "ViveXr", mrHash, hash)
            && !ArenaConnectionProfile.Matches(true, 0, 3, "Quest3", null, hash)
            && !ArenaConnectionProfile.Matches(false, mrRoom, 3, "Quest3", mrHash, hash),
            "MR admission requires the exact pinned hash, room and Quest 3 roster");
        check(!ArenaConnectionProfile.TryDecode(System.Text.Encoding.UTF8.GetBytes($"mr2.6.{hash}.v2.opaque"), out _, out _, out _)
            && !ArenaConnectionProfile.TryDecode(System.Text.Encoding.UTF8.GetBytes($"mr2.3.{hash.ToUpperInvariant()}.v2.opaque"), out _, out _, out _)
            && !ArenaConnectionProfile.TryDecode(System.Text.Encoding.UTF8.GetBytes("mr1.3.v2.opaque"), out _, out _, out _)
            && !ArenaConnectionProfile.TryDecode([255, 254], out _, out _, out _)
            && !ArenaConnectionProfile.TryDecode(ArenaConnectionProfile.Encode("v2." + new string('a', 254), 3, hash), out _, out _, out _),
            "Malformed, oversized and out-of-range admission profiles fail closed");
        Reject<ArgumentException>(() => ArenaConnectionProfile.Encode("v2.opaque", 3), "MR client cannot encode a room without a checked hash");

        var history = new MemorySessionEventStore();
        var pinsManager = new SessionManager(history);
        var master = new OperatorIdentity("master", OperatorRole.Master);
        var roomController = new OperatorIdentity("room-3", OperatorRole.RoomController, 3);
        var gameServer = new OperatorIdentity("game-server", OperatorRole.GameServer);
        var mrMission = mission with { Definition = mission.Definition with { Environment = mission.Definition.Environment with { Mode = ExperienceMode.MR } } };
        var independentMr = pinsManager.Create(SessionMode.Independent, [3], mrMission);
        var pin = new ControlCommand(Guid.NewGuid(), ControlAction.SetRoomAlignment, ExpectedSequence: independentMr.Sequence,
            RoomAlignment: new(Room3: hash));
        Reject<AccessDeniedException>(() => pinsManager.Execute(independentMr.Id, pin, roomController), "Room controller cannot pin MR files");
        Reject<ArgumentException>(() => pinsManager.Execute(independentMr.Id, pin with { RoomAlignment = new(Room3: hash, Room4: otherHash) }, master), "Independent MR pin rejects another room");
        Reject<ArgumentException>(() => pinsManager.Execute(independentMr.Id, pin with { RoomAlignment = new(Room3: "ABC") }, master), "Invalid SHA-256 cannot be pinned");
        var appliedPin = pinsManager.Execute(independentMr.Id, pin, master);
        var reopenedPins = new SessionManager(history);
        check(appliedPin.Session.RoomAlignment?.Room3 == hash && reopenedPins.Execute(independentMr.Id, pin, master).Duplicate,
            "The original MR pin survives event replay and exact command retry");
        Reject<InvalidOperationException>(() => reopenedPins.Execute(independentMr.Id, pin with { CommandId = Guid.NewGuid(), ExpectedSequence = null,
            RoomAlignment = new(Room3: otherHash) }, master), "An MR session cannot switch to another calibration after pinning");
        reopenedPins.End(independentMr.Id);
        var linkedMr = reopenedPins.Create(SessionMode.Linked, [1,2,3,4,5], mrMission);
        Reject<ArgumentException>(() => reopenedPins.Execute(linkedMr.Id, pin with { CommandId = Guid.NewGuid(), ExpectedSequence = null }, master), "Linked MR requires every room pin");
        var linkedPin = reopenedPins.Execute(linkedMr.Id, pin with { CommandId = Guid.NewGuid(), ExpectedSequence = null,
            RoomAlignment = new(hash, otherHash, hash, otherHash, hash) }, master);
        var linkedSnapshot = JsonSerializer.Deserialize<ManagementSnapshot>(JsonSerializer.Serialize(linkedPin.Session, JsonFormat.Options),
            new JsonSerializerOptions(JsonFormat.Options) { IncludeFields = true })!;
        check(linkedSnapshot.roomAlignment?.Covers(linkedSnapshot.roomIds) == true && linkedSnapshot.roomAlignment.ForRoom(4) == otherHash,
            "The real management JSON passes the exact five-room pins to the game DTO");
        reopenedPins.End(linkedMr.Id);
        var bound = reopenedPins.Create(SessionMode.Independent, [3], mrMission);
        reopenedPins.OpenStream(bound.Id, new(Guid.NewGuid(), CombatOrigin.GameServer), gameServer);
        Reject<InvalidOperationException>(() => reopenedPins.Execute(bound.Id, pin with { CommandId = Guid.NewGuid(), ExpectedSequence = null }, master),
            "An already attached game source cannot have alignment pinned underneath it");
        Reject<InvalidOperationException>(() => manager.Execute(managed.Id, pin with { ExpectedSequence = null }, master), "VR sessions cannot acquire MR alignment pins");
        check(!adapter.Pose(99, head, head, forward, 0) && adapter.Pose(17, head, head, forward, 0),
            "Pose cannot select a player ID and requires a bound transport identity");
        check(!adapter.Weapon(17, 1, false, 0), "Preparing cannot fire even with a valid tracked pose");
        manager.Execute(managed.Id, new(Guid.NewGuid(), ControlAction.Begin)); adapter.Apply(Snapshot());
        check(adapter.Weapon(17, 1, false, 0) && adapter.World.Snapshot().Enemies[0].Health == 50,
            "Bound weapon input reaches the real geometric hit test and authoritative enemy health");
        check(!adapter.Weapon(17, 1, false, 0) && adapter.World.Snapshot().Players.Single().Magazine == 29,
            "Repeated owner input cannot consume another round");
        check(!adapter.Weapon(17, 2, false, 0), "Shared weapon cooldown rejects excessive input frequency");
        var now = 0d;
        for (var i = 0; i < 4; i++) { now += .05; adapter.Tick(now); }
        check(adapter.Weapon(17, 3, false, now) && adapter.World.Snapshot().Enemies[0].Health == 0,
            "Subsequent accepted shot eliminates through the same server collision core");
        check(adapter.World.Events().Count(entry => entry.Kind == WorldEventKind.EnemyEliminated) == 1,
            "Combat adapter emits one causal elimination for later telemetry integration");
        check(!adapter.Pose(17, head + new Vec3(4, 0, 0), head, forward, now) && !adapter.Pose(17, head, head, forward, double.NaN),
            "Impossible displacement and non-finite receipt time cannot enter combat state");
        adapter.Suspend(); var tick = adapter.World.TickNumber; adapter.Tick(now + .1);
        check(adapter.World.TickNumber == tick && !adapter.Weapon(17, 4, false, now), "Management loss suspension freezes combat ticks and input");
        adapter.Apply(Snapshot());
        check(adapter.World.Phase == WorldPhase.Running, "A fresh unchanged management snapshot can resume a suspended world");
        adapter.Disconnect(17); var ammunition = adapter.World.Snapshot().Players.Single().Magazine;
        check(!adapter.World.Snapshot().Players.Single().Connected && !adapter.Weapon(17, 4, false, now),
            "Disconnected owner loses firing and collision participation without deleting its weapon state");
        check(adapter.Connect(19, player, 3, 0, admission) && adapter.Pose(19, head, head, forward, now), "Reconnect rebinds the retained roster body without a respawn");
        for (var i = 0; i < 4; i++) { now += .05; adapter.Tick(now); }
        check(adapter.Weapon(19, 1, false, now) && adapter.World.Snapshot().Players.Single().Magazine == ammunition - 1,
            "New connection input sequence cannot collide with the previous connection's shot IDs");
        adapter.Disconnect(17); adapter.Tick(now);
        check(adapter.World.Snapshot().Players.Single().Connected, "Late old disconnect callback cannot deactivate the replacement connection");
        adapter.Tick(now + 1);
        check(!adapter.World.Snapshot().Players.Single().Connected && !adapter.Weapon(19, 2, false, now + 1),
            "Stale tracking removes combat participation until a new valid pose arrives");
        now += 1;
        check(adapter.Pose(19, head, head, forward, now), "Tracking can recover without resetting ammunition or health");
        manager.Leave(managed.Id, player); adapter.Apply(Snapshot());
        check(!adapter.Weapon(19, 3, false, now) && !adapter.Connect(20, player, 3, 0, admission),
            "Roster revocation removes the bound owner and prevents readmission to combat");
        manager.End(managed.Id); adapter.Apply(Snapshot());
        check(adapter.World.Phase == WorldPhase.Ended && !adapter.Connect(20, player, 3, 0, admission), "Ended management state ends the combat world permanently");
        var late = new ArenaSession();
        Reject<InvalidOperationException>(() => late.Apply(Snapshot()), "Server cannot invent a fresh combat world for an already ended mission");

        var allManager = new SessionManager();
        var all = allManager.Create(SessionMode.Linked, [1, 2, 3, 4, 5], mission);
        for (var room = 1; room <= 5; room++) for (var seat = 0; seat < 5; seat++) allManager.Join(all.Id, Guid.NewGuid(), "Player", room, HeadsetKind.Quest3);
        ManagementSnapshot AllSnapshot() => JsonSerializer.Deserialize<ManagementSnapshot>(JsonSerializer.Serialize(allManager.Get(all.Id), JsonFormat.Options),
            new JsonSerializerOptions(JsonFormat.Options) { IncludeFields = true })!;
        var five = new ArenaSession(); var allSnapshot = AllSnapshot(); allSnapshot.enemies.count = 10; five.Apply(allSnapshot);
        check(five.World.Snapshot().Players.Length == 25 && five.Props.Length == 10 && five.World.Snapshot().Enemies.Length == 10
            && five.World.Snapshot().Enemies.GroupBy(enemy => enemy.RoomId).All(group => group.Count() == 2),
            "Five-room mission maps 25 seats, per-room props and a shared total enemy count");
        var originalProps = five.Props.Select(prop => prop.Id).ToArray(); five.Apply(allSnapshot);
        check(five.Props.Select(prop => prop.Id).SequenceEqual(originalProps), "Repeated management refresh keeps stable world prop identity");
        allSnapshot.enemies.count = 2; allSnapshot.sequence++; five.Apply(allSnapshot);
        var previousEnemyIds = five.World.Snapshot().Enemies.Select(enemy => enemy.Id).ToArray();
        allSnapshot.enemies.count = 5; allSnapshot.sequence++; five.Apply(allSnapshot);
        check(five.World.Snapshot().Enemies.Length == 5 && five.World.Snapshot().Enemies.Select(enemy => enemy.Id).Distinct().Count() == 5
            && five.World.Snapshot().Enemies.Take(2).Select(enemy => enemy.Id).SequenceEqual(previousEnemyIds),
            "Operator enemy count changes retain surviving lives and use new IDs for added enemies");
        invalid = AllSnapshot(); invalid.sequence = allSnapshot.sequence - 1;
        Reject<InvalidOperationException>(() => five.Apply(invalid), "Stale management refresh cannot rewind a live authority");
        var emptyMission = store.Create(mission.Definition with { Props = [], Enemies = new(100, EnemyBehavior.Patrol, false) });
        var capacity = new SessionManager(); var crowded = capacity.Create(SessionMode.Independent, [1], emptyMission);
        var maximum = JsonSerializer.Deserialize<ManagementSnapshot>(JsonSerializer.Serialize(capacity.Get(crowded.Id), JsonFormat.Options),
            new JsonSerializerOptions(JsonFormat.Options) { IncludeFields = true })!;
        var full = new ArenaSession(); full.Apply(maximum);
        check(full.World.Snapshot().Enemies.Length == 100, "Open arena supports the configured 100-enemy input ceiling without overlapping spawn centers");
        maximum.mission.definition.props = [new() { assetId = "barrel", position = new() { x = 0, z = 0 } }];
        var geometry = new ArenaSession(); geometry.Apply(maximum);
        var moving = maximum.players = [new() { id = Guid.NewGuid().ToString(), admissionId = Guid.NewGuid().ToString(), roomId = 1, seat = 2 }]; maximum.sequence++;
        geometry.Apply(maximum); var mover = Guid.Parse(moving[0].id); geometry.Connect(1, mover, 1, 2, Guid.Parse(moving[0].admissionId));
        var start = ArenaSession.Spawn(1, 2);
        check(!geometry.Pose(1, start + new Vec3(0, 0, 3), start, new(0, 0, 1), 0),
            "Transport pose cannot cross mission cover or teleport to it");
        var fresh = new ArenaSession(); var preparing = AllSnapshot(); preparing.state = "Running";
        Reject<InvalidOperationException>(() => fresh.Apply(preparing), "Server restart cannot silently reset a running mission's health and enemies");
        var presence = new ArenaWorld([3], []); var front = Guid.NewGuid(); var rear = Guid.NewGuid(); var npc = Guid.NewGuid();
        presence.AddPlayer(rear, 3, new(0, 1.4f, -3)); presence.AddPlayer(front, 3, new(0, 1.4f, 0));
        presence.AddEnemy(npc, 3, new(0, 0, 3), new(0, 0, 3)); presence.SetPhase(WorldPhase.Running);
        presence.SetPlayerConnected(front, false);
        check(presence.Fire(rear, Guid.NewGuid()).Hit == HitKind.Enemy, "Disconnected body no longer blocks another player's authoritative shot");
        Reject<InvalidOperationException>(() => presence.Fire(front, Guid.NewGuid()), "Inactive body cannot fire through a direct core call");
        presence.Tick();
        check(presence.PlayerSnapshot(rear).Health == 80 && presence.PlayerSnapshot(front).Health == 100,
            "AI ignores disconnected bodies and its ray reaches an active player behind them");
        presence.SetPlayerConnected(rear, false); for (var step = 0; step < 30; step++) presence.Tick();
        check(presence.PlayerSnapshot(rear).Health == 80, "Tracking loss prevents additional AI damage while keeping the previous health");
        presence.SetPlayerConnected(rear, true);
        check(presence.PlayerSnapshot(rear).Health == 80 && presence.PlayerSnapshot(rear).Magazine == 29,
            "Restoring participation retains damage and ammunition rather than respawning the player");
        var pending = new ArenaSession(); var pendingSnapshot = AllSnapshot(); pending.Apply(pendingSnapshot);
        var pendingId = Guid.Parse(pendingSnapshot.players[0].id);
        pending.Connect(55, pendingId, pendingSnapshot.players[0].roomId, pendingSnapshot.players[0].seat, Guid.Parse(pendingSnapshot.players[0].admissionId));
        pendingSnapshot.players = pendingSnapshot.players.Skip(1).ToArray(); pendingSnapshot.sequence++;
        pending.Apply(pendingSnapshot);
        check(pending.World.Snapshot().Players.Length == 24 && !pending.Weapon(55, 1, false, 0),
            "Preparing roster removal safely drops an existing binding while replacing the unstarted world");
        var skipped = new ArenaSession(); var skippedSnapshot = AllSnapshot(); skippedSnapshot.players = []; skipped.Apply(skippedSnapshot);
        skippedSnapshot.state = "Running"; skippedSnapshot.sequence += 3; skipped.Apply(skippedSnapshot); skipped.Tick(0);
        check(skipped.World.Phase == WorldPhase.Running && skipped.World.Snapshot().Players.Length == 0,
            "Management Begin followed by all departures between polls does not invent bodies or fail the world transition");
        var unstarted = new ArenaWorld([3], []);
        Reject<InvalidOperationException>(() => unstarted.SetPhase(WorldPhase.Running),
            "Direct simulation still requires a player before its first Begin");
        LinkedRoomPolicies(check, mission);
        PreparingHeadsetChange(check, mission, SessionMode.Linked, [1, 2, 3, 4, 5]);
        PreparingHeadsetChange(check, mission, SessionMode.Independent, [5]);
    }

    private static void PreparingHeadsetChange(Action<bool, string> check, Mission mission, SessionMode mode, int[] rooms)
    {
        var manager = new SessionManager(new MemorySessionEventStore());
        var session = manager.Create(mode, rooms, mission);
        foreach (var room in rooms)
            for (var seat = 0; seat < 5; seat++)
                manager.Join(session.Id, Guid.NewGuid(), $"Player {room}-{seat}", room, HeadsetKind.Quest3);
        ManagementSnapshot Snapshot() => JsonSerializer.Deserialize<ManagementSnapshot>(
            JsonSerializer.Serialize(manager.Get(session.Id), JsonFormat.Options),
            new JsonSerializerOptions(JsonFormat.Options) { IncludeFields = true })!;
        var arena = new ArenaSession();
        arena.Apply(Snapshot());
        var roster = manager.Get(session.Id).Players;
        var forward = new Vec3(1, 0, 0);
        ulong Client(int room, int seat) => (ulong)(room * 10 + seat);
        foreach (var p in roster)
        {
            var connection = Client(p.RoomId, p.Seat);
            if (!arena.Connect(connection, p.Id, p.RoomId, p.Seat, p.AdmissionId))
                throw new Exception("Expected a preparing client binding.");
            for (var step = 0; step <= 3; step++)
            {
                var head = ArenaSession.Spawn(p.RoomId, p.Seat) + new Vec3(0, 0, step * .25f);
                if (!arena.Pose(connection, head, head + forward * .1f, forward, step * .1, tracked: true))
                    throw new Exception("Expected a tracked preparing pose.");
            }
        }
        var before = arena.World.Snapshot();
        var target = roster.Single(p => p.RoomId == 5 && p.Seat == 1);
        var oldClient = Client(target.RoomId, target.Seat);
        var spawn = ArenaSession.Spawn(target.RoomId, target.Seat);
        var receipt = manager.ChangeHeadset(session.Id, target.Id, target.AdmissionId, HeadsetKind.ViveXr,
            new OperatorIdentity("master", OperatorRole.Master), Guid.NewGuid());
        arena.Apply(Snapshot());
        check(before.Players.Where(p => p.Id != target.Id).All(p =>
        {
            var retained = arena.World.PlayerSnapshot(p.Id);
            return retained.Connected && retained.Head.Equals(p.Head) && retained.Muzzle.Equals(p.Muzzle)
                && retained.Forward.Equals(p.Forward);
        }), $"{mode} headset change preserves every other tracked pose at its actual position");
        check(before.Enemies.Select(e => e.Id).SequenceEqual(arena.World.Snapshot().Enemies.Select(e => e.Id)),
            $"{mode} headset change retains existing scene actors");
        var replaced = arena.World.PlayerSnapshot(target.Id);
        check(!replaced.Connected && replaced.Head.Equals(spawn) && replaced.Muzzle.Equals(spawn)
            && !arena.Pose(oldClient, spawn, spawn, forward, .32, tracked: true)
            && !arena.Connect(101, target.Id, target.RoomId, target.Seat, target.AdmissionId)
            && arena.Connect(101, target.Id, target.RoomId, target.Seat, receipt.Player.AdmissionId)
            && !arena.World.PlayerSnapshot(target.Id).Connected,
            $"{mode} replacement resets only its own seat and requires its own admission and pose");
        check(arena.Pose(101, spawn, spawn, forward, .35, tracked: true), $"{mode} replacement can track from its seat");
        arena.Disconnect(oldClient);
        var peer = roster.First(p => p.Id != target.Id);
        var next = arena.World.PlayerSnapshot(peer.Id).Head + new Vec3(0, 0, .05f);
        arena.Apply(Snapshot());
        arena.Tick(.65);
        check(arena.World.Snapshot().Players.All(p => p.Connected)
            && arena.Pose(Client(peer.RoomId, peer.Seat), next, next, forward, .65, tracked: true),
            $"{mode} an old disconnect and repeat refresh preserve the replacement and peer tracking");
        arena.Tick(.81);
        check(arena.World.Snapshot().Players.Where(p => p.Connected).Select(p => p.Id).ToHashSet()
            .SetEquals([target.Id, peer.Id]), $"{mode} peers still expire on their own last accepted pose");

        // The game may see several operator actions in one management poll.
        var departed = roster.Single(p => p.RoomId == 5 && p.Seat == 0);
        var retained = roster.Single(p => p.RoomId == 5 && p.Seat == 2);
        var retainedClient = Client(retained.RoomId, retained.Seat);
        var retainedHead = arena.World.PlayerSnapshot(retained.Id).Head;
        check(arena.Pose(retainedClient, retainedHead, retainedHead + forward * .2f, forward, .82, true),
            $"{mode} retained seat has a fresh pose away from spawn before roster edits");
        manager.Leave(session.Id, departed.Id);
        manager.Leave(session.Id, target.Id);
        manager.Join(session.Id, target.Id, "Moved player", 5, HeadsetKind.Quest3);
        var moved = manager.Get(session.Id).Players.Single(p => p.Id == target.Id);
        var movedSpawn = ArenaSession.Spawn(moved.RoomId, moved.Seat);
        var prior = arena.World.Snapshot().Players;
        void CheckRetainedPeers() =>
            check(prior.Where(p => p.Id != target.Id && p.Id != departed.Id).All(p =>
            {
                var current = arena.World.PlayerSnapshot(p.Id);
                return current.Connected == p.Connected && current.Head.Equals(p.Head)
                    && current.Muzzle.Equals(p.Muzzle) && current.Forward.Equals(p.Forward);
            }), $"{mode} roster edit retains fresh and expired peer poses");
        arena.Apply(Snapshot());
        CheckRetainedPeers();
        check(moved.Seat == departed.Seat && moved.AdmissionId != receipt.Player.AdmissionId
            && arena.World.Snapshot().Players.All(p => p.Id != departed.Id)
            && !arena.World.PlayerSnapshot(target.Id).Connected && arena.World.PlayerSnapshot(target.Id).Head.Equals(movedSpawn)
            && !arena.Pose(101, movedSpawn, movedSpawn, forward, .83, true)
            && !arena.Pose(Client(5, departed.Seat), movedSpawn, movedSpawn, forward, .83, true)
            && arena.Connect(102, target.Id, 5, moved.Seat, moved.AdmissionId),
            $"{mode} coalesced leave and reseat discard old bindings and start the moved seat at its new origin");
        var newcomer = Guid.NewGuid();
        manager.Join(session.Id, newcomer, "Incoming player", 5, HeadsetKind.Quest3);
        arena.Apply(Snapshot());
        CheckRetainedPeers();
        check(!arena.World.PlayerSnapshot(newcomer).Connected && arena.World.PlayerSnapshot(newcomer).Head.Equals(spawn)
            && arena.Pose(102, movedSpawn, movedSpawn, forward, .9, true),
            $"{mode} filling the vacancy starts the new seat offline and preserves the moved player's new binding");
        arena.Tick(1.31);
        check(arena.World.PlayerSnapshot(retained.Id).Connected, $"{mode} joining and leaving preserve the peer's original pose time");
        arena.Tick(1.33);
        check(!arena.World.PlayerSnapshot(retained.Id).Connected && arena.World.PlayerSnapshot(target.Id).Connected,
            $"{mode} a roster refresh cannot extend the retained peer's tracking timeout");
    }

    private static void LinkedRoomPolicies(Action<bool, string> check, Mission original)
    {
        var store = new MemorySessionEventStore();
        var manager = new SessionManager(store);
        var master = new OperatorIdentity("master", OperatorRole.Master);
        var mission = original with { Definition = original.Definition with { Props = [], Enemies = new(5, EnemyBehavior.Hold, false) } };
        var session = manager.Create(SessionMode.Linked, [1, 2, 3, 4, 5], mission);
        var room1 = new OperatorIdentity("room-1", OperatorRole.RoomController, 1);
        var room2 = new OperatorIdentity("room-2", OperatorRole.RoomController, 2);
        var change = new ControlCommand(Guid.NewGuid(), ControlAction.SetRoomEnemies,
            RoomEnemyPolicy: new(2, new(EnemyBehavior.Patrol, true), ExpectedPolicySequence: session.Sequence));
        var unavailable = false;
        try { manager.Execute(session.Id, change, room2); } catch (InvalidOperationException) { unavailable = true; }
        check(unavailable, "A room policy requires the attached game source capability");
        manager.OpenStream(session.Id, new(Guid.NewGuid(), CombatOrigin.Simulation, RoomEnemyPolicyVersion: 1));
        var denied = false;
        try { manager.Execute(session.Id, change, room1); } catch (AccessDeniedException) { denied = true; }
        check(denied, "A linked room controller cannot change another room's enemy policy");
        for (var room = 1; room <= 2; room++) manager.Join(session.Id, Guid.NewGuid(), "Seat " + room, room, HeadsetKind.Quest3);
        ManagementSnapshot Read() => JsonSerializer.Deserialize<ManagementSnapshot>(JsonSerializer.Serialize(manager.Get(session.Id), JsonFormat.Options),
            new JsonSerializerOptions(JsonFormat.Options) { IncludeFields = true })!;
        var adapter = new ArenaSession();
        adapter.Apply(Read());
        foreach (var player in manager.Get(session.Id).Players)
        {
            var head = ArenaSession.Spawn(player.RoomId, player.Seat);
            check(adapter.Connect((ulong)player.RoomId, player.Id, player.RoomId, player.Seat, player.AdmissionId)
                && adapter.Pose((ulong)player.RoomId, head, head, new(0, 0, 1), 0), "Each linked room sends its original admitted pose");
        }
        manager.Execute(session.Id, new(Guid.NewGuid(), ControlAction.Begin));
        var stale = manager.ReadVenuePhase(master).Enemies.Single();
        var global = new VenueEnemyPolicy(EnemyBehavior.Hold, false);
        VenuePhaseFence Fence(VenuePhaseTarget target) => new(target.SessionId, target.PhaseSinceSequence,
            EnemiesSinceSequence: target.EnemiesSinceSequence, RoomEnemiesSinceSequence: target.RoomEnemiesSinceSequence);
        void RejectStale(VenuePhaseTarget target)
        {
            var before = manager.Get(session.Id).Sequence;
            try { manager.ExecuteVenuePhase(ControlAction.SetEnemies, [Fence(target)], Guid.NewGuid(), master, enemyPolicy: global); }
            catch (VenuePhaseChangedException)
            {
                check(manager.Get(session.Id).Sequence == before, "A stale venue preview cannot overwrite a newer room policy revision");
                return;
            }
            throw new Exception("Expected an enemy venue preview conflict");
        }
        var receipt = manager.Execute(session.Id, change, room2);
        check(manager.Execute(session.Id, change, room2).Duplicate
              && receipt.Session.Enemies == mission.Definition.Enemies && receipt.Session.RoomEnemyPolicies!.Single().RoomId == 2,
            "A scoped command is idempotent and retains the global count and policy");
        adapter.Apply(Read());
        adapter.Tick(0);
        var world = adapter.World.Snapshot();
        var shots = adapter.World.Events(0).Where(entry => entry.Kind == WorldEventKind.EnemyShot).ToArray();
        check(world.Enemies.Single(enemy => enemy.RoomId == 2).Walking && world.Enemies.Where(enemy => enemy.RoomId != 2).All(enemy => !enemy.Walking)
            && shots.Length == 1 && world.Players.Single(player => player.RoomId == 2).Health == 80
            && world.Players.Single(player => player.RoomId == 1).Health == 100,
            "Only the overridden linked room patrols and applies real enemy damage");
        var recorded = WorldRecordingPacket.Capture(adapter.World, 1, 0, receipt.AppliedAtSequence, 0, 0, _ => new RecordedRig());
        check(recorded.frame.roomEnemyPolicies is [{ roomId: 2, behavior: "Patrol", autoAttack: true }],
            "The world recording captures exactly the effective room override");
        var overridden = manager.ReadVenuePhase(master).Enemies.Single();
        check(overridden.RoomEnemiesSinceSequence == receipt.AppliedAtSequence && overridden.RoomEnemyOverrideRoomIds is [2],
            "The venue preview identifies the exact overrides it would clear");
        RejectStale(stale);
        var restore = manager.Execute(session.Id, new(Guid.NewGuid(), ControlAction.SetRoomEnemies, RoomEnemyPolicy: new(2, null)), room2);
        RejectStale(overridden);
        RejectStale(stale);
        manager = new SessionManager(store);
        var restored = manager.ReadVenuePhase(master).Enemies.Single();
        check(restored.RoomEnemiesSinceSequence == restore.AppliedAtSequence && restored.RoomEnemyOverrideRoomIds is null
            && manager.GetWithPhase(session.Id, room2, out _, out _, out var revisions).View.RoomEnemyPolicies is null
            && revisions.Count == 1 && revisions[2] == restore.AppliedAtSequence,
            "A scoped return to inheritance remains identifiable after reopening the original history");
        var scoped = manager.GetOverview(session.Id, room2).RoomEnemyPolicySequences!;
        check(scoped.Count == 1 && scoped[2] == restore.AppliedAtSequence
            && manager.GetOverview(session.Id, master).RoomEnemyPolicySequences!.Count == 5
            && manager.Execute(session.Id, change, room2) is { Duplicate: true } oldReceipt
            && oldReceipt.AppliedAtSequence == receipt.AppliedAtSequence,
            "Room policy revisions are scoped and an exact accepted retry keeps its original sequence after restart");
        var globalRequest = Guid.NewGuid();
        var batch = manager.ExecuteVenuePhase(ControlAction.SetEnemies, [Fence(restored)], globalRequest, master, enemyPolicy: global);
        manager = new SessionManager(store);
        check(manager.ReadVenuePhase(master).Enemies.Single().RoomEnemiesSinceSequence is null
            && manager.ExecuteVenuePhase(ControlAction.SetEnemies, [Fence(restored)], globalRequest, master, enemyPolicy: global)
                is { Duplicate: true } duplicate && duplicate.Sessions.SequenceEqual(batch.Sessions),
            "A fresh venue change clears the scoped fence and reopens with the exact same retry receipt");
        var journal = store.Load().Single();
        var last = journal[^1];
        var legacy = new MemorySessionEventStore();
        legacy.Seed(session.Id, [.. journal[..^1], last with { Venue = last.Venue! with { RoomEnemiesSinceSequence = null } }]);
        check(new SessionManager(legacy).ExecuteVenuePhase(ControlAction.SetEnemies,
            [Fence(restored) with { RoomEnemiesSinceSequence = null }], globalRequest, master, enemyPolicy: global).Duplicate,
            "A stored venue receipt from before the scoped fence retains its original retry content");
        adapter.Apply(Read());
        adapter.Tick(.05);
        check(adapter.World.Snapshot().Enemies.All(enemy => !enemy.Walking)
            && manager.Get(session.Id).RoomEnemyPolicies is null
            && manager.Observed(session.Id, receipt.AppliedAtSequence, room2).RoomEnemyPolicies!.Length == 1,
            "The global command restores all rooms while the original override remains in history");

        void RejectPolicy(ControlCommand draft, string description)
        {
            var sequence = manager.Get(session.Id).Sequence;
            try { manager.Execute(session.Id, draft, room2); }
            catch (RoomEnemyPolicyChangedException) { check(manager.Get(session.Id).Sequence == sequence, description); return; }
            throw new Exception("Expected a room enemy policy revision conflict");
        }
        RejectPolicy(change with { CommandId = Guid.NewGuid(), RoomEnemyPolicy = change.RoomEnemyPolicy! with
            { ExpectedPolicySequence = restore.AppliedAtSequence } },
            "A newer global change invalidates the inherited room revision even when effective values stay the same");
        var globalSequence = manager.GetOverview(session.Id, room2).RoomEnemyPolicySequences![2];
        var newDraft = change with { CommandId = Guid.NewGuid(), RoomEnemyPolicy = change.RoomEnemyPolicy! with { ExpectedPolicySequence = globalSequence } };
        manager.Execute(session.Id, new(Guid.NewGuid(), ControlAction.SetRoomEnemies, RoomEnemyPolicy: new(1, global)), room1);
        var local = manager.Execute(session.Id, newDraft, room2);
        check(local.Session.RoomEnemyPolicies!.Length == 2 && local.AppliedAtSequence > globalSequence + 1,
            "An intervening change in another room leaves the original room draft valid");
        RejectPolicy(newDraft with { CommandId = Guid.NewGuid() }, "A stale same-room policy appends no event");

        var revisionsBefore = manager.GetOverview(session.Id, master).SettingRevisions!;
        var climate = new ControlCommand(Guid.NewGuid(), ControlAction.SetEnvironment,
            Environment: local.Session.Environment with { Weather = Weather.Rain }, ExpectedSettingSequence: revisionsBefore.Environment);
        var wholeEnemies = new ControlCommand(Guid.NewGuid(), ControlAction.SetEnemies,
            Enemies: local.Session.Enemies, ExpectedSettingSequence: revisionsBefore.Enemies);
        var rain = manager.Execute(session.Id, climate, master);
        var inherited = manager.Execute(session.Id, wholeEnemies, master);
        check(inherited.Session.Environment.Weather == Weather.Rain && inherited.Session.RoomEnemyPolicies is null
            && revisionsBefore.Enemies == local.AppliedAtSequence,
            "Independent environment and global enemy revisions permit both commands in sequence");
        manager = new SessionManager(store);
        check(manager.GetOverview(session.Id, master).SettingRevisions == new SessionSettingRevisions(rain.AppliedAtSequence, inherited.AppliedAtSequence)
            && manager.Execute(session.Id, climate, master) is { Duplicate: true } rainRetry
            && rainRetry.AppliedAtSequence == rain.AppliedAtSequence,
            "Session setting revisions and accepted retries reconstruct from the original journal");
        var laterRoom = manager.Execute(session.Id, newDraft with { CommandId = Guid.NewGuid(), RoomEnemyPolicy = new(2, global) }, room2);
        try { manager.Execute(session.Id, wholeEnemies with { CommandId = Guid.NewGuid(), ExpectedSettingSequence = inherited.AppliedAtSequence }, master); }
        catch (SessionSettingChangedException)
        {
            var actual = manager.Get(session.Id);
            check(actual.Sequence == laterRoom.AppliedAtSequence && actual.RoomEnemyPolicies is [{ RoomId: 2 }],
                "A stale global enemy setting cannot clear a newer room policy");
            return;
        }
        throw new Exception("Expected a global enemy setting revision conflict");
    }
}
