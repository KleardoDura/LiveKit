using System.Text.Json;
using Dapper;

namespace Communication.Data;

// ---------------------------------------------------------------------------
// Visit
// ---------------------------------------------------------------------------
public interface IVisitRepository
{
    Task<VisitInfo?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<Guid?> GetIdByRoomAsync(string roomName, CancellationToken ct = default);
    Task<VisitInfo?> GetByRoomAsync(string roomName, CancellationToken ct = default);
    Task<IReadOnlyList<Visit>> GetAllAsync(CancellationToken ct = default);
    Task<(Guid VisitId, Guid RoomId)> CreateAsync(
        Guid inmateId, Guid personId, DateTimeOffset scheduledAt, int durationMin, CancellationToken ct = default);
    Task MarkActiveAsync(Guid id, CancellationToken ct = default);
    Task MarkEndedAsync(Guid id, CancellationToken ct = default);
}

public sealed class VisitRepository(IDbConnectionFactory db) : IVisitRepository
{
    public async Task<VisitInfo?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<VisitInfo>(
            "SELECT id, room_name, status, scheduled_at, duration_min FROM visit WHERE id = @id",
            new { id });
    }

    public async Task<Guid?> GetIdByRoomAsync(string roomName, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Guid?>(
            "SELECT id FROM visit WHERE room_name = @roomName", new { roomName });
    }

    public async Task<VisitInfo?> GetByRoomAsync(string roomName, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<VisitInfo>(
            "SELECT id, room_name, status, scheduled_at, duration_min FROM visit WHERE room_name = @roomName",
            new { roomName });
    }

    public async Task<IReadOnlyList<Visit>> GetAllAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        var rows = await conn.QueryAsync<Visit>(
            @"SELECT id, inmate_id, person_id, room_name, scheduled_at, duration_min,
                     status, started_at, ended_at, created_at
                FROM visit
               ORDER BY created_at DESC");
        return rows.AsList();
    }

    // One LiveKit room per visit: room_name is a freshly generated GUID.
    public async Task<(Guid VisitId, Guid RoomId)> CreateAsync(
        Guid inmateId, Guid personId, DateTimeOffset scheduledAt, int durationMin, CancellationToken ct = default)
    {
        var visitId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        await using var conn = await db.OpenAsync(ct);
        await conn.ExecuteAsync(
            @"INSERT INTO visit (id, inmate_id, person_id, room_name, scheduled_at, duration_min, status)
              VALUES (@visitId, @inmateId, @personId, @roomName, @scheduledAt, @durationMin, 'scheduled')",
            new { visitId, inmateId, personId, roomName = roomId.ToString(), scheduledAt, durationMin });
        return (visitId, roomId);
    }

    public async Task MarkActiveAsync(Guid id, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await conn.ExecuteAsync(
            @"UPDATE visit SET status='active',
                     started_at=COALESCE(started_at, SYSDATETIMEOFFSET())
               WHERE id=@id", new { id });
    }

    public async Task MarkEndedAsync(Guid id, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await conn.ExecuteAsync(
            "UPDATE visit SET status='ended', ended_at=SYSDATETIMEOFFSET() WHERE id=@id",
            new { id });
    }
}

// ---------------------------------------------------------------------------
// Raw tracks
// ---------------------------------------------------------------------------
public interface IRawTrackRepository
{
    Task<bool> IsRecordingAsync(Guid visitId, string participant, CancellationToken ct = default);
    Task InsertAsync(Guid visitId, string egressId, string participant, CancellationToken ct = default);
    Task CompleteByEgressAsync(string egressId, string? objectKey, CancellationToken ct = default);
    Task<IReadOnlyList<RawTrack>> GetCompletedAsync(Guid visitId, CancellationToken ct = default);
}

public sealed class RawTrackRepository(IDbConnectionFactory db) : IRawTrackRepository
{
    public async Task<bool> IsRecordingAsync(Guid visitId, string participant, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        var id = await conn.QueryFirstOrDefaultAsync<Guid?>(
            @"SELECT TOP 1 id FROM raw_track
               WHERE visit_id=@visitId AND participant=@participant AND status='recording'",
            new { visitId, participant });
        return id is not null;
    }

    public async Task InsertAsync(Guid visitId, string egressId, string participant, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await conn.ExecuteAsync(
            @"INSERT INTO raw_track (visit_id, egress_id, participant, kind, status)
              VALUES (@visitId, @egressId, @participant, 'av', 'recording')",
            new { visitId, egressId, participant });
    }

    public async Task CompleteByEgressAsync(string egressId, string? objectKey, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await conn.ExecuteAsync(
            @"UPDATE raw_track
                 SET status='complete', object_key=@objectKey, completed_at=SYSDATETIMEOFFSET()
               WHERE egress_id=@egressId",
            new { egressId, objectKey });
    }

    public async Task<IReadOnlyList<RawTrack>> GetCompletedAsync(Guid visitId, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        var rows = await conn.QueryAsync<RawTrack>(
            @"SELECT participant, object_key
                FROM raw_track
               WHERE visit_id=@visitId AND status='complete' AND object_key IS NOT NULL
               ORDER BY created_at ASC",
            new { visitId });
        return rows.AsList();
    }
}

// ---------------------------------------------------------------------------
// Composite job queue
// ---------------------------------------------------------------------------
public interface ICompositeJobRepository
{
    Task EnqueueAsync(Guid visitId, int priority, CancellationToken ct = default);
    Task<ClaimedJob?> ClaimNextAsync(CancellationToken ct = default);
    Task CompleteAsync(Guid jobId, Guid visitId, string objectKey, long sizeBytes, CancellationToken ct = default);
    Task FailAsync(Guid jobId, string error, bool giveUp, CancellationToken ct = default);
}

public sealed class CompositeJobRepository(IDbConnectionFactory db) : ICompositeJobRepository
{
    // Bump-or-insert: if a queued/processing job already exists for the visit,
    // only raise its priority (lower number = sooner); otherwise insert.
    public async Task EnqueueAsync(Guid visitId, int priority, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        var active = await conn.QueryFirstOrDefaultAsync<(Guid Id, int Priority)?>(
            @"SELECT TOP 1 id AS Id, priority AS Priority FROM composite_job
               WHERE visit_id=@visitId AND status IN ('queued','processing')
               ORDER BY priority ASC",
            new { visitId });

        if (active is { } job)
        {
            if (priority < job.Priority)
                await conn.ExecuteAsync(
                    "UPDATE composite_job SET priority=@priority WHERE id=@id",
                    new { priority, id = job.Id });
            return;
        }

        await conn.ExecuteAsync(
            @"INSERT INTO composite_job (visit_id, priority, status)
              VALUES (@visitId, @priority, 'queued')",
            new { visitId, priority });
    }

    // Atomic, priority-ordered claim — SQL Server's skip-locked dequeue.
    public async Task<ClaimedJob?> ClaimNextAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<ClaimedJob>(
            @";WITH next_job AS (
                  SELECT TOP (1) id, visit_id, attempts, status, started_at
                    FROM composite_job WITH (UPDLOCK, READPAST, ROWLOCK)
                   WHERE status='queued'
                   ORDER BY priority ASC, enqueued_at ASC
               )
               UPDATE next_job
                  SET status='processing', started_at=SYSDATETIMEOFFSET(), attempts=attempts+1
               OUTPUT inserted.id AS Id, inserted.visit_id AS VisitId, inserted.attempts AS Attempts;");
    }

    // Upsert the recording and mark the job done, atomically.
    public async Task CompleteAsync(Guid jobId, Guid visitId, string objectKey, long sizeBytes, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await using var tx = (Microsoft.Data.SqlClient.SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await conn.ExecuteAsync(
                @"MERGE recording AS target
                  USING (SELECT @visitId AS visit_id) AS src
                     ON target.visit_id = src.visit_id
                  WHEN MATCHED THEN
                    UPDATE SET object_key=@objectKey, size_bytes=@sizeBytes, composited_at=SYSDATETIMEOFFSET()
                  WHEN NOT MATCHED THEN
                    INSERT (visit_id, object_key, size_bytes) VALUES (@visitId, @objectKey, @sizeBytes);",
                new { visitId, objectKey, sizeBytes }, tx);

            await conn.ExecuteAsync(
                "UPDATE composite_job SET status='done', finished_at=SYSDATETIMEOFFSET() WHERE id=@jobId",
                new { jobId }, tx);

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task FailAsync(Guid jobId, string error, bool giveUp, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await conn.ExecuteAsync(
            @"UPDATE composite_job
                 SET status=@status, error=@error,
                     finished_at=CASE WHEN @giveUp = 1 THEN SYSDATETIMEOFFSET() ELSE NULL END
               WHERE id=@jobId",
            new
            {
                jobId,
                status = giveUp ? "failed" : "queued",
                error = error.Length > 1000 ? error[..1000] : error,
                giveUp = giveUp ? 1 : 0,
            });
    }
}

// ---------------------------------------------------------------------------
// Recordings
// ---------------------------------------------------------------------------
public interface IRecordingRepository
{
    Task<string?> GetObjectKeyAsync(Guid visitId, CancellationToken ct = default);
}

public sealed class RecordingRepository(IDbConnectionFactory db) : IRecordingRepository
{
    public async Task<string?> GetObjectKeyAsync(Guid visitId, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<string?>(
            "SELECT object_key FROM recording WHERE visit_id=@visitId", new { visitId });
    }
}

// ---------------------------------------------------------------------------
// Audit
// ---------------------------------------------------------------------------
public interface IAuditRepository
{
    Task WriteAsync(Guid visitId, string actor, string action, object detail, CancellationToken ct = default);
}

public sealed class AuditRepository(IDbConnectionFactory db) : IAuditRepository
{
    public async Task WriteAsync(Guid visitId, string actor, string action, object detail, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        await conn.ExecuteAsync(
            @"INSERT INTO audit_event (visit_id, actor, action, detail)
              VALUES (@visitId, @actor, @action, @detail)",
            new { visitId, actor, action, detail = JsonSerializer.Serialize(detail) });
    }
}

// ---------------------------------------------------------------------------
// People (inmates + authorized persons)
// ---------------------------------------------------------------------------
public interface IPeopleRepository
{
    Task<IReadOnlyList<Inmate>> GetInmatesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<AuthorizedPerson>> GetAuthorizedPersonsAsync(CancellationToken ct = default);
    Task<Inmate?> GetInmateAsync(Guid id, CancellationToken ct = default);
    Task<AuthorizedPerson?> GetAuthorizedPersonAsync(Guid id, CancellationToken ct = default);

    // seeding helpers
    Task<bool> InmateExistsByRegistryAsync(string registryNo, CancellationToken ct = default);
    Task<Guid> InsertInmateAsync(string registryNo, string fullName, string facility, CancellationToken ct = default);
    Task<Guid> InsertAuthorizedPersonAsync(Guid inmateId, string fullName, string? email, string? phone, CancellationToken ct = default);
}

public sealed class PeopleRepository(IDbConnectionFactory db) : IPeopleRepository
{
    public async Task<IReadOnlyList<Inmate>> GetInmatesAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        var rows = await conn.QueryAsync<Inmate>(
            "SELECT id, registry_no, full_name, facility, created_at FROM inmate ORDER BY created_at DESC");
        return rows.AsList();
    }

    public async Task<IReadOnlyList<AuthorizedPerson>> GetAuthorizedPersonsAsync(CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        var rows = await conn.QueryAsync<AuthorizedPerson>(
            "SELECT id, inmate_id, full_name, email, phone, created_at FROM authorized_person ORDER BY created_at DESC");
        return rows.AsList();
    }

    public async Task<Inmate?> GetInmateAsync(Guid id, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Inmate>(
            "SELECT id, registry_no, full_name, facility, created_at FROM inmate WHERE id = @id", new { id });
    }

    public async Task<AuthorizedPerson?> GetAuthorizedPersonAsync(Guid id, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<AuthorizedPerson>(
            "SELECT id, inmate_id, full_name, email, phone, created_at FROM authorized_person WHERE id = @id", new { id });
    }

    public async Task<bool> InmateExistsByRegistryAsync(string registryNo, CancellationToken ct = default)
    {
        await using var conn = await db.OpenAsync(ct);
        var id = await conn.QueryFirstOrDefaultAsync<Guid?>(
            "SELECT id FROM inmate WHERE registry_no = @registryNo", new { registryNo });
        return id is not null;
    }

    public async Task<Guid> InsertInmateAsync(string registryNo, string fullName, string facility, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await using var conn = await db.OpenAsync(ct);
        await conn.ExecuteAsync(
            "INSERT INTO inmate (id, registry_no, full_name, facility) VALUES (@id, @registryNo, @fullName, @facility)",
            new { id, registryNo, fullName, facility });
        return id;
    }

    public async Task<Guid> InsertAuthorizedPersonAsync(Guid inmateId, string fullName, string? email, string? phone, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        await using var conn = await db.OpenAsync(ct);
        await conn.ExecuteAsync(
            "INSERT INTO authorized_person (id, inmate_id, full_name, email, phone) VALUES (@id, @inmateId, @fullName, @email, @phone)",
            new { id, inmateId, fullName, email, phone });
        return id;
    }
}
