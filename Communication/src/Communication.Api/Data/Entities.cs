namespace Communication.Data;

// Full row projections (Dapper maps snake_case columns to these PascalCase
// members; underscore matching is enabled at startup).

/// <summary>An incarcerated person who receives visits.</summary>
public sealed record Inmate
{
    /// <summary>Primary key.</summary>
    public Guid Id { get; init; }
    /// <summary>Unique registry / booking number.</summary>
    public string RegistryNo { get; init; } = "";
    public string FullName { get; init; } = "";
    /// <summary>Facility the inmate is held at.</summary>
    public string Facility { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>A person authorized to visit a given inmate.</summary>
public sealed record AuthorizedPerson
{
    /// <summary>Primary key.</summary>
    public Guid Id { get; init; }
    /// <summary>The inmate this person is authorized to visit.</summary>
    public Guid InmateId { get; init; }
    public string FullName { get; init; } = "";
    public string? Email { get; init; }
    public string? Phone { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>A scheduled visit (one LiveKit room per visit).</summary>
public sealed record Visit
{
    /// <summary>Primary key.</summary>
    public Guid Id { get; init; }
    public Guid InmateId { get; init; }
    /// <summary>The authorized person on the visit.</summary>
    public Guid PersonId { get; init; }
    /// <summary>The LiveKit room id (a GUID) clients join.</summary>
    public string RoomName { get; init; } = "";
    public DateTimeOffset ScheduledAt { get; init; }
    public int DurationMin { get; init; }
    /// <summary>scheduled | active | ended | cancelled.</summary>
    public string Status { get; init; } = "";
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

// Minimal projections of the SQL Server tables (Dapper maps snake_case columns
// to these PascalCase members; underscore matching is enabled at startup).

public sealed record VisitInfo
{
    public Guid Id { get; init; }
    public string RoomName { get; init; } = "";
    public string Status { get; init; } = "";
    public DateTimeOffset ScheduledAt { get; init; }
    public int DurationMin { get; init; }
}

public sealed record RawTrack
{
    public string Participant { get; init; } = "";
    public string ObjectKey { get; init; } = "";
}

public sealed record ClaimedJob
{
    public Guid Id { get; init; }
    public Guid VisitId { get; init; }
    public int Attempts { get; init; }
}
