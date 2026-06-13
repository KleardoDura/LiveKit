using Communication.Options;
using Livekit.Server.Sdk.Dotnet;

namespace Communication.LiveKit;

public interface ILiveKitService
{
    /// <summary>Mint a join token scoped to ONE room, with a short TTL.</summary>
    string MintJoinToken(string room, string identity, string? name, int ttlSeconds);

    /// <summary>
    /// Start participant (track) egress — records the participant's tracks RAW
    /// (no Chrome, no transcoding) into the raw-tracks bucket. Returns egressId.
    /// </summary>
    Task<string> StartParticipantEgressAsync(string room, string identity, CancellationToken ct = default);

    /// <summary>Verify + parse a LiveKit webhook from its raw body + auth header.</summary>
    WebhookEvent ReceiveWebhook(string body, string authHeader);
}

public sealed class LiveKitService : ILiveKitService
{
    private readonly LiveKitOptions _lk;
    private readonly S3Options _s3;
    private readonly EgressServiceClient _egress;
    private readonly WebhookReceiver _webhooks;

    public LiveKitService(CommunicationOptions options)
    {
        _lk = options.LiveKit;
        _s3 = options.S3;
        _egress = new EgressServiceClient(_lk.Host, _lk.ApiKey, _lk.ApiSecret);
        _webhooks = new WebhookReceiver(_lk.ApiKey, _lk.ApiSecret);
    }

    public string MintJoinToken(string room, string identity, string? name, int ttlSeconds)
    {
        var token = new AccessToken(_lk.ApiKey, _lk.ApiSecret)
            .WithIdentity(identity)
            .WithGrants(new VideoGrants
            {
                RoomJoin = true,
                Room = room,
                CanPublish = true,
                CanSubscribe = true,
            })
            .WithTtl(TimeSpan.FromSeconds(ttlSeconds));

        if (!string.IsNullOrWhiteSpace(name))
            token = token.WithName(name);

        return token.ToJwt();
    }

    public async Task<string> StartParticipantEgressAsync(string room, string identity, CancellationToken ct = default)
    {
        // The S3 settings target MinIO (path-style, custom endpoint). The
        // {time} token is expanded by LiveKit into the final object key.
        var fileOutput = new EncodedFileOutput
        {
            FileType = EncodedFileType.Mp4,
            Filepath = $"{room}/{identity}-{{time}}.mp4",
            S3 = new S3Upload
            {
                AccessKey = _s3.AccessKey,
                Secret = _s3.Secret,
                Bucket = _s3.RawBucket,
                Endpoint = _s3.Endpoint,
                Region = _s3.Region,
                ForcePathStyle = true,
            },
        };

        var request = new ParticipantEgressRequest
        {
            RoomName = room,
            Identity = identity,
            FileOutputs = { fileOutput },
        };

        var info = await _egress.StartParticipantEgress(request);
        return info.EgressId;
    }

    public WebhookEvent ReceiveWebhook(string body, string authHeader) =>
        _webhooks.Receive(body, authHeader);
}
