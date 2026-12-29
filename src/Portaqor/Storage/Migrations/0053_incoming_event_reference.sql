-- portaqor: no transaction
-- An incoming reference identifies an event even when its job has expired. Omit rows that only remember a signature.
CREATE INDEX CONCURRENTLY IF NOT EXISTS incoming_event_reference ON portaqor.incoming_event (reference, job_id) WHERE event <> ''::text;
