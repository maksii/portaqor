-- Portaqor database, version 1. PostgreSQL 16 or later.
--
-- Run by the `upgrade` command inside ONE transaction, under an advisory lock, by the role that owns the schema.
-- The service role is not the owner. `upgrade --service-role NAME` grants it USAGE on the schema, SELECT, INSERT, UPDATE and
-- DELETE on the tables, only SELECT on schema_version, and SELECT, INSERT and TRUNCATE on each partition of
-- temporary_file_piece. It needs no right on sequences, because all numbers are identity columns.
--
-- Conventions
--   * Names (environment, site, job type, topic ...) use COLLATE "C": faster, and an operating system update that changes
--     the sort order of the default collation cannot damage these indexes.
--   * Every timestamp comes from the database clock. Ids are uuid version 7, made in .NET, so primary keys grow at one end.
--   * Who a row belongs to is in contact_id. A contact ID can also be in: record_id when record_table is 'contact',
--     shared_state (owner, scope_key, entry_key), temporary_file.owner_key and the topic of an event for one contact. "Export" and
--     "erase" look there too. No other column may hold one: who cancelled a job is 'contact', never the ID.
--   * Lengths are checked in code. Checks here protect state, not size, because a later version must be able to add values.

CREATE SCHEMA IF NOT EXISTS portaqor;

-- ---------------------------------------------------------------------------------------------------------------------
-- Deployment
-- ---------------------------------------------------------------------------------------------------------------------

CREATE TABLE portaqor.schema_version (
    version         integer     PRIMARY KEY,
    name            text        NOT NULL,
    checksum        bytea       NOT NULL,
    compatible_from integer     NOT NULL,
    applied_at      timestamptz NOT NULL DEFAULT now(),
    applied_by      text        NOT NULL,
    CHECK (compatible_from BETWEEN 1 AND version)
);
COMMENT ON TABLE  portaqor.schema_version IS 'One row for each applied migration file.';
COMMENT ON COLUMN portaqor.schema_version.compatible_from IS
    'Oldest schema version whose service may still run on this database. A service built for N starts when max(version) >= N and the newest row has compatible_from <= N.';

-- One row. The epoch is part of every stream position, so a position from before a restore is recognized.
CREATE TABLE portaqor.deployment (
    only_row    boolean     PRIMARY KEY DEFAULT true CHECK (only_row),
    epoch       uuid        NOT NULL DEFAULT gen_random_uuid(),
    epoch_since timestamptz NOT NULL DEFAULT now(),
    floor_tx    xid8        NOT NULL DEFAULT '0',
    floor_seq   bigint      NOT NULL DEFAULT 0
) WITH (fillfactor = 50);
COMMENT ON COLUMN portaqor.deployment.floor_tx IS
    'Position (floor_tx, floor_seq) of the newest event that retention removed. A page position below it gets reset.';
INSERT INTO portaqor.deployment DEFAULT VALUES;

CREATE TABLE portaqor.instance (
    id          uuid        PRIMARY KEY,
    name        text        NOT NULL,
    version     text        NOT NULL,
    roles       text[]      NOT NULL,
    job_slots   integer     NOT NULL DEFAULT 0,
    job_types   text[]      NOT NULL DEFAULT '{}',
    health      jsonb       NOT NULL DEFAULT '{}',
    started_at  timestamptz NOT NULL DEFAULT now(),
    seen_at     timestamptz NOT NULL DEFAULT now(),
    stopped_at  timestamptz
) WITH (fillfactor = 50);
COMMENT ON TABLE portaqor.instance IS
    'Running processes. Gives the total number of job slots for the site share, the job types nobody knows, and the health page. Written every 15 seconds; never used to decide who owns a job.';

-- ASP.NET Core Data Protection keys: page tokens and the redirect of a staff sign-in must open on every instance.
-- Whoever reads this table can make both. The staff session does not depend on it, see staff_session.
CREATE TABLE portaqor.protection_key (
    id          uuid        PRIMARY KEY,
    name        text        NOT NULL UNIQUE,
    xml         text        NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now()
);

-- Raises an error inside a batch when a condition does not hold, so that a unit of work is one round trip and still all or
-- nothing. Codes: PQ001 job no longer owned, PQ002 limit reached, PQ003 request key belongs to another call or is
-- already finished, PQ004 the state does not allow this.
CREATE FUNCTION portaqor.require(ok boolean, code text) RETURNS void
    LANGUAGE plpgsql VOLATILE
AS $$
BEGIN
    IF ok IS NOT TRUE THEN
        RAISE EXCEPTION 'portaqor: %', code USING ERRCODE = code;
    END IF;
END
$$;

-- ---------------------------------------------------------------------------------------------------------------------
-- Traverse: jobs
-- ---------------------------------------------------------------------------------------------------------------------

CREATE TABLE portaqor.job (
    id                  uuid        NOT NULL,
    environment         text        COLLATE "C" NOT NULL,
    site                text        COLLATE "C" NOT NULL,
    job_type            text        COLLATE "C" NOT NULL,
    job_version         integer     NOT NULL,

    originator_kind     text        COLLATE "C" NOT NULL,
    contact_id          uuid,
    originator_name     text        COLLATE "C",
    is_public           boolean     NOT NULL DEFAULT false,
    public_key_hash     bytea,

    state               text        COLLATE "C" NOT NULL DEFAULT 'queued',
    run_after           timestamptz NOT NULL DEFAULT now() - interval '5 seconds',
    attempt             integer     NOT NULL DEFAULT 0,
    worker_id           uuid,
    lease_until         timestamptz,
    failures            integer     NOT NULL DEFAULT 0,
    max_failures        integer     NOT NULL DEFAULT 5,
    deferrals           integer     NOT NULL DEFAULT 0,
    released            boolean     NOT NULL DEFAULT false,

    wait_name           text        COLLATE "C",
    wait_deadline       timestamptz,
    cancel_requested_at timestamptz,
    cancel_requested_by text,

    revision            integer     NOT NULL DEFAULT 1,
    percent             smallint,
    step                text,
    progress            jsonb,

    created_at          timestamptz NOT NULL DEFAULT now(),
    started_at          timestamptz,
    finished_at         timestamptz,
    error_code          text        COLLATE "C",
    reference           text        COLLATE "C" NOT NULL,
    trace_id            text        COLLATE "C",
    record_table        text        COLLATE "C",
    record_id           uuid,
    file_id             uuid,
    context             jsonb       NOT NULL DEFAULT '{}',
    input               jsonb,
    result              jsonb,
    item_failures       jsonb,

    CONSTRAINT job_pk PRIMARY KEY (id),
    CONSTRAINT job_state CHECK (state IN
        ('queued', 'running', 'waiting', 'succeeded', 'partly_succeeded', 'failed', 'cancelled', 'denied')),
    CONSTRAINT job_running CHECK ((state = 'running') = (lease_until IS NOT NULL)),
    CONSTRAINT job_owner CHECK (state <> 'running' OR worker_id IS NOT NULL),
    CONSTRAINT job_waiting CHECK ((state = 'waiting') = (wait_deadline IS NOT NULL)),
    CONSTRAINT job_finished CHECK ((state IN ('queued', 'running', 'waiting')) = (finished_at IS NULL)),
    CONSTRAINT job_originator CHECK (originator_kind <> 'contact' OR contact_id IS NOT NULL),
    CONSTRAINT job_public CHECK (NOT is_public OR contact_id IS NULL),
    CONSTRAINT job_public_key CHECK (is_public = (public_key_hash IS NOT NULL))
) WITH (
    fillfactor = 85,
    autovacuum_vacuum_scale_factor = 0.01,
    autovacuum_vacuum_threshold = 1000,
    autovacuum_analyze_scale_factor = 0.02,
    autovacuum_analyze_threshold = 1000,
    autovacuum_vacuum_insert_scale_factor = 0.05,
    autovacuum_vacuum_cost_delay = 1,
    toast.autovacuum_vacuum_scale_factor = 0.02,
    toast.autovacuum_vacuum_cost_delay = 1
);
COMMENT ON TABLE  portaqor.job IS 'Every job: started by a page, handler, schedule, incoming event, catch-up or outgoing webhook.';
COMMENT ON COLUMN portaqor.job.originator_kind IS 'contact, visitor, system or schedule. A job that sends a webhook is always system, whoever caused it.';
COMMENT ON COLUMN portaqor.job.attempt IS
    'Fencing number. Grows by one at every claim. Every write of a worker names (id, attempt, worker_id) and state running.';
COMMENT ON COLUMN portaqor.job.worker_id IS
    'instance.id of the owner. Part of the fence, because a database failover that loses the last commits can hand out the same attempt twice.';
COMMENT ON COLUMN portaqor.job.failures IS 'Handler errors and lost workers. The job fails when it reaches max_failures. Resuming, shutdown, throttling and outages do not count.';
COMMENT ON COLUMN portaqor.job.deferrals IS 'Requeues that do not count as a failure, only to compute a growing delay.';
COMMENT ON COLUMN portaqor.job.item_failures IS 'Failed items of a partly_succeeded job: [{"index": 3, "reason": "..."}]. Not to be confused with failures.';
COMMENT ON COLUMN portaqor.job.public_key_hash IS 'SHA-256 of the key that opens this job for a public visitor. Several jobs of one call share it.';
COMMENT ON COLUMN portaqor.job.cancel_requested_by IS '''contact'', ''visitor'', ''staff:{object ID}'', ''system:{name}'' or ''erase''. Never a contact ID.';
COMMENT ON COLUMN portaqor.job.released IS 'Staff allowed this job to run although the deployment is paused after a restore.';
COMMENT ON COLUMN portaqor.job.revision IS
    'Grows with every change a page can see. Pages ignore a job event with a lower revision than the one they have, because event positions are not in commit order.';
COMMENT ON COLUMN portaqor.job.run_after IS
    'Order inside a site, and the earliest start. Unchanged when a job resumes, so resumed work goes before new work. A job that may start at once gets a time 5 seconds in the past: a server clock that steps back a little then cannot hide it.';

-- Queue. One "lane" is (environment, site, is_public, job_type, job_version); the claim jumps from lane to lane and reads
-- only the first rows of each, so neither 10,000 waiting jobs of one site nor jobs of an unknown type cost anything.
CREATE INDEX job_queue ON portaqor.job (environment, site, is_public, job_type, job_version, run_after, id)
    WHERE state = 'queued';
-- Only running jobs: at most the number of worker slots. lease_until is not indexed, so renewing stays a HOT update.
CREATE INDEX job_running_now ON portaqor.job (environment, site, contact_id)
    WHERE state = 'running';
CREATE INDEX job_wait_deadline ON portaqor.job (wait_deadline)
    WHERE state = 'waiting';
-- "My jobs" and the limit of unfinished jobs: finished_at IS NULL, or finished_at of the last day.
CREATE INDEX job_own ON portaqor.job (environment, site, contact_id, finished_at)
    WHERE contact_id IS NOT NULL;
CREATE INDEX job_unfinished_public ON portaqor.job (environment, site)
    WHERE finished_at IS NULL AND is_public;
-- Empty except after a restore.
CREATE INDEX job_released ON portaqor.job (run_after, id)
    WHERE state = 'queued' AND released;
CREATE INDEX job_retention ON portaqor.job (finished_at)
    WHERE finished_at IS NOT NULL;
CREATE INDEX job_contact ON portaqor.job (contact_id, id)
    WHERE contact_id IS NOT NULL;
CREATE INDEX job_about_contact ON portaqor.job (record_id)
    WHERE record_table = 'contact';
CREATE INDEX job_not_succeeded ON portaqor.job (state, id)
    WHERE state IN ('failed', 'denied', 'partly_succeeded', 'cancelled');
CREATE INDEX job_type_recent ON portaqor.job (job_type, id);
CREATE INDEX job_reference ON portaqor.job (reference);

-- Whose turn it is. Written only by the claim, which one instance at a time runs, so it is never contended.
CREATE TABLE portaqor.job_turn (
    environment     text        COLLATE "C" NOT NULL,
    site            text        COLLATE "C" NOT NULL,
    last_started_at timestamptz NOT NULL,
    PRIMARY KEY (environment, site)
) WITH (fillfactor = 50, autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = 500);

CREATE TABLE portaqor.job_step (
    job_id      uuid        NOT NULL REFERENCES portaqor.job (id) ON DELETE CASCADE,
    name        text        COLLATE "C" NOT NULL,
    attempt     integer     NOT NULL,
    result      jsonb,
    duration_ms integer     NOT NULL,
    finished_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (job_id, name)
);
COMMENT ON TABLE portaqor.job_step IS 'Finished steps. A row exists only when the step is complete, so a resumed handler returns its result instead of running it.';

CREATE TABLE portaqor.job_input (
    job_id          uuid        NOT NULL REFERENCES portaqor.job (id) ON DELETE CASCADE,
    seq             bigint      GENERATED ALWAYS AS IDENTITY,
    name            text        COLLATE "C" NOT NULL,
    value           jsonb       NOT NULL,
    originator_kind text        COLLATE "C" NOT NULL,
    contact_id      uuid,
    originator_name text        COLLATE "C",
    received_at     timestamptz NOT NULL DEFAULT now(),
    used_by         text        COLLATE "C",
    PRIMARY KEY (job_id, seq),
    CONSTRAINT job_input_originator CHECK ((originator_kind = 'contact') = (contact_id IS NOT NULL))
);
COMMENT ON COLUMN portaqor.job_input.originator_kind IS 'Who sent it, for JobInput.From. ''erased'' after the data of the contact who sent it was erased.';
COMMENT ON COLUMN portaqor.job_input.used_by IS
    'Which wait consumed it, for example approval#2 for the second wait on "approval". Null while it is waiting to be used.';
CREATE UNIQUE INDEX job_input_once ON portaqor.job_input (job_id, used_by) WHERE used_by IS NOT NULL;
CREATE INDEX job_input_contact ON portaqor.job_input (contact_id) WHERE contact_id IS NOT NULL;

CREATE TABLE portaqor.job_timeline (
    job_id      uuid        NOT NULL REFERENCES portaqor.job (id) ON DELETE CASCADE,
    seq         bigint      GENERATED ALWAYS AS IDENTITY,
    at          timestamptz NOT NULL DEFAULT clock_timestamp(),
    kind        text        COLLATE "C" NOT NULL,
    attempt     integer     NOT NULL,
    duration_ms integer,
    detail      jsonb,
    PRIMARY KEY (job_id, seq)
) WITH (autovacuum_vacuum_scale_factor = 0.02, autovacuum_vacuum_threshold = 2000, autovacuum_vacuum_cost_delay = 1);
COMMENT ON COLUMN portaqor.job_timeline.kind IS
    'started, waiting, input, given_back, attempt_failed, worker_lost, cancel_requested, retried, released, or the final state of the job. Order by seq, never by time: the clock can step.';

-- ---------------------------------------------------------------------------------------------------------------------
-- Traverse: schedules and catch-up
-- ---------------------------------------------------------------------------------------------------------------------

CREATE TABLE portaqor.schedule (
    environment        text        COLLATE "C" NOT NULL,
    site               text        COLLATE "C" NOT NULL,
    name               text        COLLATE "C" NOT NULL,
    definition_hash    bytea       NOT NULL,
    definition_seen_at timestamptz NOT NULL DEFAULT now(),
    cron               text        NOT NULL,
    time_zone          text        NOT NULL,
    next_due_at        timestamptz,
    last_job_id        uuid,
    PRIMARY KEY (environment, site, name)
) WITH (fillfactor = 50);
COMMENT ON COLUMN portaqor.schedule.definition_seen_at IS
    'Refreshed every 30 seconds by instances with this definition. An instance with another definition takes over only when it is older than 2 minutes, so two versions side by side never switch it back and forth.';
COMMENT ON COLUMN portaqor.schedule.last_job_id IS 'No foreign key: retention may remove the job first.';

CREATE TABLE portaqor.schedule_run (
    environment text        COLLATE "C" NOT NULL,
    site        text        COLLATE "C" NOT NULL,
    name        text        COLLATE "C" NOT NULL,
    due_at      timestamptz NOT NULL,
    outcome     text        COLLATE "C" NOT NULL CHECK (outcome IN ('started', 'overlap', 'missed', 'manual')),
    job_id      uuid,
    skipped     integer     NOT NULL DEFAULT 0,
    decided_at  timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (environment, site, name, due_at)
);
COMMENT ON TABLE  portaqor.schedule_run IS 'The primary key is what allows each due time once.';
COMMENT ON COLUMN portaqor.schedule_run.skipped IS 'For outcome missed: how many due times up to due_at were left out.';
CREATE INDEX schedule_run_retention ON portaqor.schedule_run (decided_at);

CREATE TABLE portaqor.catch_up (
    environment  text        COLLATE "C" NOT NULL,
    name         text        COLLATE "C" NOT NULL,
    marker       text,
    marker_at    timestamptz,
    full_read_at timestamptz,
    reading_all  boolean     NOT NULL DEFAULT false,
    organization_id uuid,
    PRIMARY KEY (environment, name)
);
COMMENT ON COLUMN portaqor.catch_up.marker IS 'Dataverse change tracking link. Saved after each page, when its handler has returned.';
COMMENT ON COLUMN portaqor.catch_up.organization_id IS 'The organization that gave the marker. After a copy or restore another one can answer at the same address, and then the table is read again.';
COMMENT ON COLUMN portaqor.catch_up.reading_all IS 'The marker is inside a full read, so the next page belongs to it as well, also after a restart.';

-- ---------------------------------------------------------------------------------------------------------------------
-- Pipeline: repeated requests and shared limits
-- ---------------------------------------------------------------------------------------------------------------------

CREATE TABLE portaqor.request_key (
    key_hash       bytea       PRIMARY KEY,
    environment    text        COLLATE "C" NOT NULL,
    site           text        COLLATE "C" NOT NULL,
    contact_id     uuid,
    operation      text        COLLATE "C" NOT NULL,
    content_hash   bytea       NOT NULL,
    owner          uuid        NOT NULL,
    state          text        COLLATE "C" NOT NULL DEFAULT 'started' CHECK (state IN ('started', 'done', 'unknown')),
    deadline_at    timestamptz NOT NULL,
    record_deleted boolean     NOT NULL DEFAULT false,
    status         smallint,
    result         jsonb,
    job_id         uuid,
    file_hash      bytea,
    reference      text        COLLATE "C" NOT NULL,
    created_at     timestamptz NOT NULL DEFAULT now()
) WITH (fillfactor = 85, autovacuum_vacuum_scale_factor = 0.02, autovacuum_vacuum_threshold = 1000, autovacuum_vacuum_cost_delay = 1);
COMMENT ON TABLE  portaqor.request_key IS 'Idempotency keys of page calls.';
COMMENT ON COLUMN portaqor.request_key.key_hash IS
    'SHA-256 over environment, site, contact or "public", operation and key, each with its length. The key itself is never stored.';
COMMENT ON COLUMN portaqor.request_key.owner IS 'Made by the call that claimed the key. Only that call may finish or release it.';
COMMENT ON COLUMN portaqor.request_key.deadline_at IS
    'Started and past this time means outcome_unknown. It is computed when read, so nothing has to run for it.';
COMMENT ON COLUMN portaqor.request_key.file_hash IS
    'SHA-256 of a file that the operation passed on. It is known only after the operation has read the file, so it is not in content_hash.';
COMMENT ON COLUMN portaqor.request_key.result IS 'At most 64 KB. Null with state done means already_done.';
CREATE INDEX request_key_retention ON portaqor.request_key (created_at);
CREATE INDEX request_key_contact ON portaqor.request_key (contact_id) WHERE contact_id IS NOT NULL;

-- Unlogged: a crash forgets at most one window of counts.
CREATE UNLOGGED TABLE portaqor.counter (
    key_hash     bytea       NOT NULL,
    window_start timestamptz NOT NULL,
    hits         integer     NOT NULL,
    expires_at   timestamptz NOT NULL,
    PRIMARY KEY (key_hash, window_start)
) WITH (fillfactor = 60, autovacuum_vacuum_scale_factor = 0.05, autovacuum_vacuum_threshold = 1000, autovacuum_vacuum_cost_delay = 0);
CREATE INDEX counter_retention ON portaqor.counter (expires_at);

-- ---------------------------------------------------------------------------------------------------------------------
-- Echo: events and temporary shared state
-- ---------------------------------------------------------------------------------------------------------------------

CREATE TABLE portaqor.event (
    tx          xid8        NOT NULL DEFAULT pg_current_xact_id(),
    seq         bigint      GENERATED ALWAYS AS IDENTITY,
    created_at  timestamptz NOT NULL DEFAULT now(),
    environment text        COLLATE "C" NOT NULL,
    site        text        COLLATE "C",
    topic       text        COLLATE "C" NOT NULL,
    kind        text        COLLATE "C" NOT NULL,
    subject     text        COLLATE "C",
    revision    bigint,
    contact_id  uuid,
    payload     jsonb,
    PRIMARY KEY (tx, seq)
) WITH (autovacuum_vacuum_scale_factor = 0.02, autovacuum_vacuum_threshold = 1000,
        autovacuum_vacuum_insert_scale_factor = 0.1, autovacuum_vacuum_cost_delay = 1);
COMMENT ON TABLE  portaqor.event IS
    'Events for pages, and announcements for the instances themselves. Position is (tx, seq). A reader takes only rows with tx below the oldest running transaction.';
COMMENT ON COLUMN portaqor.event.topic IS 'Built by the server only: environment/site/kind/key.';
-- No more indexes than these two: this table takes the most inserts and deletes. Retention walks the primary key, and erasing
-- a contact may scan ten minutes of events.
CREATE INDEX event_topic ON portaqor.event (topic, tx, seq);

CREATE TABLE portaqor.shared_state (
    environment text        COLLATE "C" NOT NULL,
    site        text        COLLATE "C" NOT NULL,
    name        text        COLLATE "C" NOT NULL,
    scope_key   text        COLLATE "C" NOT NULL,
    entry_key   text        COLLATE "C" NOT NULL,
    contact_id  uuid,
    owner       text        COLLATE "C" NOT NULL,
    value       jsonb       NOT NULL,
    changed_at  timestamptz NOT NULL DEFAULT now(),
    expires_at  timestamptz NOT NULL,
    PRIMARY KEY (environment, site, name, scope_key, entry_key)
) WITH (fillfactor = 60, autovacuum_vacuum_scale_factor = 0.05, autovacuum_vacuum_threshold = 500, autovacuum_vacuum_cost_delay = 1);
COMMENT ON COLUMN portaqor.shared_state.owner IS
    'Who set it: contact:{id}, visitor:{hash of the key}, system:{name}, schedule:{name}. TrySetAsync replaces an entry that has not expired only for the same owner; SetAsync always.';
COMMENT ON COLUMN portaqor.shared_state.changed_at IS 'Equal to the transaction time when the value really changed. A refresh that only extends the time announces nothing.';
COMMENT ON COLUMN portaqor.shared_state.expires_at IS 'Not indexed on purpose: refreshing an entry then stays a HOT update, and the table is small.';
CREATE INDEX shared_state_contact ON portaqor.shared_state (contact_id) WHERE contact_id IS NOT NULL;

-- ---------------------------------------------------------------------------------------------------------------------
-- Rift: incoming events and outgoing webhooks
-- ---------------------------------------------------------------------------------------------------------------------

CREATE TABLE portaqor.incoming_event (
    key_hash    bytea       PRIMARY KEY,
    environment text        COLLATE "C" NOT NULL,
    site        text        COLLATE "C" NOT NULL,
    caller      text        COLLATE "C" NOT NULL,
    event       text        COLLATE "C" NOT NULL,
    event_id    text        NOT NULL,
    contact_id  uuid,
    job_id      uuid        NOT NULL,
    reference   text        COLLATE "C" NOT NULL,
    duplicates  integer     NOT NULL DEFAULT 0,
    received_at timestamptz NOT NULL DEFAULT now()
) WITH (fillfactor = 90);
COMMENT ON COLUMN portaqor.incoming_event.key_hash IS 'SHA-256 over environment, caller, event and event ID, each with its length. Without the site: changing the order of a caller''s sites must not make old events new.';
COMMENT ON COLUMN portaqor.incoming_event.site IS 'First site of the registration, which also owns the job.';
COMMENT ON COLUMN portaqor.incoming_event.contact_id IS 'A statement by the calling system. Never used for a permission check.';
CREATE INDEX incoming_event_retention ON portaqor.incoming_event (received_at);
CREATE INDEX incoming_event_job ON portaqor.incoming_event (job_id);
CREATE INDEX incoming_event_contact ON portaqor.incoming_event (contact_id) WHERE contact_id IS NOT NULL;

CREATE TABLE portaqor.webhook_endpoint (
    environment   text        COLLATE "C" NOT NULL,
    site          text        COLLATE "C" NOT NULL,
    name          text        COLLATE "C" NOT NULL,
    failing_since timestamptz,
    failures      integer     NOT NULL DEFAULT 0,
    paused_at     timestamptz,
    changed_by    text,
    PRIMARY KEY (environment, site, name)
) WITH (fillfactor = 50);

CREATE TABLE portaqor.webhook_delivery (
    id           uuid        PRIMARY KEY,
    environment  text        COLLATE "C" NOT NULL,
    site         text        COLLATE "C" NOT NULL,
    endpoint     text        COLLATE "C" NOT NULL,
    event_type   text        COLLATE "C" NOT NULL,
    contact_id   uuid,
    body         text        NOT NULL,
    job_id       uuid        NOT NULL,
    tries        integer     NOT NULL DEFAULT 0,
    last_status  smallint,
    last_error   text        COLLATE "C",
    last_try_at  timestamptz,
    created_at   timestamptz NOT NULL DEFAULT now()
) WITH (fillfactor = 90);
COMMENT ON COLUMN portaqor.webhook_delivery.id IS 'Sent as webhook-id. The same on every try and when staff send it again.';
COMMENT ON COLUMN portaqor.webhook_delivery.job_id IS
    'The job that sends it, a new one when staff send it again. Its state is the state of the delivery, so the two can never disagree.';
COMMENT ON COLUMN portaqor.webhook_delivery.body IS 'Exact text that is signed. jsonb would change it.';
CREATE INDEX webhook_delivery_retention ON portaqor.webhook_delivery (created_at);
CREATE INDEX webhook_delivery_contact ON portaqor.webhook_delivery (contact_id) WHERE contact_id IS NOT NULL;
CREATE INDEX webhook_delivery_job ON portaqor.webhook_delivery (job_id);

-- ---------------------------------------------------------------------------------------------------------------------
-- Files
-- ---------------------------------------------------------------------------------------------------------------------

-- Logged on purpose: after a crash the row is still there and the pieces are not, so the job can say "upload the file
-- again", and a file in an external store is never forgotten.
CREATE TABLE portaqor.temporary_file (
    id             uuid        PRIMARY KEY,
    environment    text        COLLATE "C" NOT NULL,
    site           text        COLLATE "C" NOT NULL,
    contact_id     uuid,
    owner_key      text        COLLATE "C" NOT NULL,
    slot           smallint    UNIQUE,
    name           text        NOT NULL,
    content_type   text        NOT NULL,
    reserved_bytes bigint      NOT NULL CHECK (reserved_bytes > 0),
    size_bytes     bigint,
    pieces         integer,
    sha256         bytea,
    scan           text        COLLATE "C" NOT NULL DEFAULT 'none' CHECK (scan IN ('none', 'pending', 'clean', 'refused')),
    job_id         uuid,
    created_at     timestamptz NOT NULL DEFAULT now(),
    completed_at   timestamptz,
    delete_after   timestamptz NOT NULL,
    CHECK ((completed_at IS NULL) = (size_bytes IS NULL))
) WITH (fillfactor = 70, autovacuum_vacuum_scale_factor = 0.05, autovacuum_vacuum_threshold = 200);
COMMENT ON COLUMN portaqor.temporary_file.owner_key IS 'Contact ID, system:{name} or public. The limits for one owner count by it.';
COMMENT ON COLUMN portaqor.temporary_file.slot IS 'Partition that holds the content. Null: the content is in an external store.';
COMMENT ON COLUMN portaqor.temporary_file.reserved_bytes IS 'Counted against the limits from the first byte. Set to size_bytes when the upload is complete.';
COMMENT ON COLUMN portaqor.temporary_file.job_id IS 'No foreign key: a job that ends sets delete_after, and delete_after counts in any case.';
COMMENT ON COLUMN portaqor.temporary_file.delete_after IS
    'From then on nobody may read the file. -infinity as soon as it is not needed. The row goes together with the content, so space that is really in use is always counted.';
CREATE INDEX temporary_file_due ON portaqor.temporary_file (delete_after);
CREATE INDEX temporary_file_job ON portaqor.temporary_file (job_id) WHERE job_id IS NOT NULL;

-- One small table for each file that is present. Deleting is TRUNCATE: the content leaves the disk at once. DELETE would leave
-- it there, also after VACUUM, and a shared table would grow to many times the size of its files.
CREATE TABLE portaqor.temporary_file_slot (
    slot    smallint PRIMARY KEY,
    file_id uuid     UNIQUE REFERENCES portaqor.temporary_file (id)
) WITH (fillfactor = 50);
COMMENT ON COLUMN portaqor.temporary_file_slot.file_id IS 'Null: free.';

-- No foreign key, because it would write to the log for every piece, and no CHECK, because its error message would print
-- content into the server log. The content of one file is in one partition, and every statement names that partition: through
-- the parent, a prepared statement would lock all 256.
CREATE TABLE portaqor.temporary_file_piece (
    slot    smallint NOT NULL,
    file_id uuid     NOT NULL,
    number  integer  NOT NULL,
    bytes   bytea    STORAGE EXTERNAL NOT NULL,
    PRIMARY KEY (slot, file_id, number)
) PARTITION BY LIST (slot);
COMMENT ON TABLE portaqor.temporary_file_piece IS 'Pieces of 512 KB, each committed by itself. Empty after a crash, failover or restore.';

-- Autovacuum is off, because TRUNCATE leaves nothing to clean and a running autovacuum would make it wait.
DO $$
BEGIN
    FOR i IN 0..255 LOOP
        EXECUTE format('CREATE UNLOGGED TABLE portaqor.temporary_file_piece_%s PARTITION OF portaqor.temporary_file_piece '
            'FOR VALUES IN (%s) WITH (autovacuum_enabled = false, toast.autovacuum_enabled = false)', to_char(i, 'FM000'), i);
        INSERT INTO portaqor.temporary_file_slot (slot) VALUES (i);
    END LOOP;
END
$$;

-- ---------------------------------------------------------------------------------------------------------------------
-- Vestige: audit
-- ---------------------------------------------------------------------------------------------------------------------

CREATE TABLE portaqor.audit_entry (
    id              uuid        PRIMARY KEY,
    environment     text        COLLATE "C" NOT NULL,
    site            text        COLLATE "C",
    originator_kind text        COLLATE "C" NOT NULL,
    contact_id      uuid,
    originator_name text        COLLATE "C",
    operation       text        COLLATE "C" NOT NULL,
    record_table    text        COLLATE "C",
    record_id       uuid,
    rule            text,
    roles           text[],
    reference       text        COLLATE "C" NOT NULL,
    job_id          uuid,
    intended_at     timestamptz NOT NULL DEFAULT now(),
    due_at          timestamptz NOT NULL,
    outcome         text        COLLATE "C",
    outcome_at      timestamptz,
    detail          jsonb,
    erased_at       timestamptz,
    CHECK ((outcome IS NULL) = (outcome_at IS NULL))
) WITH (fillfactor = 95, autovacuum_vacuum_insert_scale_factor = 0.05, autovacuum_vacuum_scale_factor = 0.05, autovacuum_analyze_scale_factor = 0.02);
COMMENT ON COLUMN portaqor.audit_entry.originator_name IS 'Registered name of a system or schedule. For staff the Entra object ID.';
COMMENT ON COLUMN portaqor.audit_entry.outcome IS
    'Null and past due_at means outcome unknown. An attempt of a job can also be waiting, given_back or attempt_failed.';
COMMENT ON COLUMN portaqor.audit_entry.erased_at IS 'The contact was erased: contact_id, record_id and detail were emptied, the fact that something happened stays.';
CREATE INDEX audit_entry_retention ON portaqor.audit_entry (intended_at);
CREATE INDEX audit_entry_contact ON portaqor.audit_entry (contact_id, id) WHERE contact_id IS NOT NULL;
CREATE INDEX audit_entry_about_contact ON portaqor.audit_entry (record_id) WHERE record_table = 'contact';
CREATE INDEX audit_entry_operation ON portaqor.audit_entry (operation, id);
CREATE INDEX audit_entry_reference ON portaqor.audit_entry (reference);
CREATE INDEX audit_entry_open ON portaqor.audit_entry (due_at) WHERE outcome IS NULL;

-- ---------------------------------------------------------------------------------------------------------------------
-- Scry: refused and failed requests, stored log entries, detailed logging
-- ---------------------------------------------------------------------------------------------------------------------

CREATE TABLE portaqor.request_problem (
    id              uuid        PRIMARY KEY,
    at              timestamptz NOT NULL DEFAULT now(),
    environment     text        COLLATE "C" NOT NULL,
    site            text        COLLATE "C",
    operation       text        COLLATE "C",
    originator_kind text        COLLATE "C" NOT NULL,
    contact_id      uuid,
    originator_name text        COLLATE "C",
    code            text        COLLATE "C" NOT NULL,
    status          smallint    NOT NULL,
    rule            text,
    reason          text,
    record_table    text        COLLATE "C",
    record_id       uuid,
    duration_ms     integer     NOT NULL,
    timing          jsonb,
    reference       text        COLLATE "C" NOT NULL,
    trace_id        text        COLLATE "C"
) WITH (autovacuum_vacuum_insert_scale_factor = 0.1, autovacuum_vacuum_scale_factor = 0.05);
CREATE INDEX request_problem_retention ON portaqor.request_problem (at);
CREATE INDEX request_problem_reference ON portaqor.request_problem (reference);
CREATE INDEX request_problem_about_contact ON portaqor.request_problem (record_id) WHERE record_table = 'contact';
CREATE INDEX request_problem_contact ON portaqor.request_problem (contact_id, id) WHERE contact_id IS NOT NULL;

-- Calls refused before sign-in are counted here, not stored one by one.
CREATE TABLE portaqor.refusal_count (
    hour        timestamptz NOT NULL,
    environment text        COLLATE "C" NOT NULL,
    site        text        COLLATE "C" NOT NULL,
    reason      text        COLLATE "C" NOT NULL,
    calls       bigint      NOT NULL,
    PRIMARY KEY (hour, environment, site, reason)
) WITH (fillfactor = 70);

CREATE TABLE portaqor.log_entry (
    id          bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    at          timestamptz NOT NULL,
    environment text        COLLATE "C",
    site        text        COLLATE "C",
    contact_id  uuid,
    reference   text        COLLATE "C",
    job_id      uuid,
    attempt     integer,
    level       smallint    NOT NULL,
    category    text        COLLATE "C" NOT NULL,
    event_id    integer     NOT NULL,
    message     text        NOT NULL,
    exception   text,
    properties  jsonb
) WITH (autovacuum_vacuum_insert_scale_factor = 0.1, autovacuum_vacuum_scale_factor = 0.05);
COMMENT ON TABLE portaqor.log_entry IS 'Log entries of jobs, refusals and failures only, after redaction, for the staff page.';
CREATE INDEX log_entry_retention ON portaqor.log_entry (at);
CREATE INDEX log_entry_reference ON portaqor.log_entry (reference, id) WHERE reference IS NOT NULL;
CREATE INDEX log_entry_job ON portaqor.log_entry (job_id, id) WHERE job_id IS NOT NULL;
CREATE INDEX log_entry_contact ON portaqor.log_entry (contact_id) WHERE contact_id IS NOT NULL;

CREATE TABLE portaqor.log_switch (
    id          uuid        PRIMARY KEY,
    environment text        COLLATE "C",
    kind        text        COLLATE "C" NOT NULL CHECK (kind IN ('contact', 'operation', 'job')),
    contact_id  uuid,
    value       text        COLLATE "C",
    created_by  text        NOT NULL,
    created_at  timestamptz NOT NULL DEFAULT now(),
    expires_at  timestamptz NOT NULL,
    CHECK ((kind = 'contact') = (contact_id IS NOT NULL)),
    CHECK ((kind = 'contact') = (value IS NULL)),
    CHECK (expires_at <= created_at + interval '24 hours')
);
COMMENT ON TABLE portaqor.log_switch IS 'Detailed logging for one contact, operation or job, at most 24 hours.';

-- ---------------------------------------------------------------------------------------------------------------------
-- One contact's data
-- ---------------------------------------------------------------------------------------------------------------------

-- Every job that holds data of one contact: started by the contact, about the contact's own row, caused by an event that names
-- the contact, or sending a webhook about the contact. The last two have a system as originator.
CREATE FUNCTION portaqor.contact_jobs(environment text, contact uuid) RETURNS SETOF uuid
    LANGUAGE sql STABLE
AS $$
    SELECT j.id FROM portaqor.job j WHERE j.contact_id = $2 AND j.environment = $1
    UNION
    SELECT j.id FROM portaqor.job j WHERE j.record_table = 'contact' AND j.record_id = $2 AND j.environment = $1
    UNION
    SELECT i.job_id FROM portaqor.incoming_event i WHERE i.contact_id = $2 AND i.environment = $1
    UNION
    SELECT d.job_id FROM portaqor.webhook_delivery d WHERE d.contact_id = $2 AND d.environment = $1
$$;

-- ---------------------------------------------------------------------------------------------------------------------
-- Staff page
-- ---------------------------------------------------------------------------------------------------------------------

CREATE TABLE portaqor.staff_session (
    key_hash        bytea       PRIMARY KEY CHECK (octet_length(key_hash) = 32),
    tenant_id       uuid        NOT NULL,
    object_id       uuid        NOT NULL,
    display_name    text        NOT NULL,
    role            text        COLLATE "C" NOT NULL CHECK (role IN ('admin', 'viewer')),
    role_checked_at timestamptz NOT NULL DEFAULT now(),
    created_at      timestamptz NOT NULL DEFAULT now(),
    expires_at      timestamptz NOT NULL,
    CHECK (expires_at <= created_at + interval '8 hours')
) WITH (fillfactor = 70);
COMMENT ON COLUMN portaqor.staff_session.key_hash IS 'SHA-256 of the 32 random bytes in the cookie. The bytes themselves are never stored.';
COMMENT ON COLUMN portaqor.staff_session.role_checked_at IS 'Last time Dataverse confirmed the role.';
CREATE INDEX staff_session_retention ON portaqor.staff_session (expires_at);
