using Communication.Data;
using Communication.Options;
using Communication.Storage;

namespace Communication.Compositing;

/// <summary>
/// The compositing engine, merged into the API host as a background service.
/// Runs N parallel "slots" that continuously claim the highest-priority queued
/// job and turn its raw tracks into one mp4. Controlled by RUN_COMPOSITOR /
/// WORKER_SLOTS — set RUN_COMPOSITOR=false to deploy this image as API-only.
/// </summary>
public sealed class CompositorWorker(
    CommunicationOptions options,
    ICompositeJobRepository jobs,
    IRawTrackRepository rawTracks,
    IObjectStorage storage,
    IFfmpegCompositor compositor,
    ILogger<CompositorWorker> logger) : BackgroundService
{
    private readonly CompositorOptions _opt = options.Compositor;
    private readonly string _rawBucket = options.S3.RawBucket;
    private readonly string _recBucket = options.S3.RecordingsBucket;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_opt.Enabled)
        {
            logger.LogInformation("compositor disabled (RUN_COMPOSITOR=false) — running API-only");
            return;
        }

        var slots = Math.Max(1, _opt.Slots);
        logger.LogInformation("compositing worker starting with {Slots} slots", slots);
        var tasks = Enumerable.Range(0, slots).Select(i => SlotLoopAsync(i, stoppingToken));
        await Task.WhenAll(tasks);
    }

    private async Task SlotLoopAsync(int slotId, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            ClaimedJob? job = null;
            try
            {
                job = await jobs.ClaimNextAsync(ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "slot {SlotId} claim error", slotId);
            }

            if (job is null)
            {
                try { await Task.Delay(_opt.PollMs, ct); } catch (OperationCanceledException) { }
                continue;
            }

            try
            {
                await ProcessJobAsync(job, ct);
            }
            catch (Exception ex)
            {
                await FailJobAsync(job, ex, ct);
            }
        }
    }

    private async Task ProcessJobAsync(ClaimedJob job, CancellationToken ct)
    {
        var workdir = Directory.CreateTempSubdirectory("composite-").FullName;
        try
        {
            var tracks = await rawTracks.GetCompletedAsync(job.VisitId, ct);
            if (tracks.Count == 0)
                throw new InvalidOperationException("no completed raw tracks for visit");

            foreach (var t in tracks)
            {
                var dest = Path.Combine(workdir, compositor.InputFileName(t));
                await storage.DownloadAsync(_rawBucket, t.ObjectKey, dest, ct);
            }

            var outPath = await compositor.CompositeAsync(tracks, workdir, ct);

            var key = $"{job.VisitId}.mp4";
            await storage.UploadAsync(_recBucket, key, outPath, ct: ct);

            var size = new FileInfo(outPath).Length;
            await jobs.CompleteAsync(job.Id, job.VisitId, key, size, ct);

            logger.LogInformation("composited visit {VisitId} -> {Key} ({Size} bytes)",
                job.VisitId, key, size);
        }
        finally
        {
            try { Directory.Delete(workdir, recursive: true); } catch { /* best effort */ }
        }
    }

    private async Task FailJobAsync(ClaimedJob job, Exception ex, CancellationToken ct)
    {
        var giveUp = job.Attempts >= _opt.MaxAttempts;
        try
        {
            await jobs.FailAsync(job.Id, ex.ToString(), giveUp, ct);
        }
        catch (Exception inner)
        {
            logger.LogError(inner, "failed to record job failure for {JobId}", job.Id);
        }
        logger.LogError(ex, "job {JobId} {Outcome}", job.Id, giveUp ? "FAILED" : "requeued");
    }
}
