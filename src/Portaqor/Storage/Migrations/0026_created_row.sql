-- Rows of Dataverse whose ID a job chose. A create that is repeated finds here whether the row that exists is its own.
CREATE TABLE portaqor.created_row (
    environment text        COLLATE "C" NOT NULL,
    row_table   text        COLLATE "C" NOT NULL,
    row_id      uuid        NOT NULL,
    job_id      uuid        NOT NULL REFERENCES portaqor.job (id) ON DELETE CASCADE,
    claimed_at  timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (environment, row_table, row_id)
);
COMMENT ON TABLE portaqor.created_row IS
    'Written before the row is sent and only while Dataverse has no row with this ID, so a row that exists later is from this job. Site and originator are those of the job.';
