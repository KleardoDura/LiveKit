using Communication.Data;
using Livekit.Server.Sdk.Dotnet;

namespace Communication.LiveKit;

/// <summary>
/// Reacts to LiveKit webhooks:
///   participant_joined -> start track egress for that participant
///   room_finished      -> mark visit ended, enqueue a normal-priority job
///   egress_ended       -> record the produced raw-track object key
/// </summary>
public sealed class WebhookProcessor(
    IVisitRepository visits,
    IRawTrackRepository rawTracks,
    ICompositeJobRepository jobs,
    ILiveKitService livekit)
{
    public async Task HandleAsync(WebhookEvent evt, CancellationToken ct = default)
    {
        switch (evt.Event)
        {
            case "participant_joined":
                await OnParticipantJoinedAsync(evt, ct);
                break;
            case "room_finished":
                await OnRoomFinishedAsync(evt, ct);
                break;
            case "egress_ended":
                await OnEgressEndedAsync(evt, ct);
                break;
        }
    }

    private async Task OnParticipantJoinedAsync(WebhookEvent evt, CancellationToken ct)
    {
        var room = evt.Room?.Name;
        var participant = evt.Participant;
        var identity = participant?.Identity;
        if (string.IsNullOrEmpty(room) || string.IsNullOrEmpty(identity) || participant is null)
            return;

        // CRITICAL: ignore egress/recorder participants. LiveKit's egress joins
        // the room as a hidden participant to capture media — recording it would
        // spawn an egress for the egress, an infinite feedback loop. Egress
        // identities are prefixed "EG_".
        var isEgress =
            identity.StartsWith("EG_", StringComparison.Ordinal) ||
            participant.Kind == ParticipantInfo.Types.Kind.Egress ||
            (participant.Permission?.Hidden ?? false);
        if (isEgress) return;

        var visitId = await visits.GetIdByRoomAsync(room, ct);
        if (visitId is null) return;

        // Don't double-record the same participant on a duplicate join event.
        if (await rawTracks.IsRecordingAsync(visitId.Value, identity, ct)) return;

        await visits.MarkActiveAsync(visitId.Value, ct);

        var egressId = await livekit.StartParticipantEgressAsync(room, identity, ct);
        await rawTracks.InsertAsync(visitId.Value, egressId, identity, ct);
    }

    private async Task OnRoomFinishedAsync(WebhookEvent evt, CancellationToken ct)
    {
        var room = evt.Room?.Name;
        if (string.IsNullOrEmpty(room)) return;

        var visitId = await visits.GetIdByRoomAsync(room, ct);
        if (visitId is null) return;

        await visits.MarkEndedAsync(visitId.Value, ct);
        await jobs.EnqueueAsync(visitId.Value, priority: 100, ct); // normal / nightly
    }

    private async Task OnEgressEndedAsync(WebhookEvent evt, CancellationToken ct)
    {
        var egressInfo = evt.EgressInfo;
        if (egressInfo is null) return;

        var file = egressInfo.FileResults?.FirstOrDefault();
        var objectKey = file?.Filename is { Length: > 0 } fn ? fn : file?.Location;

        await rawTracks.CompleteByEgressAsync(egressInfo.EgressId, objectKey, ct);
    }
}
