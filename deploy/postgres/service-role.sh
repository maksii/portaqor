#!/bin/sh
# Runs once, when PostgreSQL makes an empty database. The service signs in with this role, which owns nothing;
# "upgrade --service-role portaqor_service" gives it what it needs.
# Its password is not that of the superuser: whoever reads the settings of the host must not become the owner of the database.
: "${PORTAQOR_SERVICE_PASSWORD:?}"
psql -v ON_ERROR_STOP=1 -v password="$PORTAQOR_SERVICE_PASSWORD" --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" <<'SQL'
CREATE ROLE portaqor_service LOGIN PASSWORD :'password';
SQL
