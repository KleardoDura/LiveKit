namespace Communication.Options;

/// <summary>
/// Strongly-typed configuration, bound from the same flat env keys the Node
/// stack used (DB_HOST, LIVEKIT_API_KEY, MINIO_USER, ...) so the existing
/// docker-compose `.env` keeps working unchanged.
/// </summary>
public sealed class CommunicationOptions
{
    public LiveKitOptions LiveKit { get; init; } = new();
    public DbOptions Db { get; init; } = new();
    public S3Options S3 { get; init; } = new();
    public CompositorOptions Compositor { get; init; } = new();
    public int PlaybackUrlTtlSeconds { get; init; } = 300;

    public static CommunicationOptions FromConfiguration(IConfiguration c)
    {
        string S(string key, string fallback = "") => c[key] ?? fallback;
        int I(string key, int fallback) => int.TryParse(c[key], out var v) ? v : fallback;
        bool B(string key, bool fallback) => bool.TryParse(c[key], out var v) ? v : fallback;

        return new CommunicationOptions
        {
            LiveKit = new LiveKitOptions
            {
                Host = S("LIVEKIT_HOST", "http://livekit:7880"),
                ApiKey = S("LIVEKIT_API_KEY"),
                ApiSecret = S("LIVEKIT_API_SECRET"),
                WsUrl = S("LIVEKIT_WS_URL"),
            },
            Db = new DbOptions
            {
                Host = S("DB_HOST", "10.0.20.15"),
                Port = I("DB_PORT", 1433),
                User = S("DB_USER", "sa"),
                Password = S("DB_PASSWORD", ""),
                Name = S("DB_NAME", "kleardo_ievp"),
            },
            S3 = new S3Options
            {
                Endpoint = S("S3_ENDPOINT", "http://minio:9000"),
                Region = S("S3_REGION", "us-east-1"),
                AccessKey = S("MINIO_USER", "minioadmin"),
                Secret = S("MINIO_PASSWORD", "minioadmin"),
                RawBucket = S("RAW_BUCKET", "raw-tracks"),
                RecordingsBucket = S("RECORDINGS_BUCKET", "recordings"),
            },
            Compositor = new CompositorOptions
            {
                Enabled = B("RUN_COMPOSITOR", true),
                Slots = I("WORKER_SLOTS", 3),
                PollMs = I("POLL_MS", 5000),
                MaxAttempts = I("COMPOSITE_MAX_ATTEMPTS", 3),
                Preset = S("FFMPEG_PRESET", "veryfast"),
                Crf = I("FFMPEG_CRF", 26),
                FfmpegPath = S("FFMPEG_PATH", "ffmpeg"),
                FfprobePath = S("FFPROBE_PATH", "ffprobe"),
            },
        };
    }
}

public sealed class LiveKitOptions
{
    public string Host { get; init; } = "";
    public string ApiKey { get; init; } = "";
    public string ApiSecret { get; init; } = "";
    public string WsUrl { get; init; } = "";
}

public sealed class DbOptions
{
    public string Host { get; init; } = "";
    public int Port { get; init; } = 1433;
    public string User { get; init; } = "";
    public string Password { get; init; } = "";
    public string Name { get; init; } = "";

    public string ConnectionString =>
        $"Server={Host},{Port};Database={Name};User Id={User};Password={Password};" +
        "TrustServerCertificate=True;Encrypt=False;Connection Timeout=15;";
}

public sealed class S3Options
{
    public string Endpoint { get; init; } = "";
    public string Region { get; init; } = "";
    public string AccessKey { get; init; } = "";
    public string Secret { get; init; } = "";
    public string RawBucket { get; init; } = "";
    public string RecordingsBucket { get; init; } = "";
}

public sealed class CompositorOptions
{
    public bool Enabled { get; init; } = true;
    public int Slots { get; init; } = 3;
    public int PollMs { get; init; } = 5000;
    public int MaxAttempts { get; init; } = 3;
    public string Preset { get; init; } = "veryfast";
    public int Crf { get; init; } = 26;
    public string FfmpegPath { get; init; } = "ffmpeg";
    public string FfprobePath { get; init; } = "ffprobe";
}
