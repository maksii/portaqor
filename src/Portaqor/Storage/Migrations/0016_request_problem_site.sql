-- portaqor: no transaction
-- Problems of one site, newest first.
CREATE INDEX CONCURRENTLY IF NOT EXISTS request_problem_site ON portaqor.request_problem (environment, site, id);
