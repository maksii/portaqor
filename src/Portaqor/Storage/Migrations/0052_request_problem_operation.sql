-- portaqor: no transaction
-- A staff search for a rarely refused operation should not walk all newer requests.
CREATE INDEX CONCURRENTLY IF NOT EXISTS request_problem_operation ON portaqor.request_problem (operation, id);
