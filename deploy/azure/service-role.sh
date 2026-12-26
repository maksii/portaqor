#!/bin/sh
# Runs before "upgrade" in the upgrade job of Azure: makes the role that the service signs in with, and sets its password, also a new one.
# The role owns nothing; "upgrade --service-role" gives it what it needs. psql takes PGHOST, PGDATABASE, PGUSER and PGPASSWORD from
# the environment, and the name and password of the role are SERVICE_ROLE and SERVICE_PASSWORD.
set -eu
psql -v ON_ERROR_STOP=1 --quiet <<'SQL'
\getenv role SERVICE_ROLE
SELECT format('CREATE ROLE %I LOGIN', :'role') WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = :'role')
\gexec
SQL
# psql hashes the password itself (SCRAM) and sends only the hash, so the password never reaches the server or its log. Without a
# terminal it reads the password from its input, twice. printf is part of the shell: the password is in no argument of a program.
printf '%s\n%s\n' "$SERVICE_PASSWORD" "$SERVICE_PASSWORD" | psql -v ON_ERROR_STOP=1 --quiet -c "\\password \"$SERVICE_ROLE\""
