#!/usr/bin/env bash
set -euo pipefail

# Full-stack Docker Compose end-to-end test.
#
# Starts an isolated Compose project (API, PostgreSQL, Redis, Adminer) on
# loopback ports, exercises the real HTTP API, inspects PostgreSQL/Redis and
# the container configuration, then tears the whole project down including its
# database volume. The host Docker daemon is not stopped.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
cd "$REPO_ROOT"

if ! command -v docker >/dev/null 2>&1; then
  echo "Docker is required for the Docker end-to-end test" >&2
  exit 1
fi
DOCKER_STARTED_BY_TEST=0
stop_docker_if_started() {
  if [ "$DOCKER_STARTED_BY_TEST" -eq 1 ] && [ -n "${E2E_DOCKER_STOP_CMD:-}" ]; then
    bash -c "$E2E_DOCKER_STOP_CMD" >/dev/null 2>&1 || true
  fi
}
trap stop_docker_if_started EXIT
if ! docker info >/dev/null 2>&1; then
  if [ -n "${E2E_DOCKER_START_CMD:-}" ]; then
    echo "▶ Starting Docker via E2E_DOCKER_START_CMD"
    bash -c "$E2E_DOCKER_START_CMD"
    DOCKER_STARTED_BY_TEST=1
  elif command -v systemctl >/dev/null 2>&1 \
      && command -v sudo >/dev/null 2>&1 \
      && sudo -n systemctl start docker >/dev/null 2>&1; then
    DOCKER_STARTED_BY_TEST=1
  fi
  for _ in $(seq 1 30); do
    docker info >/dev/null 2>&1 && break
    sleep 1
  done
  if ! docker info >/dev/null 2>&1; then
    echo "Docker daemon is not running; start it (or set E2E_DOCKER_START_CMD) and rerun this test" >&2
    exit 1
  fi
fi

PROJECT="shoppinglist-e2e-$$"
TMP_DIR="$(mktemp -d)"
COMPOSE=(docker compose -p "$PROJECT" -f docker-compose.yml)

# Pick four free loopback ports so this test can run beside the normal stack.
read -r API_PORT DB_PORT REDIS_PORT ADMINER_PORT <<< "$(python3 - <<'PY'
import socket
sockets = []
ports = []
try:
    for _ in range(4):
        sock = socket.socket()
        sock.bind(("127.0.0.1", 0))
        sockets.append(sock)
        ports.append(sock.getsockname()[1])
finally:
    for sock in sockets:
        sock.close()
print(*ports)
PY
)"

export DB_NAME=shoppinglist_e2e
export DB_USER=shoppinglist
export DB_PASSWORD=e2e-db-password
export JWT_SECRET=e2e-jwt-secret-0123456789abcdef0123456789abcdef
export USE_HTTPS_REDIRECT=False
export USE_FORWARDED_HEADERS=False
export API_BIND=127.0.0.1
export API_PORT DB_PORT REDIS_PORT ADMINER_PORT
export MAIL_HOST=127.0.0.1
export MAIL_PORT=2525
export MAIL_ADDRESS=noreply@example.test
export MAIL_PASSWORD=test-mail-password

cleanup() {
  rc=$?
  if [ "$rc" -ne 0 ]; then
    echo "" >&2
    echo "Docker E2E failed; recent Compose state:" >&2
    "${COMPOSE[@]}" ps >&2 || true
    "${COMPOSE[@]}" logs --tail=120 db redis shoppinglistserver adminer >&2 || true
  fi
  "${COMPOSE[@]}" down -v --remove-orphans >/dev/null 2>&1 || true
  stop_docker_if_started
  rm -rf "$TMP_DIR"
  exit "$rc"
}
trap cleanup EXIT

echo "▶ Docker E2E project: $PROJECT"
echo "  API:     http://127.0.0.1:${API_PORT}"
echo "  DB:      127.0.0.1:${DB_PORT}"
echo "  Redis:   127.0.0.1:${REDIS_PORT}"
echo "  Adminer: http://127.0.0.1:${ADMINER_PORT}"

echo "▶ Building and starting the complete stack..."
"${COMPOSE[@]}" up -d --build db redis adminer shoppinglistserver

echo "▶ Waiting for the API..."
ready=0
for _ in $(seq 1 120); do
  if curl -fsSI --max-time 2 "http://127.0.0.1:${API_PORT}/users/test" >/dev/null 2>&1; then
    ready=1
    break
  fi
  sleep 2
done
if [ "$ready" -ne 1 ]; then
  echo "API did not become ready" >&2
  exit 1
fi

echo "▶ Waiting for Adminer..."
adminer_ready=0
for _ in $(seq 1 60); do
  adminer_status="$(curl -sS -o /dev/null -w '%{http_code}' --max-time 2 "http://127.0.0.1:${ADMINER_PORT}/" || true)"
  if [ "$adminer_status" = "200" ] || [ "$adminer_status" = "302" ]; then
    adminer_ready=1
    break
  fi
  sleep 1
done
if [ "$adminer_ready" -ne 1 ]; then
  echo "Adminer did not become ready (last status ${adminer_status:-none})" >&2
  exit 1
fi

echo "▶ Checking container configuration and port isolation"
"${COMPOSE[@]}" exec -T shoppinglistserver test -f /app/appsettings.json
echo "  ✓ Published app contains appsettings.json"
"${COMPOSE[@]}" exec -T shoppinglistserver printenv AppSettings__UseDocker | grep -qx "True"
echo "  ✓ API receives UseDocker=True"
"${COMPOSE[@]}" exec -T shoppinglistserver printenv AppSettings__NoReplyEMailHost | grep -qx "127.0.0.1"
echo "  ✓ API receives the test SMTP host"
for service_port in "shoppinglistserver 5678" "db 5432" "redis 6379" "adminer 8080"; do
  set -- $service_port
  mapping="$("${COMPOSE[@]}" port "$1" "$2" | tail -n 1)"
  case "$mapping" in
    127.0.0.1:*) ;;
    *) echo "  ✗ FAILED: $1 port $2 is not loopback-bound: $mapping" >&2; exit 1 ;;
  esac
done
echo "  ✓ API, PostgreSQL, Redis, and Adminer are loopback-bound"

echo "▶ Running live API flow"
python3 "$SCRIPT_DIR/e2e-api-test.py" --base-url "http://127.0.0.1:${API_PORT}"

echo "▶ Checking PostgreSQL schema and persisted fixtures"
psql_value() {
  "${COMPOSE[@]}" exec -T db \
    psql -U "$DB_USER" -d "$DB_NAME" -v ON_ERROR_STOP=1 -tAc "$1" | tr -d '[:space:]'
}

migration_count="$(psql_value 'SELECT COUNT(*) FROM "__EFMigrationsHistory";')"
[ "$migration_count" -gt 0 ]
echo "  ✓ EF Core migrations were applied ($migration_count entries)"

user_count="$(psql_value 'SELECT COUNT(*) FROM "Users";')"
[ "$user_count" -ge 3 ]
echo "  ✓ Users were persisted ($user_count rows)"

list_count="$(psql_value 'SELECT COUNT(*) FROM "ShoppingLists";')"
[ "$list_count" -ge 1 ]
echo "  ✓ Shopping lists were persisted ($list_count rows)"

profile_count="$(psql_value 'SELECT COUNT(*) FROM "ProfilePictureData";')"
[ "$profile_count" -ge 1 ]
echo "  ✓ Profile pictures were persisted ($profile_count rows)"

profile_bytes="$(psql_value 'SELECT COUNT(*) FROM "ProfilePictureData" WHERE octet_length("Data") > 0;')"
[ "$profile_bytes" -ge 1 ]
echo "  ✓ Profile picture bytes are stored in the database"

data_type="$(psql_value "SELECT data_type FROM information_schema.columns WHERE table_name = 'ProfilePictureData' AND column_name = 'Data';")"
[ "$data_type" = "bytea" ]
echo "  ✓ ProfilePictureData.Data is PostgreSQL bytea"

echo "▶ Checking Redis"
"${COMPOSE[@]}" exec -T redis redis-cli ping | grep -qx PONG
echo "  ✓ Redis responds to PING"
redis_clients="$("${COMPOSE[@]}" exec -T redis redis-cli info clients | tr -d '\r' | awk -F: '/^connected_clients:/ {print $2}')"
[ "${redis_clients:-0}" -ge 2 ]
echo "  ✓ Redis has the API backplane connection ($redis_clients clients)"

echo "▶ Stopping the Docker stack"
"${COMPOSE[@]}" down -v --remove-orphans
if docker ps -a --filter "label=com.docker.compose.project=${PROJECT}" --format '{{.ID}}' | grep -q .; then
  echo "  ✗ FAILED: Compose project containers were left behind" >&2
  exit 1
fi
trap - EXIT
rm -rf "$TMP_DIR"
echo "  ✓ Docker E2E stack removed"
echo "✅ Docker E2E passed"
