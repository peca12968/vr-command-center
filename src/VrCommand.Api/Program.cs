using System.Security.Cryptography;
using System.Text.Json.Serialization;
using VrCommand.Core;
using VrCommand.Persistence;
using VrCommand.Api;

using var controlHttps = ControlHttps.Load();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
});
controlHttps?.Configure(builder);
var operatorKeyFile = builder.Configuration["OperatorKeyFile"];
if (!string.IsNullOrWhiteSpace(operatorKeyFile))
    builder.Configuration.AddJsonFile(Path.GetFullPath(operatorKeyFile), optional: false, reloadOnChange: false)
        .AddEnvironmentVariables().AddCommandLine(args);
OperatorAuthentication authentication;
try { authentication = new(builder.Configuration); }
catch (OperatorConfigurationException error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false)));
var dataDirectory = Path.GetFullPath(builder.Configuration["DataDirectory"]
    ?? Path.Combine(builder.Environment.ContentRootPath, "data", "missions"));
builder.Services.AddSingleton(_ => new SqliteMissionLibrary(dataDirectory));
var ticketSigner = new PlayerJoinTicketSigner(PlayerTicketKey.Load(Path.GetDirectoryName(dataDirectory)!,
    builder.Configuration["PlayerTicketSigningKey"]));
var sessionDirectory = Path.GetFullPath(builder.Configuration["SessionDataDirectory"]
    ?? Path.Combine(Path.GetDirectoryName(dataDirectory)!, "sessions"));
if (string.Equals(Path.TrimEndingDirectorySeparator(dataDirectory), Path.TrimEndingDirectorySeparator(sessionDirectory),
    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
    throw new InvalidOperationException("Mission and session data directories must be separate.");
builder.Services.AddSingleton(_ => new SqliteSessionEventStore(sessionDirectory));
Guid? controlInstanceId = Guid.TryParseExact(builder.Configuration["ControlInstanceId"], "D", out var configuredInstance)
    && configuredInstance != Guid.Empty ? configuredInstance : null;
builder.Services.AddSingleton(services => new SessionManager(services.GetRequiredService<SqliteSessionEventStore>()));
builder.Services.AddSingleton(services => new WorldRecordings(sessionDirectory, services.GetRequiredService<SessionManager>()));
builder.Services.AddHostedService<MissionClockService>();
var app = builder.Build();
ControlPipeLifetime.Attach(app, builder.Configuration["ControlPipeToken"]);
// Fail startup on inconsistent persisted histories, before reporting a healthy service.
try
{
    app.Services.GetRequiredService<SessionManager>();
    app.Services.GetRequiredService<SqliteMissionLibrary>();
    app.Services.GetRequiredService<WorldRecordings>();
}
catch (StoreWriterLeaseException error)
{
    Console.Error.WriteLine(error.Message);
    await app.DisposeAsync();
    return 1;
}
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

app.Use(async (context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (context.Request.Path.StartsWithSegments("/console"))
    {
        context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; connect-src 'self' blob:; img-src 'self' data:; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
        context.Response.Headers.CacheControl = "no-store";
    }
    await next(context);
});
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        if (context.Context.Request.Path.Equals(WorldRoutes.OfflinePlayerPath, StringComparison.OrdinalIgnoreCase))
            context.Context.Response.Headers.ContentDisposition = $"attachment; filename={WorldRoutes.OfflinePlayerName}";
    }
});

app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        var identity = authentication.Authenticate(context.Request.Headers.Authorization.ToString());
        if (identity is null)
        {
            context.Response.StatusCode = 401;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            await context.Response.WriteAsJsonAsync(new { error = "Operator authentication required." });
            return;
        }
        context.Items[typeof(OperatorIdentity)] = identity;
    }
    await next(context);
});

app.Use(async (context, next) =>
{
    try { await next(context); }
    catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException or AccessDeniedException)
    {
        context.Response.StatusCode = ex switch
        {
            ArgumentException => 400,
            AccessDeniedException => 403,
            KeyNotFoundException => 404,
            _ => 409
        };
        if (ex is MissionLayoutRejectedException { RoomId: int roomId } roomLayout)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, roomId, layout = roomLayout.Report });
        else if (ex is MissionLayoutRejectedException layout)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, layout = layout.Report });
        else if (ex is EnemyCapacityExceededException capacity)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "enemy-capacity-exceeded", maxCount = capacity.MaxCount });
        else if (ex is RoomEnemyPolicyChangedException)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "room-enemy-policy-changed" });
        else if (ex is SessionSettingChangedException)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "setting-revision-changed" });
        else if (ex is MixedRealityNotReadyException mr)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message,
                code = mr.Action == ControlAction.Resume ? "mr-resume-readiness-required" : "mr-readiness-required" });
        else if (ex is MixedRealityTrackingPauseException)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "mr-tracking-pause-no-witness" });
        else if (ex is VrParticipationPauseException)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "vr-participation-pause-no-witness" });
        else if (ex is VrParticipationResumeException)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "vr-participation-resume-not-ready" });
        else if (ex is TrackedVrStartException)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "tracked-vr-start-not-ready" });
        else if (ex is MixedRealityAlignmentRequiredException)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "mr-alignment-required" });
        else if (ex is IndependentRoomsOccupiedException occupied)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "independent-rooms-occupied", roomIds = occupied.RoomIds });
        else if (ex is VenueRosterSeatConflict seat)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "venue-roster-seat-conflict", roomId = seat.RoomId, seat = seat.Seat });
        else if (ex is MrVenueBundleConflict venue)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = venue.Code, roomId = venue.RoomId });
        else if (ex is VrVenueTicketConflict vrVenue)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = vrVenue.Code, roomId = vrVenue.RoomId });
        else if (ex is TicketSourceUnavailableException)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "ticket-source-unavailable" });
        else if (ex is TicketEndpointMismatchException)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "ticket-endpoint-mismatch" });
        else if (ex is VenuePhaseChangedException changed)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "venue-phase-changed", roomIds = changed.RoomIds });
        else if (ex is VenuePauseNotObservedException waiting)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "venue-pause-not-observed", roomIds = waiting.RoomIds });
        else if (ex is VenueResumeNotReadyException notReady)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "venue-resume-not-ready", roomIds = notReady.RoomIds });
        else if (ex is VenueBeginSeatDetailsException blockedBegin)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "venue-begin-not-ready",
                roomIds = blockedBegin.RoomIds, blockedRooms = blockedBegin.BlockedRooms });
        else if (ex is VenueBeginNotReadyException beginNotReady)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "venue-begin-not-ready", roomIds = beginNotReady.RoomIds });
        else if (ex is VenueReportsNotReadyException reportsNotReady)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = "venue-reports-not-ready", roomIds = reportsNotReady.RoomIds });
        else if (ex is VenueFieldEvidenceNotReadyException fieldNotReady)
            await context.Response.WriteAsJsonAsync(new { error = ex.Message, code = fieldNotReady.Code, roomIds = fieldNotReady.RoomIds });
        else await context.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
});

app.MapGet("/", () => new { service = "VR Command Center", stage = "VR mission placement preflight and Quest connection integration prototype", version = "0.31.0", guardedCombatStreamVersion = 1, venueStreamBatchVersion = 1, layoutProfile = "vr-room-v1", worldAssetSets = new[] { VrCommand.Simulation.WorldAssetSets.Legacy, VrCommand.Simulation.WorldAssetSets.FieldProps, VrCommand.Simulation.WorldAssetSets.ServiceRifle, VrCommand.Simulation.WorldAssetSets.Combatants, VrCommand.Simulation.WorldAssetSets.WeaponActions, VrCommand.Simulation.WorldAssetSets.ArmedCombatants, VrCommand.Simulation.WorldAssetSets.CombatEffects, VrCommand.Simulation.WorldAssetSets.PlayerFire, VrCommand.Simulation.WorldAssetSets.PlayerBody, VrCommand.Simulation.WorldAssetSets.RefinedFieldProps }, enemyPresentationVersion = 1, weaponPresentationVersion = 1, enemyFireVersion = 1, playerFireVersion = 1, combatAudioVersion = 1, playerPresentationVersion=1 });
app.MapWorldRoutes();
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapGet("/api/me", (HttpContext context) => Actor(context));
app.MapGet("/api/rooms", (SessionManager manager, HttpContext context) => manager.Rooms(Actor(context)));
app.MapGet("/api/rooms/{roomId:int}/hardware-environment", (int roomId, Guid? sampleId, SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return manager.ReadCurrentHardwareEnvironment(roomId, Actor(context)) with { SampleId = sampleId };
});
if (controlHttps is not null)
{
    var networkProof = new OperatorNetworkProof();
    app.MapGet("/api/operator-network/witness", (HttpContext context, Guid challenge) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var peer = context.Features.Get<OperatorNetworkPeer>() ?? throw new ArgumentException("Use the direct venue HTTPS listener.");
        return networkProof.Issue(Actor(context), challenge, peer, DateTimeOffset.UtcNow);
    });
    app.MapPost("/api/operator-network/verify", async (HttpContext context) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var actor = Actor(context);
        if (actor.Role != OperatorRole.Master) throw new AccessDeniedException("Workstation verification requires the master control desk.");
        var peer = context.Features.Get<OperatorNetworkPeer>() ?? throw new ArgumentException("Use the direct venue HTTPS listener.");
        var request = await DeploymentJson.Read<OperatorNetworkSubmission>(context.Request, 8192,
            "Invalid workstation verification submission.", context.RequestAborted, completeFile: true);
        try { return Results.Ok(networkProof.Verify(actor, request.Challenge, peer, request.Inventory, request.Witnesses, DateTimeOffset.UtcNow)); }
        catch (OperatorNetworkWitnessException error)
        {
            return Results.BadRequest(new { code = "operator-network-witnesses-rejected", error = error.Message, issues = error.Issues });
        }
    });
}
app.MapGet("/api/missions", (SqliteMissionLibrary store, HttpContext context) => store.List(Actor(context)));
app.MapGet("/api/mission-library", (SqliteMissionLibrary store, HttpContext context) => store.Heads(Actor(context)));
app.MapGet("/api/venue/mission-plans", (SqliteMissionLibrary store, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return store.VenuePlans(Actor(context));
});
app.MapGet("/api/venue/mission-plans/{id:guid}", (Guid id, SqliteMissionLibrary store, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return store.VenuePlan(id, Actor(context));
});
app.MapPost("/api/venue/mission-plans", (VenueMissionPlanDraft draft, SqliteMissionLibrary store, HttpContext context) =>
{
    var actor = Actor(context);
    AccessPolicy.AuthorMission(actor);
    context.Response.Headers.CacheControl = "no-store";
    var id = RequestId(context) ?? throw new ArgumentException("Idempotency-Key is required for saving a venue mission plan.");
    return store.SaveVenuePlan(draft, actor, id);
});
app.MapGet("/api/missions/{id:guid}", (Guid id, SqliteMissionLibrary store, HttpContext context) => store.Get(id, Actor(context)));
app.MapGet("/api/missions/{id:guid}/template", (Guid id, SqliteMissionLibrary store, HttpContext context) =>
{
    var actor = Actor(context);
    AccessPolicy.AuthorMission(actor);
    var template = MissionTemplate.Export(store.Get(id, actor));
    context.Response.Headers.CacheControl = "no-store";
    return Results.File(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(template, JsonFormat.Options),
        "application/json", $"vr-mission-template-{id:D}.json");
});
app.MapPost("/api/mission-templates/check-file", async (HttpContext context) =>
{
    AccessPolicy.AuthorMission(Actor(context));
    context.Response.Headers.CacheControl = "no-store";
    return await MissionTemplate.Check(context.Request, context.RequestAborted);
});
app.MapGet("/api/missions/{id:guid}/layout", (Guid id, SessionMode? mode, SqliteMissionLibrary store, HttpContext context) =>
    MissionLayout.Inspect(store.Get(id, Actor(context)), mode ?? SessionMode.Independent));
app.MapPost("/api/mission-layout", (MissionLayoutRequest request, HttpContext context) =>
{
    AccessPolicy.AuthorMission(Actor(context));
    return MissionLayout.Inspect(request);
});
app.MapPost("/api/room-alignment", (RoomAlignmentRequest request, HttpContext context) =>
{
    AccessPolicy.AuthorMission(Actor(context));
    context.Response.Headers.CacheControl = "no-store";
    return RoomAlignment.Solve(request);
});
app.MapPost("/api/room-alignment/check-file", async (HttpContext context) =>
{
    AccessPolicy.AuthorMission(Actor(context));
    context.Response.Headers.CacheControl = "no-store";
    if (context.Request.ContentLength is 0 or > RoomAlignment.MaxFileBytes)
        throw new ArgumentException("Use a room alignment export up to 16 KiB.");
    var bytes = new byte[RoomAlignment.MaxFileBytes + 1];
    var count = await context.Request.Body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, context.RequestAborted);
    return RoomAlignment.CheckFile(bytes.AsSpan(0, count));
});
app.MapGet("/api/missions/{id:guid}/version", (Guid id, SqliteMissionLibrary store, HttpContext context) => store.Version(id, Actor(context)));
app.MapGet("/api/missions/{id:guid}/history", (Guid id, int? before, int? limit, SqliteMissionLibrary store, HttpContext context) => store.History(id, before, limit ?? 20, Actor(context)));
app.MapPost("/api/missions", (MissionDraft draft, SqliteMissionLibrary store, HttpContext context) =>
{
    AccessPolicy.AuthorMission(Actor(context));
    var mission = store.Create(draft, Actor(context), RequestId(context));
    return Results.Created($"/api/missions/{mission.Id}", mission);
});
app.MapPost("/api/missions/{id:guid}/revisions", (Guid id, MissionDraft draft, SqliteMissionLibrary store, HttpContext context) =>
{
    AccessPolicy.AuthorMission(Actor(context));
    var mission = store.Revise(id, draft, Actor(context), RequestId(context) ?? throw new ArgumentException("Idempotency-Key is required for mission revisions."));
    return Results.Created($"/api/missions/{mission.Id}", mission);
});
app.MapPost("/api/sessions", (CreateSession request, SqliteMissionLibrary store, SessionManager manager, HttpContext context) =>
{
    var session = manager.Create(request.Mode, request.RoomIds, store.Get(request.MissionId, Actor(context)), Actor(context), RequestId(context));
    return Results.Created($"/api/sessions/{session.Id}", session);
});
app.MapPost("/api/sessions/independent-set", (CreateIndependentSet request, SqliteMissionLibrary store, SessionManager manager, HttpContext context) =>
{
    var actor = Actor(context);
    AccessPolicy.AuthorMission(actor);
    var key = RequestId(context) ?? throw new ArgumentException("Idempotency-Key is required for five independent sessions.");
    IndependentSessionSet receipt;
    if (request.MissionId is Guid missionId && missionId != Guid.Empty && request.Rooms is null)
        receipt = manager.CreateIndependentSet(store.Get(missionId, actor), actor, key);
    else if (request.MissionId is null && request.Rooms is { Length: SessionManager.RoomCount } rooms
        && rooms.All(room => room is not null && room.MissionId != Guid.Empty)
        && rooms.Select(room => room.RoomId).Order().SequenceEqual(Enumerable.Range(1, SessionManager.RoomCount)))
    {
        var missions = rooms.Select(room => room.MissionId).Distinct().ToDictionary(id => id, id => store.Get(id, actor));
        receipt = manager.CreateIndependentSet(rooms.OrderBy(room => room.RoomId).Select(room => missions[room.MissionId]).ToArray(), actor, key);
    }
    else throw new ArgumentException("Use a saved mission ID for all five rooms or assign one saved mission to each room.");
    context.Response.Headers.CacheControl = "no-store";
    return Results.Json(receipt, statusCode: receipt.Duplicate ? StatusCodes.Status200OK : StatusCodes.Status201Created);
});
app.MapGet("/api/sessions/{id:guid}", (Guid id, SessionManager manager, HttpContext context) => manager.Get(id, Actor(context)));
app.MapGet("/api/sessions/{id:guid}/overview", (Guid id, SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return manager.GetOverview(id, Actor(context));
});
app.MapGet("/api/sessions", (bool? includeEnded, SessionManager manager, HttpContext context) => manager.List(includeEnded ?? false, Actor(context)));
app.MapGet("/api/sessions/{id:guid}/events", (Guid id, long? after, int? limit, SessionManager manager, HttpContext context) =>
    manager.Events(id, after ?? 0, limit ?? 100, Actor(context)));
app.MapGet("/api/sessions/{id:guid}/rooms/{roomId:int}/hardware-feedback", (Guid id, int roomId, long? after, bool? includeBindings, SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return manager.ReadHardwareFeedback(id, roomId, after, Actor(context), includeBindings == true);
});
app.MapGet("/api/sessions/{id:guid}/rooms/{roomId:int}/hardware-environment", (Guid id, int roomId, SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return manager.ReadHardwareEnvironment(id, roomId, Actor(context));
});
app.MapPost("/api/sessions/{id:guid}/commands", (Guid id, ControlCommand command, WorldRecordings worlds, HttpContext context) =>
    worlds.ExecuteCommand(id, command, Actor(context)));
app.MapGet("/api/venue/phase", (SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return manager.ReadVenuePhase(Actor(context));
});
app.MapGet("/api/venue/hardware-environment", (Guid? sampleId, SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return manager.ReadVenueHardwareEnvironment(Actor(context)) with { SampleId = sampleId };
});
app.MapGet("/api/venue/hardware-bindings", (SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return manager.ReadVenueHardwareBindings(Actor(context));
});
app.MapGet("/api/venue/hardware-events.zip", (SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var archive = VenueHardwareEvents.Export(manager, Actor(context),
        context.Request.Query["sessionId"].ToArray(), context.RequestAborted);
    return Results.File(archive, "application/zip", "vr-command-hardware-events-v1.zip");
});
app.MapGet("/api/venue/server-plan", (SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return manager.ReadVenueServerPlan(Actor(context));
});
app.MapPost("/api/venue/server-launch-review", async (WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var actor = Actor(context);
    if (actor.Role != OperatorRole.Master) throw new AccessDeniedException("Launch review requires the master operator.");
    var input = await DeploymentJson.Read<VenueLaunchReviewRequest>(context.Request, 4096,
        "Provide the original venue launch identities.", context.RequestAborted, completeFile: true);
    try { return Results.Ok(worlds.ReadVenueLaunch(input, actor, controlInstanceId)); }
    catch (VenueLaunchInstanceMismatchException error)
    {
        return Results.Conflict(new { code = "venue-launch-instance-mismatch", error = error.Message });
    }
});
app.MapGet("/api/venue/closure", (bool? includeScores, bool? includeDebriefReceipts, WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return worlds.ReadVenueClosure(Actor(context), includeScores == true, includeDebriefReceipts == true);
});
app.MapGet("/api/venue/closure/history", (Guid? before, int? limit, SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return manager.ReadVenueEndHistory(before, limit ?? 20, Actor(context));
});
app.MapGet("/api/venue/closure/{id:guid}", (Guid id, bool? includeScores, bool? includeDebriefReceipts, WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return worlds.ReadVenueClosure(Actor(context), includeScores == true, includeDebriefReceipts == true, id);
});
app.MapGet("/api/venue/closure/{id:guid}/independent-plan", (Guid id, SessionManager manager, SqliteMissionLibrary store, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var actor = Actor(context);
    var batch = manager.ReadVenueEnd(id, actor);
    var sessions = batch.Sessions.Select(applied => manager.Get(applied.SessionId, actor))
        .OrderBy(session => session.RoomIds[0]).ToArray();
    if (sessions.Any(session => session.Mode != SessionMode.Independent || session.State != SessionState.Ended || session.RoomIds.Length != 1)
        || !sessions.Select(session => session.RoomIds[0]).SequenceEqual(Enumerable.Range(1, SessionManager.RoomCount)))
        throw new InvalidOperationException("The End batch must contain one independent session for each of the five rooms.");

    return new
    {
        batch.RequestId,
        Rooms = sessions.Select(session => new { RoomId = session.RoomIds[0], SessionId = session.Id, Revision = store.Version(session.Mission.Id, actor) }).ToArray()
    };
});
app.MapGet("/api/venue/closure/{id:guid}/linked-plan", (Guid id, SessionManager manager, SqliteMissionLibrary store, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var actor = Actor(context);
    var batch = manager.ReadVenueEnd(id, actor);
    if (batch.Sessions.Length != 1)
        throw new InvalidOperationException("The End batch must contain one linked session covering all five rooms.");
    var session = manager.Get(batch.Sessions[0].SessionId, actor);
    if (session.Mode != SessionMode.Linked || session.State != SessionState.Ended
        || !session.RoomIds.SequenceEqual(Enumerable.Range(1, SessionManager.RoomCount)))
        throw new InvalidOperationException("The End batch must contain one linked session covering all five rooms.");

    return new { batch.RequestId, SessionId = session.Id, session.RoomIds, Revision = store.Version(session.Mission.Id, actor) };
});
app.MapMethods("/api/venue/closure/{id:guid}/reports.zip", [HttpMethods.Get, HttpMethods.Head], (Guid id, bool? includeScores, SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var report = manager.FinalVenueReports(id, Actor(context));
    return ArchiveWithDigest(context, FinalReportCsv.EncodeVenueBundle(report, includeScores == true), $"vr-command-venue-reports-v1-{report.RequestId:D}.zip");
});
app.MapMethods("/api/venue/closure/{id:guid}/player-reports.zip", [HttpMethods.Get, HttpMethods.Head], (Guid id, SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var report = manager.FinalVenueReports(id, Actor(context));
    return ArchiveWithDigest(context, FinalReportCsv.EncodeVenuePlayerReports(report), $"vr-command-venue-player-reports-v1-{id:D}.zip");
});
app.MapGet("/api/venue/closure/{id:guid}/scores.csv", (Guid id, SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var scores = VenueBattleScores.From(manager.FinalVenueReports(id, Actor(context)));
    return Results.File(FinalReportCsv.EncodeVenueScores(scores), "text/csv; charset=utf-8", $"vr-command-venue-scores-v1-{id:D}.csv");
});
app.MapGet("/api/venue/closure/{id:guid}/rooms/{roomId:int}/report.csv", (Guid id, int roomId, SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var report = manager.FinalVenueRoomReport(id, roomId, Actor(context));
    return Results.File(FinalReportCsv.Encode(report), "text/csv; charset=utf-8", FinalReportCsv.FileName(report.SessionId, roomId));
});
app.MapGet("/api/venue/closure/{id:guid}/replay-at", (Guid id, Guid fromSessionId, long fromFrame, int roomId,
    WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return Results.Json(worlds.ReadVenueReplayAt(id, fromSessionId, fromFrame, roomId, Actor(context)), WorldJson.Options);
});
app.MapGet("/api/venue/closure/{id:guid}/replay-at-tick", (Guid id, Guid fromSessionId, long fromFrame, int roomId,
    WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return Results.Json(worlds.ReadVenueReplayAtTick(id, fromSessionId, fromFrame, roomId, Actor(context)), WorldJson.Options);
});
app.MapGet("/api/venue/closure/{id:guid}/field-evidence.zip", (Guid id, bool? includeDebriefReceipts, WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var evidence = worlds.ReadVenueFieldEvidence(id, Actor(context), includeDebriefReceipts == true);
    var name = evidence.Receipts is null ? "field" : "field-with-receipts";
    return Results.File(evidence.Encode(), "application/zip", $"vr-command-venue-{name}-v1-{id:D}.zip");
});
app.MapGet("/api/venue/closure/{id:guid}/debrief-receipts.json", (Guid id, WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var snapshot = worlds.ExportVenueDebriefReceipts(id, Actor(context));
    return Results.File(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonFormat.Options), "application/json",
        $"vr-command-venue-debrief-receipts-v1-{id:D}.json");
});
app.MapGet("/api/venue/closure/{id:guid}/sessions/{sessionId:guid}/departed-players", (Guid id, Guid sessionId,
    WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return worlds.ReadVenueDepartedPlayers(id, sessionId, Actor(context));
});
app.MapGet("/api/venue/closure/{id:guid}/debrief-seats", (Guid id, WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return worlds.ReadVenueDebriefBatchSeats(id, Actor(context));
});
app.MapGet("/api/venue/closure/{id:guid}/rooms/{roomId:int}/debrief-receipts", (Guid id, int roomId, bool? includeScores, bool? includePlayerIds,
    WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return worlds.ReadVenueDebriefSeats(id, roomId, Actor(context), includeScores == true, includePlayerIds == true);
});
app.MapGet("/api/venue/closure/{id:guid}/rooms/{roomId:int}/seats/{seat:int}/report.csv", (Guid id, int roomId, int seat,
    WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var report = worlds.ReadVenueDebriefSeatReport(id, roomId, seat, Actor(context));
    return Results.File(FinalReportCsv.Encode(report), "text/csv; charset=utf-8",
        FinalReportCsv.FileName(report.SessionId, report.Players[0].PlayerId));
});
app.MapPost("/api/venue/phase", (VenuePhaseRequest request, WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var actor = Actor(context);
    if (actor.Role != OperatorRole.Master) throw new AccessDeniedException("Venue phase operations require the master operator.");
    var key = RequestId(context) ?? throw new ArgumentException("Idempotency-Key is required for venue phase changes.");
    return worlds.ExecuteVenuePhase(request.Action, request.Targets, key, actor, request.Environment, request.EnemyPolicy,
        request.RequireFullTracking, request.RequireFullParticipation, request.RoomIds, request.PlayersPerRoom);
});
app.MapGet("/api/sessions/{id:guid}/statistics", (Guid id, SessionManager manager, HttpContext context) =>
    manager.Statistics(id, Actor(context)));
app.MapGet("/api/sessions/{id:guid}/field-evidence.zip", (Guid id, bool? includeTrackedVrStart, WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var evidence = worlds.ReadFieldEvidence(id, Actor(context), includeTrackedVrStart == true);
    return Results.File(evidence.Encode(), "application/zip", $"vr-command-field-v1-{id:D}.zip");
});
app.MapGet("/api/sessions/{id:guid}/report.csv", (Guid id, SessionManager manager, HttpContext context) =>
    ExportReport(id, null, manager, context));
app.MapGet("/api/sessions/{id:guid}/rooms/{roomId:int}/report.csv", (Guid id, int roomId, SessionManager manager, HttpContext context) =>
    ExportReport(id, roomId, manager, context));
app.MapGet("/api/sessions/{id:guid}/players/{playerId:guid}/report.csv", (Guid id, Guid playerId, SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var report = manager.FinalPlayerReport(id, playerId, Actor(context));
    return Results.File(FinalReportCsv.Encode(report), "text/csv; charset=utf-8", FinalReportCsv.FileName(id, playerId));
});
app.MapMethods("/api/sessions/{id:guid}/reports.zip", [HttpMethods.Get, HttpMethods.Head], (Guid id, SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var actor = Actor(context);
    if (actor.Role != OperatorRole.Master) throw new AccessDeniedException("Only the master may export the linked report bundle.");
    var report = manager.FinalReport(id, actor);
    if (report.Mode != SessionMode.Linked) throw new ArgumentException("The report bundle requires a linked session.");
    return ArchiveWithDigest(context, FinalReportCsv.EncodeBundle(report), $"vr-command-reports-v1-{report.SessionId:D}.zip");
});
static IResult ArchiveWithDigest(HttpContext context, byte[] archive, string filename)
{
    context.Response.Headers["Repr-Digest"] = $"sha-256=:{Convert.ToBase64String(SHA256.HashData(archive))}:";
    return Results.File(archive, "application/zip", filename);
}
static IResult TicketArchive(HttpContext context, byte[] archive, string filename)
{
    const string requestHeader = "X-VrCommand-Archive-Request";
    var values = context.Request.Headers[requestHeader];
    if (values.Count == 1 && Guid.TryParseExact(values[0], "D", out var id) && id != Guid.Empty)
        context.Response.Headers[requestHeader] = id.ToString("D");
    return ArchiveWithDigest(context, archive, filename);
}
static IResult ExportReport(Guid id, int? roomId, SessionManager manager, HttpContext context)
{
    context.Response.Headers.CacheControl = "no-store";
    var report = manager.FinalReport(id, Actor(context), roomId);
    return Results.File(FinalReportCsv.Encode(report), "text/csv; charset=utf-8", FinalReportCsv.FileName(id, roomId));
}
app.MapPost("/api/sessions/{id:guid}/combat", (Guid id, CombatReport report, SessionManager manager, HttpContext context) =>
    manager.ReportCombat(id, report, Actor(context)));
app.MapPost("/api/sessions/{id:guid}/combat-stream", (Guid id, OpenCombatStream request, SessionManager manager, HttpContext context) =>
    manager.OpenStream(id, request, Actor(context)));
app.MapPost("/api/sessions/{id:guid}/combat-stream/guarded-open", (Guid id, OpenCombatStream request, SessionManager manager, HttpContext context) =>
    manager.OpenGuardedStream(id, request, Actor(context)));
app.MapPut("/api/venue/combat-streams", async (SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var actor = Actor(context);
    if (actor.Role != OperatorRole.GameServer) throw new AccessDeniedException("Venue attachment requires the game-server identity.");
    var batch = await DeploymentJson.Read<VenueStreamBatch>(context.Request, 4096,
        "Provide the original venue source candidates.", context.RequestAborted);
    return manager.OpenVenueStreams(batch, actor);
});
app.MapPost("/api/sessions/{id:guid}/combat-stream/reports", (Guid id, StreamCombatRecord request, SessionManager manager, HttpContext context) =>
    manager.ReportStream(id, request, Actor(context)));
app.MapPost("/api/sessions/{id:guid}/combat-stream/batch", (Guid id, StreamCombatRecord[] request, SessionManager manager, HttpContext context) =>
    manager.ReportStreamBatch(id, request, Actor(context)));
app.MapPost("/api/sessions/{id:guid}/combat-stream/seal", (Guid id, SealCombatStream request, SessionManager manager, HttpContext context) =>
    manager.SealStream(id, request, Actor(context)));
app.MapPost("/api/sessions/{id:guid}/players", (Guid id, JoinPlayer request, SessionManager manager, HttpContext context) =>
    manager.Join(id, request.PlayerId, request.Name, request.RoomId, request.Headset, Actor(context), RequestId(context)));
app.MapPost("/api/sessions/{id:guid}/players/{playerId:guid}/headset", (Guid id, Guid playerId, ChangePlayerHeadset request, SessionManager manager, HttpContext context) =>
    manager.ChangeHeadset(id, playerId, AdmissionMatch(context) ?? throw new ArgumentException("If-Match-Admission is required."),
        request.Headset ?? throw new ArgumentException("Headset is required."), Actor(context),
        RequestId(context) ?? throw new ArgumentException("Idempotency-Key is required.")));
app.MapPost("/api/venue/roster-admissions", (VenueRosterRequest request, SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return manager.JoinVenueRoster(request.Seats, Actor(context));
});
app.MapPost("/api/sessions/{id:guid}/players/{playerId:guid}/join-ticket", (Guid id, Guid playerId, SessionManager manager,
    WorldRecordings worlds, HttpContext context) =>
{
    var session = manager.Get(id, Actor(context));
    var player = session.Players.SingleOrDefault(p => p.Id == playerId) ?? throw new KeyNotFoundException("Player does not exist.");
    AccessPolicy.Player(Actor(context), session, player.RoomId);
    if (session.State == SessionState.Ended) throw new InvalidOperationException("Session has ended.");
    var expected = AdmissionMatch(context) ?? throw new ArgumentException("If-Match-Admission is required; reload the current player roster.");
    if (expected != player.AdmissionId) throw new InvalidOperationException("Player admission changed; reload the current roster.");
    var endpoint = worlds.RequireTicketSource(session);
    var ticket = ticketSigner.Issue(session, player);
    context.Response.Headers.CacheControl = "no-store";
    return new SeatTicketResponse(ticket.Ticket, ticket.ExpiresAtUtc, ticket.RoomAlignmentSha256, endpoint);
});
app.MapPost("/api/player-tickets/validate", (ValidatePlayerTicket request, SessionManager manager, HttpContext context) =>
{
    if (Actor(context).Role != OperatorRole.GameServer)
        throw new AccessDeniedException("Player ticket validation requires a game-server identity.");
    if (request.ProtocolVersion != 2) throw new ArgumentException("Game server admission protocol 2 is required; upgrade the game server.");
    var claims = ticketSigner.Validate(request.Ticket, request.SessionId);
    return manager.ResolveAdmission(claims, Actor(context));
});
app.MapPost("/api/sessions/{id:guid}/rooms/{roomId:int}/join-ticket-bundle", (Guid id, int roomId, RoomTicketRequest request, SessionManager manager,
    WorldRecordings worlds, HttpContext context) =>
{
    var actor = Actor(context);
    var bundle = RoomTicketBundles.Create(manager.Get(id, actor), roomId, request, actor, ticketSigner, worlds);
    context.Response.Headers.CacheControl = "no-store";
    return TicketArchive(context, bundle, FormattableString.Invariant($"room-{roomId:00}-connections.zip"));
});
app.MapPost("/api/sessions/{id:guid}/rooms/{roomId:int}/players/{playerId:guid}/deployment-check", async (Guid id, int roomId, Guid playerId, SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var actor = Actor(context);
    if (actor.Role != OperatorRole.Master && (actor.Role != OperatorRole.RoomController || actor.RoomId != roomId))
        throw new AccessDeniedException("Deployment checks are limited to the controller's room.");
    var files = await MrDeploymentCheck.ReadFiles(context.Request, context.RequestAborted);
    var session = manager.Get(id, actor);
    var player = session.Players.SingleOrDefault(p => p.Id == playerId && p.RoomId == roomId)
        ?? throw new KeyNotFoundException("Player does not exist in this room.");
    return MrDeploymentCheck.Check(session, player, files, ticketSigner);
});
app.MapPost("/api/sessions/{id:guid}/rooms/{roomId:int}/players/{playerId:guid}/vr-connection-check", async (Guid id, int roomId, Guid playerId, WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var actor = Actor(context);
    if (actor.Role != OperatorRole.Master && (actor.Role != OperatorRole.RoomController || actor.RoomId != roomId))
        throw new AccessDeniedException("Connection file checks are limited to the controller's room.");
    var expected = AdmissionMatch(context) ?? throw new ArgumentException("If-Match-Admission is required; reload the current player roster.");
    var file = await VrVenueTickets.ReadSeatFile(context.Request, context.RequestAborted);
    var (session, endpoint, sourceLive) = worlds.ReadSeatDeploymentSource(id, roomId, actor);
    if (session.Environment.Mode != ExperienceMode.VR)
        throw new InvalidOperationException("VR file checks require an active VR session.");
    var player = session.Players.SingleOrDefault(p => p.Id == playerId && p.RoomId == roomId)
        ?? throw new KeyNotFoundException("Player does not exist in this room.");
    if (expected != player.AdmissionId) throw new InvalidOperationException("Player admission changed; reload the current roster.");
    return VrVenueTickets.CheckSeatFile(id, player, file, endpoint, sourceLive, ticketSigner);
});
app.MapPost("/api/sessions/{id:guid}/rooms/{roomId:int}/players/{playerId:guid}/quest-deployment-check", async (Guid id,
    int roomId, Guid playerId, WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var actor = Actor(context);
    if (actor.Role != OperatorRole.Master && (actor.Role != OperatorRole.RoomController || actor.RoomId != roomId))
        throw new AccessDeniedException("Deployment checks are limited to the controller's room.");
    var expected = AdmissionMatch(context) ?? throw new ArgumentException("If-Match-Admission is required; reload the current player roster.");
    var files = await QuestSeatDeployment.ReadFiles(context.Request, context.RequestAborted);
    var (session, endpoint, sourceLive) = worlds.ReadSeatDeploymentSource(id, roomId, actor);
    var player = session.Players.SingleOrDefault(p => p.Id == playerId && p.RoomId == roomId)
        ?? throw new KeyNotFoundException("Player does not exist in this room.");
    if (expected != player.AdmissionId) throw new InvalidOperationException("Player admission changed; reload the current roster.");
    return QuestSeatDeployment.Check(session, player, files, endpoint, sourceLive, ticketSigner);
});
app.MapPost("/api/mr-deployment/venue-check", async (WorldRecordings worlds, SessionManager manager, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var actor = Actor(context);
    if (actor.Role != OperatorRole.Master) throw new AccessDeniedException("Venue deployment checks require the master operator.");
    var files = await MrDeploymentCheck.ReadVenue(context.Request, context.RequestAborted);
    return MrDeploymentCheck.CheckVenue(files, worlds, manager, actor, ticketSigner);
});
app.MapPost("/api/mr-deployment/venue-bundle", async (WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var actor = Actor(context);
    if (actor.Role != OperatorRole.Master) throw new AccessDeniedException("Venue exports require the master operator.");
    var request = await MrVenueBundle.Read(context.Request, context.RequestAborted);
    return TicketArchive(context, MrVenueBundle.Create(request, worlds, actor, ticketSigner), "quest-mr-venue.zip");
});
app.MapGet("/api/vr-deployment/venue", (int? playersPerRoom, WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return VrVenueTickets.Read(worlds, Actor(context), playersPerRoom ?? SessionManager.PlayersPerRoom);
});
app.MapPost("/api/vr-deployment/venue-bundle", async (WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var actor = Actor(context);
    if (actor.Role != OperatorRole.Master) throw new AccessDeniedException("Venue exports require the master operator.");
    var request = await VrVenueTickets.ReadRequest(context.Request, context.RequestAborted);
    return TicketArchive(context, VrVenueTickets.Create(request, worlds, actor, ticketSigner), "vr-venue-connections.zip");
});
app.MapPost("/api/vr-deployment/venue-check", async (WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var actor = Actor(context);
    if (actor.Role != OperatorRole.Master) throw new AccessDeniedException("Venue checks require the master operator.");
    var request = await VrVenueTickets.ReadCheck(context.Request, context.RequestAborted);
    return VrVenueTickets.Check(request, worlds, actor, ticketSigner);
});
app.MapGet("/api/mixed-deployment/venue", (int? playersPerRoom, WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return MixedVenueDeployment.Read(worlds, Actor(context), playersPerRoom ?? SessionManager.PlayersPerRoom);
});
app.MapPost("/api/mixed-deployment/venue-bundle", async (WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var actor = Actor(context);
    if (actor.Role != OperatorRole.Master) throw new AccessDeniedException("Venue exports require the master operator.");
    var request = await MixedVenueDeployment.ReadBundle(context.Request, context.RequestAborted);
    return TicketArchive(context, MixedVenueDeployment.Create(request, worlds, actor, ticketSigner), "vr-mr-venue-deployment.zip");
});
app.MapPost("/api/mixed-deployment/venue-check", async (WorldRecordings worlds, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var actor = Actor(context);
    if (actor.Role != OperatorRole.Master) throw new AccessDeniedException("Venue checks require the master operator.");
    var request = await MixedVenueDeployment.ReadCheck(context.Request, context.RequestAborted);
    return MixedVenueDeployment.Check(request, worlds, actor, ticketSigner);
});
app.MapDelete("/api/sessions/{id:guid}/players/{playerId:guid}", (Guid id, Guid playerId, SessionManager manager, HttpContext context) =>
{
    manager.Leave(id, playerId, Actor(context), RequestId(context), AdmissionMatch(context), requireAdmissionMatch: true);
    return Results.NoContent();
});
app.MapDelete("/api/sessions/{id:guid}", (Guid id, SessionManager manager, HttpContext context) =>
{
    manager.End(id, Actor(context));
    return Results.NoContent();
});
app.Run();
return 0;

static OperatorIdentity Actor(HttpContext context) => (OperatorIdentity)context.Items[typeof(OperatorIdentity)]!;

static Guid? RequestId(HttpContext context)
{
    if (!context.Request.Headers.TryGetValue("Idempotency-Key", out var values)) return null;
    if (values.Count != 1 || !Guid.TryParseExact(values[0], "D", out var id) || id == Guid.Empty)
        throw new ArgumentException("Idempotency-Key must be one non-empty UUID in D format.");
    context.Response.Headers["Idempotency-Key"] = id.ToString("D");
    return id;
}

static Guid? AdmissionMatch(HttpContext context)
{
    if (!context.Request.Headers.TryGetValue("If-Match-Admission", out var values)) return null;
    if (values.Count != 1 || !Guid.TryParseExact(values[0], "D", out var admission) || admission == Guid.Empty)
        throw new ArgumentException("If-Match-Admission must contain one non-empty UUID.");
    return admission;
}

record CreateSession(Guid MissionId, SessionMode Mode, int[] RoomIds);
record IndependentRoomMission(int RoomId, Guid MissionId);
record CreateIndependentSet(Guid? MissionId, IndependentRoomMission[]? Rooms);
record VenuePhaseRequest(ControlAction Action, VenuePhaseFence?[]? Targets, VenueClimate? Environment, VenueEnemyPolicy? EnemyPolicy,
    bool RequireFullTracking = false, bool RequireFullParticipation = false, int[]? RoomIds = null, int? PlayersPerRoom = null);
record JoinPlayer(Guid PlayerId, string Name, int RoomId, HeadsetKind Headset);
record ChangePlayerHeadset(HeadsetKind? Headset);
record VenueRosterRequest(VenueRosterSeat[] Seats);
record SeatTicketResponse(string Ticket, DateTimeOffset ExpiresAtUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RoomAlignmentSha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TicketEndpoint? Endpoint);
record ValidatePlayerTicket(Guid SessionId, string Ticket, int ProtocolVersion = 0);
