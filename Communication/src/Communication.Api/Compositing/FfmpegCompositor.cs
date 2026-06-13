using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Communication.Data;
using Communication.Options;

namespace Communication.Compositing;

public interface IFfmpegCompositor
{
    /// <summary>Local filename for a participant's downloaded raw track.</summary>
    string InputFileName(RawTrack track);

    /// <summary>Composite the downloaded raw tracks into one mp4; returns its path.</summary>
    Task<string> CompositeAsync(IReadOnlyList<RawTrack> tracks, string workdir, CancellationToken ct = default);
}

public sealed partial class FfmpegCompositor(CommunicationOptions options, ILogger<FfmpegCompositor> logger)
    : IFfmpegCompositor
{
    private readonly CompositorOptions _opt = options.Compositor;

    public string InputFileName(RawTrack track) => $"{Safe(track.Participant)}.mp4";

    public async Task<string> CompositeAsync(IReadOnlyList<RawTrack> tracks, string workdir, CancellationToken ct = default)
    {
        var inputs = tracks.Select(t => Path.Combine(workdir, InputFileName(t))).ToList();
        var output = Path.Combine(workdir, "composite.mp4");

        // Probe every input so we only stack/mix streams that actually exist.
        // (A participant may publish video-only or audio-only — assuming both,
        // as the original did, makes ffmpeg fail when one is missing.)
        var probes = new (bool HasVideo, bool HasAudio)[inputs.Count];
        for (var i = 0; i < inputs.Count; i++)
            probes[i] = await ProbeAsync(inputs[i], ct);

        var videoIdx = Enumerable.Range(0, inputs.Count).Where(i => probes[i].HasVideo).ToList();
        var audioIdx = Enumerable.Range(0, inputs.Count).Where(i => probes[i].HasAudio).ToList();

        if (videoIdx.Count == 0 && audioIdx.Count == 0)
            throw new InvalidOperationException("no usable audio or video streams in raw tracks");

        var filters = new List<string>();
        string? videoMap = BuildVideoGraph(videoIdx, filters);
        string? audioMap = BuildAudioGraph(audioIdx, filters);

        var args = new List<string> { "-y" };
        foreach (var input in inputs) { args.Add("-i"); args.Add(input); }

        if (filters.Count > 0)
        {
            args.Add("-filter_complex");
            args.Add(string.Join(";", filters));
        }
        if (videoMap is not null) { args.Add("-map"); args.Add(videoMap); }
        if (audioMap is not null) { args.Add("-map"); args.Add(audioMap); }

        if (videoMap is not null)
            args.AddRange(["-c:v", "libx264", "-preset", _opt.Preset, "-crf", _opt.Crf.ToString()]);
        if (audioMap is not null)
            args.AddRange(["-c:a", "aac"]);
        args.Add(output);

        await RunAsync(args, ct);
        return output;
    }

    // Returns the map target for video ("[v]" or "<idx>:v"), or null if no video.
    private string? BuildVideoGraph(List<int> videoIdx, List<string> filters)
    {
        switch (videoIdx.Count)
        {
            case 0:
                return null;

            case 1:
                // single tile: map directly, no scaling (preserve aspect)
                return $"{videoIdx[0]}:v";

            case 2:
                filters.Add($"[{videoIdx[0]}:v]scale=640:480[l]");
                filters.Add($"[{videoIdx[1]}:v]scale=640:480[r]");
                filters.Add("[l][r]hstack=inputs=2[v]");
                return "[v]";

            default:
                // 3-4 tiles: 2x2 grid via xstack
                var n = Math.Min(videoIdx.Count, 4);
                for (var k = 0; k < n; k++)
                    filters.Add($"[{videoIdx[k]}:v]scale=480:360[v{k}]");
                var layout = string.Join("|", new[] { "0_0", "w0_0", "0_h0", "w0_h0" }.Take(n));
                var vins = string.Concat(Enumerable.Range(0, n).Select(k => $"[v{k}]"));
                filters.Add($"{vins}xstack=inputs={n}:layout={layout}[v]");
                return "[v]";
        }
    }

    // Returns the map target for audio ("[a]" or "<idx>:a"), or null if no audio.
    private static string? BuildAudioGraph(List<int> audioIdx, List<string> filters)
    {
        switch (audioIdx.Count)
        {
            case 0:
                return null;
            case 1:
                return $"{audioIdx[0]}:a"; // single source: map directly, no mixing
            default:
                var ains = string.Concat(audioIdx.Select(i => $"[{i}:a]"));
                filters.Add($"{ains}amix=inputs={audioIdx.Count}[a]");
                return "[a]";
        }
    }

    private async Task<(bool HasVideo, bool HasAudio)> ProbeAsync(string input, CancellationToken ct)
    {
        // One ffprobe call lists each stream's codec_type (video/audio/...).
        var (exit, stdout) = await RunCaptureAsync(_opt.FfprobePath,
            ["-v", "error", "-show_entries", "stream=codec_type", "-of", "csv=p=0", input], ct);

        if (exit != 0)
        {
            // If probing fails, fall back to assuming A/V so we at least try.
            logger.LogWarning("ffprobe failed for {Input} (exit {Exit}); assuming audio+video", input, exit);
            return (true, true);
        }

        var types = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (types.Contains("video"), types.Contains("audio"));
    }

    private async Task RunAsync(List<string> args, CancellationToken ct)
    {
        var (exit, stderr) = await RunCaptureAsync(_opt.FfmpegPath, args, ct, captureStdout: false);
        if (exit != 0)
        {
            var tail = stderr.Length > 2000 ? stderr[^2000..] : stderr;
            throw new InvalidOperationException($"ffmpeg exited {exit}: {tail}");
        }
        logger.LogDebug("ffmpeg completed");
    }

    private static async Task<(int ExitCode, string Output)> RunCaptureAsync(
        string fileName, IReadOnlyList<string> args, CancellationToken ct, bool captureStdout = true)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        var captured = new StringBuilder();
        // ffmpeg writes progress to stderr; ffprobe writes results to stdout.
        process.OutputDataReceived += (_, e) => { if (captureStdout && e.Data is not null) captured.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (!captureStdout && e.Data is not null) captured.AppendLine(e.Data); };

        if (!process.Start())
            throw new InvalidOperationException($"failed to start {fileName}");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        await process.WaitForExitAsync(ct);
        return (process.ExitCode, captured.ToString());
    }

    private static string Safe(string s) => SafeChars().Replace(s, "_");

    [GeneratedRegex("[^a-zA-Z0-9_-]")]
    private static partial Regex SafeChars();
}
