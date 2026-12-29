-- Jobs that run one at a time for a key. Rows from before, and jobs without such a key, have none.
ALTER TABLE portaqor.job ADD COLUMN single_key bytea;
COMMENT ON COLUMN portaqor.job.single_key IS
    'SHA-256 of the key from OneAtATime. Only one unfinished job of a site and type can have it. The key itself is never stored.';
