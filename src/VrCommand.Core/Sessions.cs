using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace VrCommand.Core;

public enum SessionMode { Independent, Linked }
public enum HeadsetKind { ViveXr, Quest3 }
public enum SessionState { Preparing, Running, Paused, Ended }
public enum ControlAction { Unspecified, Begin, Pause, Resume, End, SetEnvironment, SetEnemies, SetMissionClock, SetRoomAlignment, SetRoomEnemies }
public record RoomEnemyPolicy(int RoomId, EnemyBehavior Behavior, bool AutoAttack, long AppliedAtSequence);
public record RoomEnemyPolicyChange(int RoomId, VenueEnemyPolicy? Policy,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ExpectedPolicySequence = null);
public record MissionClockSettings(bool AutoEnd);
public record MissionClockStatus(int Version, bool AutoEnd, long ConfiguredAtSequence);
public record MissionClockExpiration(Guid StreamId, long ObservedSequence, long Tick);
public sealed record RoomAlignmentPins(string? Room1 = null, string? Room2 = null, string? Room3 = null, string? Room4 = null, string? Room5 = null)
{
    public string? ForRoom(int room) => room switch { 1 => Room1, 2 => Room2, 3 => Room3, 4 => Room4, 5 => Room5, _ => null };
}
public record Player(Guid Id, string Name, int RoomId, HeadsetKind Headset, int Seat = -1, Guid AdmissionId = default);
public record SessionView(Guid Id, SessionMode Mode, int[] RoomIds, Mission Mission,
    DateTimeOffset CreatedAtUtc, DateTimeOffset? StartedAtUtc, DateTimeOffset? EndedAtUtc,
    SessionState State, Player[] Players, EnvironmentSettings Environment, EnemySettings Enemies, long Sequence,
    CombatStreamView? CombatStream = null, MissionClockStatus? MissionClock = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RoomAlignmentPins? RoomAlignment = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RoomEnemyPolicy[]? RoomEnemyPolicies = null);
public record RoomView(int Id, int Capacity, Guid? SessionId, int PlayerCount);
public record SessionSettingRevisions(long Environment, long Enemies);
public record SessionOverview(SessionView Session, SessionStatistics Statistics, SessionEvent[] RecentEvents,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<int, long>? RoomEnemyPolicySequences = null,
    SessionSettingRevisions? SettingRevisions = null);
public record ControlCommand(Guid CommandId, ControlAction Action, EnvironmentSettings? Environment = null,
    EnemySettings? Enemies = null, long? ExpectedSequence = null, MissionClockSettings? MissionClock = null, MissionClockExpiration? ClockExpiration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RoomAlignmentPins? RoomAlignment = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MrTrackingRoomId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? VrParticipationRoomId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RoomEnemyPolicyChange? RoomEnemyPolicy = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ExpectedSettingSequence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RequireTrackedStart = false);
public record CommandReceipt(Guid CommandId, long AppliedAtSequence, bool Duplicate, SessionView Session);
public record TrackedVrStartEvidence(long AppliedAtSequence, VenueTrackingFrame Frame);
public sealed record RosterDeparture(Guid PlayerId, Guid AdmissionId, int RoomId, long JoinedAtSequence, long LeftAtSequence);
public sealed record RosterDepartureEvidence(int Version, Guid SessionId, Guid StreamId, long ThroughSequence,
    long EndedAtSequence, RosterDeparture[] Players);
public sealed class MixedRealityNotReadyException(ControlAction action) : InvalidOperationException(action == ControlAction.Resume
    ? "MR resume requires a fresh paused snapshot with tracked Quest 3 poses for living players."
    : "MR start requires fresh tracked Quest 3 poses for the current roster.")
{
    public ControlAction Action { get; } = action;
}
public sealed class MixedRealityTrackingPauseException() : InvalidOperationException("No current lost MR tracking in the requested room.");
public sealed class VrParticipationPauseException() : InvalidOperationException("No current unavailable VR pose in the requested room.");
public sealed class VrParticipationResumeException() : InvalidOperationException("VR resume requires fresh paused poses for the current living roster.");
public sealed class TrackedVrStartException() : InvalidOperationException("Tracked VR start requires fresh tracked poses from the current GameServer roster.");
public sealed class RoomEnemyPolicyChangedException() : InvalidOperationException("The selected room enemy policy changed; reload it before editing.");
public sealed class SessionSettingChangedException() : InvalidOperationException("The selected session setting changed; reload it before editing.");

// Management and combat telemetry; this does not simulate a 3D world or determine physical collisions.
public sealed partial class SessionManager
{
    public const int RoomCount = 5;
    public const int PlayersPerRoom = 5;
    public const int MaxPlayers = RoomCount * PlayersPerRoom;
    private readonly object gate = new();
    private readonly ISessionEventStore eventStore;
    private readonly TimeProvider clock;
    private readonly Dictionary<Guid, History> sessions = [];
    // A lifecycle request key is global across creation and roster mutations, including archived sessions.
    private readonly Dictionary<Guid, SessionEvent> requests = [];
    private sealed record History(SessionView View, List<SessionEvent> Events, Dictionary<Guid, SessionEvent> Commands, CombatLedger Combat,
        List<SessionView> Authority, long PhaseSinceSequence, long EnvironmentSinceSequence, long EnemiesSinceSequence,
        ImmutableDictionary<int, long> RoomEnemyRevisions)
    {
        public long? RoomEnemiesSinceSequence => RoomEnemyRevisions.IsEmpty ? null : RoomEnemyRevisions.Values.Max();
    }

    public SessionManager(ISessionEventStore? eventStore = null) : this(eventStore, TimeProvider.System) { }

    public SessionManager(ISessionEventStore? eventStore, TimeProvider clock)
    {
        this.eventStore = eventStore ?? new MemorySessionEventStore();
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
        foreach (var events in this.eventStore.Load())
        {
            SessionView? view = null;
            var ids = new HashSet<Guid>();
            var commands = new Dictionary<Guid, SessionEvent>();
            var combat = new CombatLedger();
            var authority = new List<SessionView>();
            long phaseSince = 0;
            long environmentSince = 1;
            long enemiesSince = 1;
            var roomEnemies = ImmutableDictionary<int, long>.Empty;
            foreach (var entry in events)
            {
                if (!ids.Add(entry.EventId)) throw new InvalidDataException("Duplicate event ID in session history.");
                var command = entry.Kind == SessionEventKind.ControlApplied ? entry.Read<ControlCommand>() : null;
                if (command is not null && !commands.TryAdd(command.CommandId, entry))
                    throw new InvalidDataException("Duplicate command ID in session history.");
                var next = SessionProjection.Apply(view, entry);
                if (!MatchesRoomEnemyPolicy(command, enemiesSince, roomEnemies))
                    throw new InvalidDataException("Room enemy policy revision does not match prior state.");
                if (!MatchesSettingRevision(command, environmentSince, enemiesSince, roomEnemies))
                    throw new InvalidDataException("Session setting revision does not match prior state.");
                if (entry.Venue is not null) RestoreVenueEvent(events, entry, phaseSince, environmentSince, enemiesSince, roomEnemies, command!);
                if (command?.Action == ControlAction.SetEnvironment) environmentSince = entry.Sequence;
                if (command?.Action == ControlAction.SetEnemies) enemiesSince = entry.Sequence;
                roomEnemies = RoomEnemyRevisionsAfter(roomEnemies, command, entry.Sequence);
                combat.Prepare(CombatBefore(view, entry, authority), entry)();
                phaseSince = PhaseSince(view, next, phaseSince);
                view = next;
                if (IsAuthority(entry)) authority.Add(view);
                if (entry.RequestId.HasValue && !requests.TryAdd(entry.RequestId.Value, entry))
                    throw new InvalidDataException("Duplicate lifecycle request ID in persisted histories.");
            }
            if (view is null || !sessions.TryAdd(view.Id, new(view, [.. events], commands, combat, authority, phaseSince, environmentSince, enemiesSince, roomEnemies)))
                throw new InvalidDataException("Empty or duplicate session history.");
        }
        var active = Active().ToArray();
        var rooms = active.SelectMany(s => s.RoomIds).ToArray();
        var players = active.SelectMany(s => s.Players).Select(p => p.Id).ToArray();
        if (rooms.Distinct().Count() != rooms.Length || players.Distinct().Count() != players.Length)
            throw new InvalidDataException("Restored active sessions contain conflicting reservations.");
        RestoreIndependentSets();
        ValidateRestoredVenueTransitions();
    }

    public SessionView Create(SessionMode mode, int[] roomIds, Mission mission, OperatorIdentity? actor = null, Guid? requestId = null)
    {
        actor ??= OperatorIdentity.Internal;
        SessionProjection.ValidateCreation(new(mode, roomIds, mission));
        AccessPolicy.Manage(actor, mode, roomIds);
        ValidateRequestId(requestId);
        lock (gate)
        {
            var creation = new SessionCreated(mode, roomIds.Order().ToArray(), mission);
            var previous = Request(requestId, SessionEventKind.Created, actor);
            if (previous is not null)
            {
                if (System.Text.Json.JsonSerializer.Serialize(previous.Read<SessionCreated>(), JsonFormat.Options)
                    != System.Text.Json.JsonSerializer.Serialize(creation, JsonFormat.Options))
                    throw new InvalidOperationException("Request ID already used with different content.");
                return Snapshot(Find(previous.SessionId).View);
            }
            if (Active().Any(s => s.RoomIds.Intersect(roomIds).Any()))
                throw new InvalidOperationException("A requested room is already in use.");
            // Replayed histories and confirmed historical request keys retain the
            // original acceptance. Only a genuinely new reservation uses preflight.
            MissionLayout.RequireNewStart(mission, mode);
            var id = Guid.NewGuid();
            var entry = SessionEvent.Create(id, 1, SessionEventKind.Created,
                creation, actor, requestId);
            return Commit(null, entry);
        }
    }

    public SessionView Get(Guid id, OperatorIdentity? actor = null) => GetWithPhase(id, actor).View;

    public (SessionView View, long PhaseSinceSequence, ControlAction? VenueAction, long? VenueEnvironmentSequence, long? VenueEnemiesSequence,
        long EnvironmentSinceSequence)
        GetWithPhase(Guid id, OperatorIdentity? actor = null)
        => GetWithPhase(id, actor, out _);

    public (SessionView View, long PhaseSinceSequence, ControlAction? VenueAction, long? VenueEnvironmentSequence, long? VenueEnemiesSequence,
        long EnvironmentSinceSequence)
        GetWithPhase(Guid id, OperatorIdentity? actor, out long enemiesSinceSequence)
        => GetWithPhase(id, actor, out enemiesSinceSequence, out _);

    public (SessionView View, long PhaseSinceSequence, ControlAction? VenueAction, long? VenueEnvironmentSequence, long? VenueEnemiesSequence,
        long EnvironmentSinceSequence)
        GetWithPhase(Guid id, OperatorIdentity? actor, out long enemiesSinceSequence, out int? vrPauseRoomId)
        => GetWithPhase(id, actor, out enemiesSinceSequence, out vrPauseRoomId, out _);

    public (SessionView View, long PhaseSinceSequence, ControlAction? VenueAction, long? VenueEnvironmentSequence, long? VenueEnemiesSequence,
        long EnvironmentSinceSequence)
        GetWithPhase(Guid id, OperatorIdentity? actor, out long enemiesSinceSequence, out int? vrPauseRoomId,
            out ImmutableDictionary<int, long> roomEnemyRevisions)
    {
        lock (gate)
        {
            var history = Find(id);
            AccessPolicy.Read(actor ?? OperatorIdentity.Internal, history.View.RoomIds);
            enemiesSinceSequence = history.EnemiesSinceSequence;
            roomEnemyRevisions = history.RoomEnemyRevisions;
            var venue = history.Events[(int)history.PhaseSinceSequence - 1];
            vrPauseRoomId = VrPauseRoom(history);
            return (Snapshot(history.View), history.PhaseSinceSequence,
                venue.Venue is null ? null : venue.Read<ControlCommand>().Action,
                history.Events[(int)history.EnvironmentSinceSequence - 1].Venue is null ? null : history.EnvironmentSinceSequence,
                history.Events[(int)history.EnemiesSinceSequence - 1].Venue is null ? null : history.EnemiesSinceSequence,
                history.EnvironmentSinceSequence);
        }
    }

    public SessionView[] List(bool includeEnded = false, OperatorIdentity? actor = null)
    {
        lock (gate) return sessions.Values.Select(h => h.View)
            .Where(s => includeEnded || s.State != SessionState.Ended)
            .Where(s => AccessPolicy.CanRead(actor ?? OperatorIdentity.Internal, s.RoomIds))
            .OrderByDescending(s => s.CreatedAtUtc).Select(Snapshot).ToArray();
    }

    public SessionOverview GetOverview(Guid id, OperatorIdentity actor)
    {
        lock (gate)
        {
            var history = Find(id);
            AccessPolicy.Read(actor, history.View.RoomIds);
            var roomEnemyPolicySequences = history.View.CombatStream?.RoomEnemyPolicyVersion == 1
                && history.View.Mode == SessionMode.Linked && actor.Role != OperatorRole.GameServer
                ? history.View.RoomIds.Where(room => actor.Role != OperatorRole.RoomController || actor.RoomId == room)
                    .ToDictionary(room => room, room => RoomEnemyPolicySequence(room, history.EnemiesSinceSequence, history.RoomEnemyRevisions))
                : null;
            return new(Snapshot(history.View), Statistics(history), history.Events.TakeLast(20).ToArray(), roomEnemyPolicySequences,
                new(history.EnvironmentSinceSequence, EnemySettingSequence(history.EnemiesSinceSequence, history.RoomEnemyRevisions)));
        }
    }

    public SessionEvent[] Events(Guid id, long after = 0, int limit = 100, OperatorIdentity? actor = null)
    {
        if (after < 0 || limit is < 1 or > 500) throw new ArgumentException("Use after >= 0 and limit 1–500.");
        lock (gate)
        {
            var history = Find(id);
            AccessPolicy.Read(actor ?? OperatorIdentity.Internal, history.View.RoomIds);
            var start = (int)Math.Min(after, history.Events.Count);
            return history.Events.GetRange(start, Math.Min(limit, history.Events.Count - start)).ToArray();
        }
    }

    public SessionView Join(Guid sessionId, Guid playerId, string name, int roomId, HeadsetKind headset, OperatorIdentity? actor = null, Guid? requestId = null)
    {
        ValidateRequestId(requestId);
        lock (gate)
        {
            var history = Find(sessionId);
            actor ??= OperatorIdentity.Internal;
            AccessPolicy.Player(actor, history.View, roomId);
            var previous = Request(requestId, SessionEventKind.PlayerJoined, actor);
            if (previous is not null)
            {
                var joined = previous.Read<Player>();
                if (previous.SessionId != sessionId || joined.Id != playerId || joined.Name != name
                    || joined.RoomId != roomId || joined.Headset != headset)
                    throw new InvalidOperationException("Request ID already used with different content.");
                return Snapshot(history.View);
            }
            if (Active().Any(s => s.Players.Any(p => p.Id == playerId)))
                throw new InvalidOperationException("Player already belongs to a session.");
            if (history.View.Environment.Mode == ExperienceMode.MR && headset != HeadsetKind.Quest3)
                throw new InvalidOperationException("MR sessions currently require Quest 3 players.");
            var seat = Enumerable.Range(0, PlayersPerRoom)
                .FirstOrDefault(candidate => !history.View.Players.Any(p => p.RoomId == roomId && p.Seat == candidate), -1);
            return Commit(history, SessionEvent.Create(sessionId, history.View.Sequence + 1,
                SessionEventKind.PlayerJoined, new Player(playerId, name, roomId, headset, seat), actor, requestId));
        }
    }

    public void Leave(Guid sessionId, Guid playerId, OperatorIdentity? actor = null, Guid? requestId = null, Guid? expectedAdmissionId = null, bool requireAdmissionMatch = false)
    {
        ValidateRequestId(requestId);
        if (expectedAdmissionId == Guid.Empty) throw new ArgumentException("Expected admission must be a non-empty UUID.");
        lock (gate)
        {
            var history = Find(sessionId);
            actor ??= OperatorIdentity.Internal;
            AccessPolicy.Read(actor, history.View.RoomIds);
            var previous = Request(requestId, SessionEventKind.PlayerLeft, actor);
            if (previous is not null)
            {
                var left = previous.Read<PlayerLeft>();
                if (previous.SessionId != sessionId || left.PlayerId != playerId || left.ExpectedAdmissionId != expectedAdmissionId || left.ReplacementHeadset.HasValue)
                    throw new InvalidOperationException("Request ID already used with different content.");
                AccessPolicy.Player(actor, history.View, left.RoomId!.Value);
                return;
            }
            var player = history.View.Players.SingleOrDefault(p => p.Id == playerId)
                ?? throw new KeyNotFoundException("Player does not exist.");
            AccessPolicy.Player(actor, history.View, player.RoomId);
            if (requireAdmissionMatch && !expectedAdmissionId.HasValue)
                throw new ArgumentException("If-Match-Admission is required; reload the current roster before removing a player.");
            if (expectedAdmissionId.HasValue && expectedAdmissionId != player.AdmissionId)
                throw new InvalidOperationException("Player admission changed; reload the current roster.");
            Commit(history, SessionEvent.Create(sessionId, history.View.Sequence + 1,
                SessionEventKind.PlayerLeft, new PlayerLeft(playerId, player.RoomId, player.AdmissionId, expectedAdmissionId), actor, requestId));
        }
    }

    public CommandReceipt Execute(Guid id, ControlCommand command, OperatorIdentity? actor = null, long? readyMrSequence = null,
        long? readyVrSequence = null, VenueTrackingFrame? trackedVrStartFrame = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        SessionProjection.ValidateCommand(command);
        lock (gate)
        {
            var history = Find(id);
            actor ??= OperatorIdentity.Internal;
            AccessPolicy.Control(actor, history.View, command);
            if (history.Commands.TryGetValue(command.CommandId, out var previous))
            {
                if (previous.Read<ControlCommand>() != command || (previous.Actor ?? OperatorIdentity.Internal) != actor)
                    throw new InvalidOperationException("Command ID already used with different content.");
                return new(command.CommandId, previous.Sequence, true, Snapshot(history.View));
            }
            if (command.ExpectedSequence.HasValue && command.ExpectedSequence != history.View.Sequence)
                throw new InvalidOperationException("Session changed; refresh before issuing this command.");
            if (!MatchesRoomEnemyPolicy(command, history.EnemiesSinceSequence, history.RoomEnemyRevisions))
                throw new RoomEnemyPolicyChangedException();
            if (!MatchesSettingRevision(command, history.EnvironmentSinceSequence, history.EnemiesSinceSequence, history.RoomEnemyRevisions))
                throw new SessionSettingChangedException();
            if (command.Environment is { } environment && environment.Mode != history.View.Environment.Mode)
                throw new InvalidOperationException("Experience mode is fixed when a session is created.");
            if (command.Enemies is { } enemies && enemies.Count > history.View.Enemies.Count)
                MissionLayout.RequireEnemyCapacity(history.View, enemies.Count);
            if (RequiresMrReadiness(history.View, command.Action)
                && (readyMrSequence != history.View.Sequence || history.View.CombatStream?.Origin != CombatOrigin.GameServer
                    || history.View.Players.Any(player => player.Headset != HeadsetKind.Quest3)))
                throw new MixedRealityNotReadyException(command.Action);
            if (command.MrTrackingRoomId is { } room
                && (readyMrSequence != history.View.Sequence || history.View.State != SessionState.Running
                    || history.View.Environment.Mode != ExperienceMode.MR || !history.View.RoomIds.Contains(room)
                    || history.View.CombatStream?.Origin != CombatOrigin.GameServer))
                throw new MixedRealityTrackingPauseException();
            if (command.VrParticipationRoomId is { } vrRoom
                && (readyVrSequence != history.View.Sequence || history.View.State != SessionState.Running
                    || history.View.Environment.Mode != ExperienceMode.VR || !history.View.RoomIds.Contains(vrRoom)
                    || history.View.CombatStream is null))
                throw new VrParticipationPauseException();
            if (command.Action == ControlAction.Resume && VrPauseRoom(history) is not null
                && readyVrSequence != history.View.Sequence)
                throw new VrParticipationResumeException();
            if (command.RequireTrackedStart && !MatchesTrackedVrStartFrame(history.View, trackedVrStartFrame))
                throw new TrackedVrStartException();
            var entry = SessionEvent.Create(id, history.View.Sequence + 1, SessionEventKind.ControlApplied, command, actor,
                trackedVrStartFrame: command.RequireTrackedStart ? trackedVrStartFrame : null);
            var updated = Commit(history, entry);
            return new(command.CommandId, entry.Sequence, false, updated);
        }
    }

    public static bool RequiresMrReadiness(SessionView session, ControlAction action) =>
        session.Environment.Mode == ExperienceMode.MR && (action, session.State) is
            (ControlAction.Begin, SessionState.Preparing) or (ControlAction.Resume, SessionState.Paused);

    public static bool UsesTrackedVrStart(SessionView session) => session.Environment.Mode == ExperienceMode.VR
        && session.State == SessionState.Preparing && session.CombatStream?.Origin == CombatOrigin.GameServer;

    internal static bool MatchesTrackedVrStartFrame(SessionView session, VenueTrackingFrame? frame) => UsesTrackedVrStart(session)
        && frame is { WorldSequence: > 0, ElapsedMilliseconds: >= 0 } && frame.StreamId == session.CombatStream!.StreamId;

    public TrackedVrStartEvidence? ReadTrackedVrStart(Guid id, OperatorIdentity actor)
    {
        lock (gate)
        {
            var history = Find(id);
            AccessPolicy.Manage(actor, history.View.Mode, history.View.RoomIds);
            var entry = FindBeginEvent(history);
            return entry?.TrackedVrStartFrame is { } frame ? new(entry.Sequence, frame) : null;
        }
    }

    private static SessionEvent? FindBeginEvent(History history) => history.View.StartedAtUtc is { } started
        ? history.Events.FirstOrDefault(entry => entry.RecordedAtUtc == started && entry.Kind == SessionEventKind.ControlApplied
            && entry.Read<ControlCommand>().Action == ControlAction.Begin) : null;

    private static int? VrPauseRoom(History history) =>
        history.View.State == SessionState.Paused && history.View.Environment.Mode == ExperienceMode.VR
            ? history.Events[(int)history.PhaseSinceSequence - 1].Read<ControlCommand>().VrParticipationRoomId : null;

    public void End(Guid id, OperatorIdentity? actor = null) => Execute(id, new(Guid.NewGuid(), ControlAction.End), actor);

    public SessionStatistics Statistics(Guid id, OperatorIdentity? actor = null)
    {
        lock (gate)
        {
            var history = Find(id);
            AccessPolicy.Read(actor ?? OperatorIdentity.Internal, history.View.RoomIds);
            return Statistics(history);
        }
    }

    public RosterDepartureEvidence ReadRosterDepartures(Guid id, long throughSequence, OperatorIdentity actor)
    {
        if (actor.Role != OperatorRole.Master) throw new AccessDeniedException("Roster departures require the master control desk.");
        lock (gate)
        {
            var history = Find(id);
            AccessPolicy.Validate(actor);
            var session = history.View;
            if (session.State != SessionState.Ended || session.Sequence != throughSequence || session.CombatStream is not { Sealed: true } stream)
                throw new InvalidOperationException("Roster departures require the original sealed session revision.");
            var end = history.Events[checked((int)history.PhaseSinceSequence - 1)];
            var absent = Statistics(history).Players.Select(player => player.PlayerId).Except(session.Players.Select(player => player.Id)).ToHashSet();
            var admissions = new Dictionary<Guid, (Guid Id, int RoomId, long Sequence)>();
            var departures = new Dictionary<Guid, RosterDeparture>();
            foreach (var entry in history.Events.Take(checked((int)end.Sequence - 1)))
            {
                if (entry.Kind == SessionEventKind.PlayerJoined)
                {
                    var player = entry.Read<Player>();
                    if (!absent.Contains(player.Id)) continue;
                    admissions[player.Id] = (entry.EventId, player.RoomId, entry.Sequence);
                    departures.Remove(player.Id);
                }
                else if (entry.Kind == SessionEventKind.PlayerLeft)
                {
                    var left = entry.Read<PlayerLeft>();
                    if (admissions.Remove(left.PlayerId, out var admission))
                        departures[left.PlayerId] = new(left.PlayerId, admission.Id, admission.RoomId, admission.Sequence, entry.Sequence);
                }
            }
            return new(1, id, stream.StreamId, throughSequence, end.Sequence,
                departures.Values.OrderBy(player => player.RoomId).ThenBy(player => player.PlayerId).ToArray());
        }
    }

    public CombatReceipt ReportCombat(Guid id, CombatReport report, OperatorIdentity? actor = null)
    {
        actor ??= OperatorIdentity.Internal;
        AccessPolicy.ReportCombat(actor);
        CombatLedger.Validate(report);
        lock (gate)
        {
            var history = Find(id);
            if (history.View.CombatStream is not null) throw new InvalidOperationException("Use the bound ordered combat stream for this session.");
            var previous = history.Combat.Find(report.ReportId);
            if (previous is not null)
            {
                if (previous.Read<CombatReport>() != report || previous.Actor != actor)
                    throw new InvalidOperationException("Report ID already used with different content or source identity.");
                return new(report.ReportId, previous.Sequence, true, history.Combat.Snapshot(id, history.View.Sequence));
            }
            var entry = SessionEvent.Create(id, history.View.Sequence + 1, SessionEventKind.CombatRecorded, report, actor);
            Commit(history, entry);
            return new(report.ReportId, entry.Sequence, false, history.Combat.Snapshot(id, entry.Sequence));
        }
    }

    public RoomView[] Rooms(OperatorIdentity? actor = null)
    {
        lock (gate) return Enumerable.Range(1, RoomCount)
            .Where(id => AccessPolicy.CanRead(actor ?? OperatorIdentity.Internal, [id])).Select(id =>
        {
            var session = Active().SingleOrDefault(s => s.RoomIds.Contains(id));
            return new RoomView(id, PlayersPerRoom, session?.Id, session?.Players.Count(p => p.RoomId == id) ?? 0);
        }).ToArray();
    }

    private SessionView Commit(History? previous, SessionEvent entry)
    {
        var view = SessionProjection.Apply(previous?.View, entry);
        var combat = previous?.Combat ?? new CombatLedger();
        var authority = previous?.Authority ?? [];
        var applyCombat = combat.Prepare(CombatBefore(previous?.View, entry, authority), entry);
        eventStore.Append(entry); // Memory advances only after the durable append succeeds.
        applyCombat();
        RememberCommitted(previous, entry, view, combat, authority);
        return Snapshot(view);
    }

    private void RememberCommitted(History? previous, SessionEvent entry, SessionView view, CombatLedger combat, List<SessionView> authority)
    {
        var events = previous?.Events ?? [];
        var commands = previous?.Commands ?? [];
        events.Add(entry);
        var command = entry.Kind == SessionEventKind.ControlApplied ? entry.Read<ControlCommand>() : null;
        if (command is not null) commands.Add(command.CommandId, entry);
        if (IsAuthority(entry)) authority.Add(view);
        sessions[entry.SessionId] = new(view, events, commands, combat, authority,
            PhaseSince(previous?.View, view, previous?.PhaseSinceSequence ?? 0),
            command?.Action == ControlAction.SetEnvironment ? entry.Sequence : previous?.EnvironmentSinceSequence ?? 1,
            command?.Action == ControlAction.SetEnemies ? entry.Sequence : previous?.EnemiesSinceSequence ?? 1,
            RoomEnemyRevisionsAfter(previous?.RoomEnemyRevisions ?? ImmutableDictionary<int, long>.Empty, command, entry.Sequence));
        if (entry.RequestId.HasValue) requests.Add(entry.RequestId.Value, entry);
    }

    private static ImmutableDictionary<int, long> RoomEnemyRevisionsAfter(ImmutableDictionary<int, long> revisions,
        ControlCommand? command, long sequence) => command?.Action switch
    {
        ControlAction.SetEnemies => revisions.Clear(),
        ControlAction.SetRoomEnemies => revisions.SetItem(command.RoomEnemyPolicy!.RoomId, sequence),
        _ => revisions
    };

    private static long RoomEnemyPolicySequence(int room, long enemiesSince, ImmutableDictionary<int, long> revisions) =>
        revisions.GetValueOrDefault(room, enemiesSince);

    private static bool MatchesRoomEnemyPolicy(ControlCommand? command, long enemiesSince, ImmutableDictionary<int, long> revisions) =>
        command?.RoomEnemyPolicy is not { ExpectedPolicySequence: long expected } change
        || expected == RoomEnemyPolicySequence(change.RoomId, enemiesSince, revisions);

    private static long EnemySettingSequence(long enemiesSince, ImmutableDictionary<int, long> revisions) =>
        revisions.Values.DefaultIfEmpty(enemiesSince).Max();

    private static bool MatchesSettingRevision(ControlCommand? command, long environmentSince, long enemiesSince,
        ImmutableDictionary<int, long> revisions) =>
        command?.ExpectedSettingSequence is not long expected || expected == (command.Action == ControlAction.SetEnvironment
            ? environmentSince : EnemySettingSequence(enemiesSince, revisions));

    private static long PhaseSince(SessionView? previous, SessionView current, long phaseSince) =>
        previous?.State == current.State ? phaseSince : current.Sequence;

    private static void ValidateRequestId(Guid? requestId)
    {
        if (requestId == Guid.Empty) throw new ArgumentException("Request ID must be a non-empty UUID.");
    }

    private SessionEvent? Request(Guid? requestId, SessionEventKind kind, OperatorIdentity actor)
    {
        if (!requestId.HasValue || !requests.TryGetValue(requestId.Value, out var previous)) return null;
        if (previous.Kind != kind || previous.Actor != actor)
            throw new InvalidOperationException("Request ID already used for another operation or identity.");
        return previous;
    }

    private IEnumerable<SessionView> Active() => sessions.Values.Select(h => h.View).Where(s => s.State != SessionState.Ended);
    private History Find(Guid id) => sessions.TryGetValue(id, out var history)
        ? history : throw new KeyNotFoundException("Session does not exist.");
    private static SessionView Snapshot(SessionView session) => session with
    {
        RoomIds = [.. session.RoomIds], Players = [.. session.Players],
        RoomEnemyPolicies = session.RoomEnemyPolicies?.ToArray(),
        Mission = session.Mission with { Definition = session.Mission.Definition with { Props = [.. session.Mission.Definition.Props] } }
    };
}
