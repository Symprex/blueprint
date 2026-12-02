#!/usr/bin/env bash
# Starts postgres tuned for disposable dev and test data, makes sure the app role and its databases exist, and runs
# postgres-init.sh, on every start. Copied from Signature365's dev/postgres-entrypoint-dev.sh, less the timescaledb
# preload its own image needs.
set -eu
set -o pipefail 2>/dev/null || true

POSTGRES_ARGS=(
    -c fsync=off
    -c full_page_writes=off
    -c synchronous_commit=off
    -c max_connections=200
    -c max_worker_processes=16
    -c listen_addresses='*'
)

export PGDATA="${PGDATA:-/var/lib/postgresql/data}"

POSTGRES_USER="${POSTGRES_USER:-}"
POSTGRES_PASSWORD="${POSTGRES_PASSWORD:-}"
POSTGRES_DB="${POSTGRES_DB:-}"

if [ -z "${POSTGRES_USER}" ]; then
    echo "POSTGRES_USER must be set"
    exit 1
fi

if [ -z "${POSTGRES_DB}" ]; then
    POSTGRES_DB="${POSTGRES_USER}"
fi

echo "Using PGDATA=${PGDATA}"

echo "Ensuring PGDATA exists"
mkdir -p "${PGDATA}"
chmod 700 "${PGDATA}" 2>/dev/null || true

if [ ! -s "${PGDATA}/PG_VERSION" ]; then
    echo "PGDATA is empty, running initdb"
    # Initialize cluster with UTF8 encoding and a UTF-8 locale so template databases are UTF8
    # Use C.UTF-8 which is commonly present in Debian-based images; fallback to en_US.UTF-8 if you prefer
    initdb -D "${PGDATA}" --encoding=UTF8 --locale=C.UTF-8 --auth-local=trust --auth-host=scram-sha-256

    if grep -q "^host\\s\+all\\s\+all\\s\+all\\s\+scram-sha-256\\s*$" "${PGDATA}/pg_hba.conf"; then
        true
    else
        echo "host all all all scram-sha-256" >> "${PGDATA}/pg_hba.conf"
    fi
fi

echo "Starting postgres"
postgres "${POSTGRES_ARGS[@]}" &
postgresPid=$!

terminate() {
    echo "Stopping postgres"
    kill -TERM "${postgresPid}" 2>/dev/null || true
    wait "${postgresPid}" 2>/dev/null || true
}
trap terminate TERM INT

echo "Waiting for postgres to become ready"
ready=0
for i in {1..60}; do
    if pg_isready -U postgres -d postgres >/dev/null 2>&1; then
        ready=1
        break
    fi

    if pg_isready -U "${POSTGRES_USER}" -d postgres >/dev/null 2>&1; then
        ready=1
        break
    fi

    sleep 1
done

if [ "${ready}" = "0" ]; then
    echo "Postgres did not become ready in time"
    exit 1
fi

ADMIN_USER="postgres"
if psql -v ON_ERROR_STOP=1 --username=postgres --dbname=postgres -c "SELECT 1" >/dev/null 2>&1; then
    ADMIN_USER="postgres"
else
    ADMIN_USER="${POSTGRES_USER}"
    if psql -v ON_ERROR_STOP=1 --username="${ADMIN_USER}" --dbname=postgres -c "SELECT 1" >/dev/null 2>&1; then
        true
    else
        echo "Could not connect as 'postgres' or '${POSTGRES_USER}'"
        exit 1
    fi
fi

echo "Using admin role: ${ADMIN_USER}"

# Ensure app role exists and has the expected password (idempotent)
psql -qAt -v ON_ERROR_STOP=1 --username="${ADMIN_USER}" --dbname=postgres \
  -v "app_user=${POSTGRES_USER}" <<'SQL'
SELECT format('CREATE ROLE %I LOGIN', :'app_user')
WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = :'app_user');
\gexec
SQL

if [ -n "${POSTGRES_PASSWORD}" ]; then
    psql -qAt -v ON_ERROR_STOP=1 --username="${ADMIN_USER}" --dbname=postgres \
      -v "app_user=${POSTGRES_USER}" \
      -v "app_pass=${POSTGRES_PASSWORD}" <<'SQL'
SELECT format('ALTER ROLE %I WITH PASSWORD %L', :'app_user', :'app_pass');
\gexec
SQL
fi

# Ensure the app role can CREATE DATABASE (idempotent)
psql -qAt -v ON_ERROR_STOP=1 --username="${ADMIN_USER}" --dbname=postgres \
  -v "app_user=${POSTGRES_USER}" <<'SQL'
SELECT format('ALTER ROLE %I WITH CREATEDB', :'app_user');
\gexec
SQL

# Ensure default DB exists (idempotent) - create with template0 and UTF8 to avoid template encoding mismatch
psql -qAt -v ON_ERROR_STOP=1 --username="${ADMIN_USER}" --dbname=postgres \
  -v "app_db=${POSTGRES_DB}" \
  -v "app_user=${POSTGRES_USER}" <<'SQL'
SELECT format('CREATE DATABASE %I OWNER %I', :'app_db', :'app_user')
WHERE NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = :'app_db');
\gexec
SQL

if [ -f /docker-scripts/postgres-init.sh ]; then
    echo "Running /docker-scripts/postgres-init.sh"
    POSTGRES_SUPERUSER="${ADMIN_USER}" POSTGRES_APP_USER="${POSTGRES_USER}" bash /docker-scripts/postgres-init.sh
else
    echo "No /docker-scripts/postgres-init.sh present, skipping"
fi

wait "${postgresPid}"
