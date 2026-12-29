-- Deployment-wide maintenance. One timestamp per application task, with no business data.
CREATE TABLE portaqor.host_retention (
    name        text COLLATE "C" PRIMARY KEY,
    finished_at timestamptz NOT NULL
);
