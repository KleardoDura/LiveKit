using Communication.Data;
using Communication.LiveKit;
using Communication.Options;
using Communication.Storage;

namespace Communication.Endpoints;

public sealed record TokenRequest(string Identity, string? Name);
public sealed record CompositeNowRequest(string? Actor);

public static class ApiEndpoints
{
    public static void MapCommunicationEndpoints(this WebApplication app)
    {
        app.MapGet("/health", () => Results.Ok(new { ok = true }))
            .WithTags("System")
            .WithSummary("Health check");

        // -------------------------------------------------------------------
        // 1) JOIN TOKEN — the authorization gate.
        //    In production: authenticate the caller, run 2FA, verify the visit
        //    is scheduled and the person is on the authorized list, THEN mint.
        // -------------------------------------------------------------------
        app.MapPost("/api/visits/{visitId:guid}/token", async (
            Guid visitId, TokenRequest body,
            IVisitRepository visits, ILiveKitService livekit, CommunicationOptions opt) =>
        {
            var visit = await visits.GetByIdAsync(visitId);
            if (visit is null)
                return Results.NotFound(new { error = "visit not found" });

            // --- authorization checks would go here ---
            if (visit.Status == "cancelled")
                return Results.Json(new { error = "visit cancelled" }, statusCode: 403);

            // token valid only for the visit window (+ small grace)
            var ttl = (visit.DurationMin + 10) * 60;
            var token = livekit.MintJoinToken(visit.RoomName, body.Identity, body.Name, ttl);

            return Results.Ok(new { token, room = visit.RoomName, url = opt.LiveKit.WsUrl });
        })
        .WithTags("Visits")
        .WithSummary("Get a join token by visit id (legacy)")
        .WithDescription("Mints a LiveKit token for a visit looked up by its id, using a caller-supplied identity. " +
                         "Prefer POST /api/token, which resolves identity/name from a person + room.");

        // -------------------------------------------------------------------
        // 2) COMPOSITE NOW — staff button. Enqueues a HIGH priority job.
        //    If a recording already exists, return it immediately (cache hit).
        // -------------------------------------------------------------------
        app.MapPost("/api/visits/{visitId:guid}/composite-now", async (
            Guid visitId, CompositeNowRequest? body,
            IRecordingRepository recordings, ICompositeJobRepository jobs, IAuditRepository audit) =>
        {
            var actor = body?.Actor ?? "unknown";

            if (await recordings.GetObjectKeyAsync(visitId) is not null)
            {
                await audit.WriteAsync(visitId, actor, "composite_now_cache_hit", new { });
                return Results.Ok(new { status = "ready", cached = true });
            }

            await jobs.EnqueueAsync(visitId, priority: 10); // high
            await audit.WriteAsync(visitId, actor, "composite_now", new { });
            return Results.Ok(new { status = "queued", priority = "high" });
        })
        .WithTags("Recordings")
        .WithSummary("Composite now")
        .WithDescription("Bumps this visit's composite job to high priority, or returns the cached recording if already done.");

        // -------------------------------------------------------------------
        // 3) PLAYBACK — short-lived pre-signed URL to the final recording.
        //    Every access is audit-logged.
        // -------------------------------------------------------------------
        app.MapGet("/api/visits/{visitId:guid}/playback", async (
            Guid visitId, string? actor,
            IRecordingRepository recordings, IObjectStorage storage,
            IAuditRepository audit, CommunicationOptions opt) =>
        {
            var key = await recordings.GetObjectKeyAsync(visitId);
            if (key is null)
                return Results.NotFound(new { error = "not composited yet" });

            var url = storage.GetPresignedGetUrl(opt.S3.RecordingsBucket, key, opt.PlaybackUrlTtlSeconds);
            await audit.WriteAsync(visitId, actor ?? "unknown", "playback", new { });
            return Results.Ok(new { url, expiresInSeconds = opt.PlaybackUrlTtlSeconds });
        })
        .WithTags("Recordings")
        .WithSummary("Get a playback URL")
        .WithDescription("Returns a short-lived pre-signed URL to the final composited recording. Every access is audit-logged.");

        // -------------------------------------------------------------------
        // 4) LIVEKIT WEBHOOKS — verified against the raw body + auth header.
        // -------------------------------------------------------------------
        app.MapPost("/webhooks/livekit", async (
            HttpRequest request, WebhookProcessor processor,
            ILiveKitService livekit, ILoggerFactory loggerFactory) =>
        {
            var log = loggerFactory.CreateLogger("LiveKitWebhook");

            string rawBody;
            using (var reader = new StreamReader(request.Body))
                rawBody = await reader.ReadToEndAsync();
            var auth = request.Headers.Authorization.ToString();

            Livekit.Server.Sdk.Dotnet.WebhookEvent evt;
            try
            {
                evt = livekit.ReceiveWebhook(rawBody, auth);
            }
            catch (Exception ex)
            {
                log.LogError("bad webhook signature: {Message} | body length: {Length}",
                    ex.Message, rawBody.Length);
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            }

            log.LogInformation("[webhook] {Event} room={Room} participant={Participant}",
                evt.Event, evt.Room?.Name, evt.Participant?.Identity);

            try
            {
                await processor.HandleAsync(evt);
            }
            catch (Exception ex)
            {
                // still 200 so LiveKit doesn't hammer retries; we log for investigation
                log.LogError(ex, "webhook handler error ({Event})", evt.Event);
            }

            return Results.StatusCode(StatusCodes.Status200OK);
        })
        .WithTags("Webhooks")
        .WithSummary("LiveKit webhook receiver")
        .WithDescription("Verified against the raw body + Authorization header. Handles participant_joined " +
                         "(starts egress), room_finished (enqueues compositing), and egress_ended (records the file).");
    }
}
