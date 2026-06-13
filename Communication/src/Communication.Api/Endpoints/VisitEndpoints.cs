using Communication.Data;

namespace Communication.Endpoints;

/// <summary>Payload to schedule a new visit.</summary>
/// <param name="InmateId">The inmate being visited.</param>
/// <param name="PersonId">The authorized person on the visit.</param>
/// <param name="ScheduledAt">When the visit is scheduled (defaults to now if omitted).</param>
/// <param name="DurationMin">Visit length in minutes (defaults to 30).</param>
public sealed record CreateVisitRequest(Guid InmateId, Guid PersonId, DateTimeOffset? ScheduledAt, int? DurationMin);

/// <summary>Result of creating a visit.</summary>
/// <param name="VisitId">The new visit's id.</param>
/// <param name="RoomId">The generated LiveKit room id (UUID) — pass this to POST /api/token to join.</param>
public sealed record CreateVisitResponse(Guid VisitId, Guid RoomId);

public static class VisitEndpoints
{
    public static void MapVisitManagementEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/visits").WithTags("Visits");

        group.MapPost("", async (
                CreateVisitRequest body, IVisitRepository visits, IPeopleRepository people, CancellationToken ct) =>
            {
                if (await people.GetInmateAsync(body.InmateId, ct) is null)
                    return Results.BadRequest(new { error = "inmate not found" });
                if (await people.GetAuthorizedPersonAsync(body.PersonId, ct) is null)
                    return Results.BadRequest(new { error = "authorized person not found" });

                var scheduledAt = body.ScheduledAt ?? DateTimeOffset.UtcNow;
                var durationMin = body.DurationMin ?? 30;

                var (visitId, roomId) = await visits.CreateAsync(body.InmateId, body.PersonId, scheduledAt, durationMin, ct);
                return Results.Created($"/api/visits/{visitId}", new CreateVisitResponse(visitId, roomId));
            })
            .WithSummary("Create a visit")
            .WithDescription("Schedules a visit between an inmate and an authorized person, generates a unique " +
                             "LiveKit room (UUID), and returns the room id. The frontend later exchanges that " +
                             "room id (+ a person) for a join token at POST /api/token.")
            .Produces<CreateVisitResponse>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest);

        group.MapGet("", async (IVisitRepository visits, CancellationToken ct) =>
                Results.Ok(await visits.GetAllAsync(ct)))
            .WithSummary("List all visits")
            .WithDescription("Returns every visit with all fields (ids, room, schedule, status, timestamps).")
            .Produces<IReadOnlyList<Visit>>(StatusCodes.Status200OK);
    }
}
