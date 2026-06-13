using Communication.Data;
using Communication.LiveKit;
using Communication.Options;

namespace Communication.Endpoints;

/// <summary>Which table the person id refers to.</summary>
public enum PersonType
{
    /// <summary>The person is an inmate (`inmate` table).</summary>
    Inmate,
    /// <summary>The person is an authorized visitor (`authorized_person` table).</summary>
    Authorized,
}

/// <summary>Payload to mint a LiveKit join token.</summary>
/// <param name="PersonId">The person's id (an inmate id or authorized_person id).</param>
/// <param name="PersonType">Whether <paramref name="PersonId"/> is an inmate or an authorized person.</param>
/// <param name="RoomId">The room UUID returned by POST /api/visits.</param>
public sealed record AccessTokenRequest(Guid PersonId, PersonType PersonType, Guid RoomId);

/// <summary>A minted LiveKit access token plus what the client needs to connect.</summary>
/// <param name="Token">The LiveKit JWT.</param>
/// <param name="Room">The LiveKit room name to join.</param>
/// <param name="Url">The LiveKit websocket URL the client connects to.</param>
/// <param name="Identity">The participant identity encoded in the token.</param>
/// <param name="DisplayName">The participant's display name.</param>
public sealed record AccessTokenResponse(string Token, string Room, string Url, string Identity, string DisplayName);

public static class TokenEndpoints
{
    public static void MapAccessTokenEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/token", async (
                AccessTokenRequest body,
                IVisitRepository visits, IPeopleRepository people,
                ILiveKitService livekit, CommunicationOptions opt, CancellationToken ct) =>
            {
                var visit = await visits.GetByRoomAsync(body.RoomId.ToString(), ct);
                if (visit is null)
                    return Results.NotFound(new { error = "room not found" });
                if (visit.Status == "cancelled")
                    return Results.Json(new { error = "visit cancelled" }, statusCode: StatusCodes.Status403Forbidden);

                // --- production: authenticate the caller, run 2FA, and verify this
                //     person is actually a party to this visit before minting. ---
                var displayName = body.PersonType == PersonType.Inmate
                    ? (await people.GetInmateAsync(body.PersonId, ct))?.FullName
                    : (await people.GetAuthorizedPersonAsync(body.PersonId, ct))?.FullName;

                if (displayName is null)
                    return Results.NotFound(new { error = "person not found" });

                // identity is stable + unique per participant (type-prefixed person id)
                var identity = $"{body.PersonType.ToString().ToLowerInvariant()}-{body.PersonId}";
                var ttl = (visit.DurationMin + 10) * 60;
                var token = livekit.MintJoinToken(visit.RoomName, identity, displayName, ttl);

                return Results.Ok(new AccessTokenResponse(token, visit.RoomName, opt.LiveKit.WsUrl, identity, displayName));
            })
            .WithTags("Access")
            .WithSummary("Get a LiveKit join token")
            .WithDescription("Given a person (inmate or authorized) and a room id, returns a LiveKit token scoped to " +
                             "that room so the frontend can start the call. The token TTL covers the visit window " +
                             "plus a short grace period.")
            .Produces<AccessTokenResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);
    }
}
