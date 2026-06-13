-- =============================================================================
-- Visitation recording schema — SQL Server 2022 (T-SQL)
-- Option C: track egress + deferred compositing
--
-- This file is idempotent: it creates the database if missing, then creates
-- tables/indexes only if they don't already exist, then seeds sample data.
-- It is applied by the `db-init` container (sqlcmd) on `docker compose up`,
-- or run manually:
--   sqlcmd -S 10.0.20.15,1433 -U sa -P 'i3vp2026!' -C -i db/schema.sqlserver.sql
--
-- Flow:
--   1. A visit is scheduled (rooms are created per visit).
--   2. When the call starts, track egress records each participant's tracks
--      to the raw-tracks bucket; one row per egress in `raw_track`.
--   3. When the call ends, a `composite_job` is enqueued (priority=normal).
--   4. The worker composites raw tracks into one mp4 in the recordings bucket
--      and writes a `recording` row. "Composite now" enqueues with priority=high.
-- =============================================================================

IF DB_ID(N'kleardo_ievp') IS NULL
    CREATE DATABASE [kleardo_ievp];
GO

USE [kleardo_ievp];
GO

-- ---- people & scheduling (minimal; expand for your full system) ------------

IF OBJECT_ID(N'dbo.inmate', N'U') IS NULL
CREATE TABLE dbo.inmate (
  id           UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_inmate_id DEFAULT NEWID(),
  registry_no  NVARCHAR(100)    NOT NULL,
  full_name    NVARCHAR(256)    NOT NULL,
  facility     NVARCHAR(256)    NOT NULL,
  created_at   DATETIMEOFFSET   NOT NULL CONSTRAINT DF_inmate_created DEFAULT SYSDATETIMEOFFSET(),
  CONSTRAINT PK_inmate PRIMARY KEY (id),
  CONSTRAINT UQ_inmate_registry UNIQUE (registry_no)
);
GO

IF OBJECT_ID(N'dbo.authorized_person', N'U') IS NULL
CREATE TABLE dbo.authorized_person (
  id          UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_authperson_id DEFAULT NEWID(),
  inmate_id   UNIQUEIDENTIFIER NOT NULL,
  full_name   NVARCHAR(256)    NOT NULL,
  email       NVARCHAR(256)    NULL,
  phone       NVARCHAR(64)     NULL,
  created_at  DATETIMEOFFSET   NOT NULL CONSTRAINT DF_authperson_created DEFAULT SYSDATETIMEOFFSET(),
  CONSTRAINT PK_authorized_person PRIMARY KEY (id),
  CONSTRAINT FK_authperson_inmate FOREIGN KEY (inmate_id)
      REFERENCES dbo.inmate(id) ON DELETE CASCADE
);
GO

IF OBJECT_ID(N'dbo.visit', N'U') IS NULL
CREATE TABLE dbo.visit (
  id            UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_visit_id DEFAULT NEWID(),
  inmate_id     UNIQUEIDENTIFIER NOT NULL,
  person_id     UNIQUEIDENTIFIER NOT NULL,
  room_name     NVARCHAR(256)    NOT NULL,          -- the LiveKit room name
  scheduled_at  DATETIMEOFFSET   NOT NULL,
  duration_min  INT              NOT NULL CONSTRAINT DF_visit_duration DEFAULT 60,
  status        NVARCHAR(20)     NOT NULL CONSTRAINT DF_visit_status DEFAULT 'scheduled',
  started_at    DATETIMEOFFSET   NULL,
  ended_at      DATETIMEOFFSET   NULL,
  created_at    DATETIMEOFFSET   NOT NULL CONSTRAINT DF_visit_created DEFAULT SYSDATETIMEOFFSET(),
  CONSTRAINT PK_visit PRIMARY KEY (id),
  CONSTRAINT UQ_visit_room UNIQUE (room_name),
  CONSTRAINT FK_visit_inmate FOREIGN KEY (inmate_id) REFERENCES dbo.inmate(id),
  CONSTRAINT FK_visit_person FOREIGN KEY (person_id) REFERENCES dbo.authorized_person(id),
  CONSTRAINT CK_visit_status CHECK (status IN ('scheduled','active','ended','cancelled'))
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_visit_status' AND object_id = OBJECT_ID(N'dbo.visit'))
    CREATE INDEX idx_visit_status ON dbo.visit(status);
GO

-- ---- raw recordings (one row per egress job started during the call) -------

IF OBJECT_ID(N'dbo.raw_track', N'U') IS NULL
CREATE TABLE dbo.raw_track (
  id            UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_rawtrack_id DEFAULT NEWID(),
  visit_id      UNIQUEIDENTIFIER NOT NULL,
  egress_id     NVARCHAR(128)    NOT NULL,          -- LiveKit egress id
  participant   NVARCHAR(256)    NOT NULL,          -- participant identity
  kind          NVARCHAR(10)     NOT NULL,
  object_key    NVARCHAR(1024)   NULL,              -- key in raw-tracks bucket (set on completion)
  status        NVARCHAR(20)     NOT NULL CONSTRAINT DF_rawtrack_status DEFAULT 'recording',
  created_at    DATETIMEOFFSET   NOT NULL CONSTRAINT DF_rawtrack_created DEFAULT SYSDATETIMEOFFSET(),
  completed_at  DATETIMEOFFSET   NULL,
  CONSTRAINT PK_raw_track PRIMARY KEY (id),
  CONSTRAINT FK_rawtrack_visit FOREIGN KEY (visit_id)
      REFERENCES dbo.visit(id) ON DELETE CASCADE,
  CONSTRAINT CK_rawtrack_kind CHECK (kind IN ('audio','video','av')),
  CONSTRAINT CK_rawtrack_status CHECK (status IN ('recording','complete','failed'))
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_raw_track_visit' AND object_id = OBJECT_ID(N'dbo.raw_track'))
    CREATE INDEX idx_raw_track_visit ON dbo.raw_track(visit_id);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_raw_track_egress' AND object_id = OBJECT_ID(N'dbo.raw_track'))
    CREATE INDEX idx_raw_track_egress ON dbo.raw_track(egress_id);
GO

-- ---- composite job queue ---------------------------------------------------

IF OBJECT_ID(N'dbo.composite_job', N'U') IS NULL
CREATE TABLE dbo.composite_job (
  id            UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_job_id DEFAULT NEWID(),
  visit_id      UNIQUEIDENTIFIER NOT NULL,
  priority      INT              NOT NULL CONSTRAINT DF_job_priority DEFAULT 100,  -- lower = sooner. 10=on-demand, 100=nightly
  status        NVARCHAR(20)     NOT NULL CONSTRAINT DF_job_status DEFAULT 'queued',
  attempts      INT              NOT NULL CONSTRAINT DF_job_attempts DEFAULT 0,
  error         NVARCHAR(MAX)    NULL,
  enqueued_at   DATETIMEOFFSET   NOT NULL CONSTRAINT DF_job_enqueued DEFAULT SYSDATETIMEOFFSET(),
  started_at    DATETIMEOFFSET   NULL,
  finished_at   DATETIMEOFFSET   NULL,
  CONSTRAINT PK_composite_job PRIMARY KEY (id),
  CONSTRAINT FK_job_visit FOREIGN KEY (visit_id)
      REFERENCES dbo.visit(id) ON DELETE CASCADE,
  CONSTRAINT CK_job_status CHECK (status IN ('queued','processing','done','failed'))
);
GO

-- Filtered index doubles as the "one active job per visit" guarantee
-- (SQL Server has no DEFERRABLE constraints; a filtered unique index is the
-- idiomatic replacement and matches the app's enqueue logic exactly).
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'ux_job_active' AND object_id = OBJECT_ID(N'dbo.composite_job'))
    CREATE UNIQUE INDEX ux_job_active ON dbo.composite_job(visit_id)
        WHERE status IN ('queued','processing');
GO

-- Pickup index so the worker can grab the next queued job efficiently.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_job_pickup' AND object_id = OBJECT_ID(N'dbo.composite_job'))
    CREATE INDEX idx_job_pickup ON dbo.composite_job(priority, enqueued_at)
        WHERE status = 'queued';
GO

-- ---- final composited recordings -------------------------------------------

IF OBJECT_ID(N'dbo.recording', N'U') IS NULL
CREATE TABLE dbo.recording (
  id            UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_recording_id DEFAULT NEWID(),
  visit_id      UNIQUEIDENTIFIER NOT NULL,
  object_key    NVARCHAR(1024)   NOT NULL,          -- key in recordings bucket
  size_bytes    BIGINT           NULL,
  duration_sec  INT              NULL,
  composited_at DATETIMEOFFSET   NOT NULL CONSTRAINT DF_recording_composited DEFAULT SYSDATETIMEOFFSET(),
  retain_until  DATETIMEOFFSET   NULL,              -- enforce legal retention
  CONSTRAINT PK_recording PRIMARY KEY (id),
  CONSTRAINT UQ_recording_visit UNIQUE (visit_id),  -- one final recording per visit
  CONSTRAINT FK_recording_visit FOREIGN KEY (visit_id)
      REFERENCES dbo.visit(id) ON DELETE CASCADE
);
GO

-- ---- audit log (every access to a recording, for legal compliance) ---------

IF OBJECT_ID(N'dbo.audit_event', N'U') IS NULL
CREATE TABLE dbo.audit_event (
  id          UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_audit_id DEFAULT NEWID(),
  visit_id    UNIQUEIDENTIFIER NULL,
  actor       NVARCHAR(256)    NOT NULL,            -- who did it
  action      NVARCHAR(64)     NOT NULL,            -- e.g. 'playback','composite_now','download'
  detail      NVARCHAR(MAX)    NULL CONSTRAINT CK_audit_detail_json CHECK (detail IS NULL OR ISJSON(detail) = 1),
  at          DATETIMEOFFSET   NOT NULL CONSTRAINT DF_audit_at DEFAULT SYSDATETIMEOFFSET(),
  CONSTRAINT PK_audit_event PRIMARY KEY (id),
  CONSTRAINT FK_audit_visit FOREIGN KEY (visit_id) REFERENCES dbo.visit(id)
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'idx_audit_visit' AND object_id = OBJECT_ID(N'dbo.audit_event'))
    CREATE INDEX idx_audit_visit ON dbo.audit_event(visit_id);
GO

-- =============================================================================
-- Seed data (sample). Idempotent — only inserted the first time.
-- Gives you one inmate, one authorized visitor, and one scheduled visit whose
-- room_name is 'call-test' so you can mint a token and try the pipeline.
-- Remove or replace for production.
-- =============================================================================

IF NOT EXISTS (SELECT 1 FROM dbo.inmate WHERE registry_no = N'REG-0001')
BEGIN
    DECLARE @inmate_id UNIQUEIDENTIFIER = NEWID();
    DECLARE @person_id UNIQUEIDENTIFIER = NEWID();

    INSERT INTO dbo.inmate (id, registry_no, full_name, facility)
    VALUES (@inmate_id, N'REG-0001', N'Sample Inmate', N'Facility A');

    INSERT INTO dbo.authorized_person (id, inmate_id, full_name, email, phone)
    VALUES (@person_id, @inmate_id, N'Sample Visitor', N'visitor@example.com', N'+10000000000');

    INSERT INTO dbo.visit (inmate_id, person_id, room_name, scheduled_at, duration_min, status)
    VALUES (@inmate_id, @person_id, N'call-test', SYSDATETIMEOFFSET(), 30, 'scheduled');
END
GO

PRINT 'kleardo_ievp schema ready';
GO
