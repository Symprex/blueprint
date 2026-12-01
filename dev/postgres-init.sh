#!/bin/bash
# Creates the databases Blueprint's tests use, on every start, so adding one here reaches every developer's existing
# container at its next start rather than only a fresh volume. Copied from Signature365's dev/postgres-init.sh.
set -eu
set -o pipefail 2>/dev/null || true

# App user passed through from entrypoint
APP_USER="${POSTGRES_APP_USER:-${POSTGRES_USER:-}}"
if [ -z "${APP_USER}" ]; then
  echo "POSTGRES_APP_USER (or POSTGRES_USER) must be set"
  exit 1
fi

SUPERUSER="${POSTGRES_SUPERUSER:-postgres}"

psql -v ON_ERROR_STOP=1 --username "${SUPERUSER}" --dbname "postgres" \
  -v "app_user=${APP_USER}" <<'SQL'
SELECT format('CREATE DATABASE %I OWNER %I', db, :'app_user')
FROM (VALUES
  ('blueprint_source_gen_tests')
) AS t(db)
WHERE NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = db);
\gexec
SQL
