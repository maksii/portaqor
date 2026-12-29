-- Work that must not overlap: jobs of any type and operations share a lock by name and key. For the whole environment, because all its sites change the
-- same rows of Dataverse. The database takes and frees the lock of a job itself: a job can start and end in its worker, in a sweep, by a page, by staff or
-- in an instance of the version before, and none of them may go past it.
CREATE TABLE portaqor.exclusive_lock (
    environment     text        NOT NULL,
    key_hash        bytea       NOT NULL,
    name            text        NOT NULL,
    site            text        NOT NULL,
    job_id          uuid        UNIQUE REFERENCES portaqor.job (id) ON DELETE CASCADE,
    call_id         uuid,
    until           timestamptz,
    originator_kind text        NOT NULL,
    contact_id      uuid,
    originator_name text,
    reference       text        NOT NULL,
    since           timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (environment, key_hash),
    CONSTRAINT exclusive_lock_holder CHECK ((job_id IS NULL) = (call_id IS NOT NULL) AND (job_id IS NULL) = (until IS NOT NULL))
);
-- It has a row only while somebody works, so it stays small and needs no more indexes.
COMMENT ON TABLE portaqor.exclusive_lock IS 'Who works alone on what. A job holds its lock until it has ended, also over retries and waits. An operation holds it until its end, or until the time in until.';
COMMENT ON COLUMN portaqor.exclusive_lock.key_hash IS 'SHA-256 of the name and the key from Exclusive. The key itself is never stored.';
COMMENT ON COLUMN portaqor.exclusive_lock.call_id IS 'One call of an operation. Its process can be gone, so until says when the lock is free in any case.';

ALTER TABLE portaqor.job
    ADD COLUMN lock_name    text,
    ADD COLUMN lock_hash    bytea,
    ADD COLUMN lock_checked boolean NOT NULL DEFAULT false;
COMMENT ON COLUMN portaqor.job.lock_hash IS 'The lock from Exclusive that this job needs while it runs, as key_hash in exclusive_lock. It holds the lock when that table names it.';
COMMENT ON COLUMN portaqor.job.lock_checked IS
    'An instance with Exclusive for this type has decided on lock_hash. False: stored by one without the rule, so another one has to look at the job.';

ALTER TABLE portaqor.instance ADD COLUMN lock_types text[] NOT NULL DEFAULT '{}';
COMMENT ON COLUMN portaqor.instance.lock_types IS 'Job types with Exclusive that this worker looks after.';

-- A job of an instance without a rule waits a moment, as in 0028, now also for Exclusive.
CREATE OR REPLACE FUNCTION portaqor.hold_unchecked_job() RETURNS trigger
    LANGUAGE plpgsql VOLATILE
AS $$
BEGIN
    IF NEW.state = 'queued' AND EXISTS (
        SELECT 1 FROM portaqor.instance i
         WHERE (NOT NEW.single_checked AND NEW.job_type = ANY (i.single_types) OR NOT NEW.lock_checked AND NEW.job_type = ANY (i.lock_types))
           AND i.stopped_at IS NULL AND i.seen_at > now() - interval '1 minute')
    THEN
        NEW.run_after := greatest(NEW.run_after, now() + interval '30 seconds');
    END IF;
    RETURN NEW;
END
$$;
-- Beside the trigger of 0028, which covers the jobs without a check of their key.
CREATE TRIGGER job_hold_unlocked BEFORE INSERT ON portaqor.job
    FOR EACH ROW WHEN (NEW.single_checked AND NOT NEW.lock_checked) EXECUTE FUNCTION portaqor.hold_unchecked_job();

-- True when the lock belongs to this work now. p_from: a call that hands its own lock over to the job that it starts. ON CONFLICT waits for a transaction
-- that has the row and then decides by the row as it is, so of two at the same moment one wins.
CREATE FUNCTION portaqor.take_lock(p_environment text, p_hash bytea, p_name text, p_site text, p_job uuid, p_call uuid, p_time interval, p_from uuid,
                                   p_kind text, p_contact uuid, p_originator text, p_reference text) RETURNS boolean
    LANGUAGE plpgsql VOLATILE
AS $$
BEGIN
    INSERT INTO portaqor.exclusive_lock AS l (environment, key_hash, name, site, job_id, call_id, until, originator_kind, contact_id, originator_name, reference)
    VALUES (p_environment, p_hash, p_name, p_site, p_job, p_call, clock_timestamp() + p_time, p_kind, p_contact, p_originator, p_reference)
    ON CONFLICT (environment, key_hash) DO UPDATE
       SET site = excluded.site, job_id = excluded.job_id, call_id = excluded.call_id, until = excluded.until, originator_kind = excluded.originator_kind,
           contact_id = excluded.contact_id, originator_name = excluded.originator_name, reference = excluded.reference,
           since = CASE WHEN l.job_id = excluded.job_id THEN l.since ELSE excluded.since END
     WHERE l.until < clock_timestamp() OR l.job_id = excluded.job_id OR l.call_id = excluded.call_id OR l.call_id = p_from;
    RETURN FOUND;
END
$$;

-- A job without its lock is not claimed: the update leaves it out and it stays in the queue. One that runs already, in an instance without the rule, takes
-- the lock if it can.
CREATE FUNCTION portaqor.lock_running_job() RETURNS trigger
    LANGUAGE plpgsql VOLATILE
AS $$
BEGIN
    IF portaqor.take_lock(NEW.environment, NEW.lock_hash, NEW.lock_name, NEW.site, NEW.id, NULL, NULL, NULL,
                          NEW.originator_kind, NEW.contact_id, NEW.originator_name, NEW.reference) OR OLD.state = 'running'
    THEN
        RETURN NEW;
    END IF;
    RETURN NULL;
END
$$;
CREATE TRIGGER job_lock BEFORE UPDATE OF state, lock_hash ON portaqor.job
    FOR EACH ROW WHEN (NEW.state = 'running' AND NEW.lock_hash IS NOT NULL AND (OLD.state <> 'running' OR OLD.lock_hash IS NULL))
    EXECUTE FUNCTION portaqor.lock_running_job();

CREATE FUNCTION portaqor.free_job_lock() RETURNS trigger
    LANGUAGE plpgsql VOLATILE
AS $$
BEGIN
    DELETE FROM portaqor.exclusive_lock WHERE environment = NEW.environment AND key_hash = NEW.lock_hash AND job_id = NEW.id;
    RETURN NULL;
END
$$;
CREATE TRIGGER job_unlock AFTER UPDATE OF finished_at ON portaqor.job
    FOR EACH ROW WHEN (OLD.finished_at IS NULL AND NEW.finished_at IS NOT NULL AND NEW.lock_hash IS NOT NULL) EXECUTE FUNCTION portaqor.free_job_lock();
