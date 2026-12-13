#!/usr/bin/env bash
set -euo pipefail

# Optional end-to-end smoke test for the canonical Compose stack.
# Starts an isolated project on a non-default host port, waits for the API,
# verifies the PostgreSQL migration and Redis, then tears the project down.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
cd "$REPO_ROOT"

PROJECT="shoppinglist-smoke-$$"
# Use alternate host ports so the test can run while the normal local stack is up.
API_PORT="${API_PORT:-15678}"
DB_PORT="${DB_PORT:-15432}"
REDIS_PORT="${REDIS_PORT:-16379}"
ADMINER_PORT="${ADMINER_PORT:-18080}"
COMPOSE=(docker compose -p "$PROJECT" -f docker-compose.yml)

export DB_NAME=shoppinglistserver
export DB_USER=shoppinglist
export DB_PASSWORD=smoke-test-password
export JWT_SECRET=smoke-test-secret-0123456789abcdef0123456789abcdef
export USE_HTTPS_REDIRECT=False
export API_BIND=127.0.0.1
export API_PORT DB_PORT REDIS_PORT ADMINER_PORT

cleanup() {
  "${COMPOSE[@]}" down -v --remove-orphans >/dev/null 2>&1 || true
}
trap cleanup EXIT

if ! command -v docker >/dev/null 2>&1; then
  echo "docker is required for the smoke test" >&2
  exit 1
fi

if ! docker info >/dev/null 2>&1; then
  echo "Docker daemon is not reachable" >&2
  exit 1
fi

echo "▶ Starting Compose project ${PROJECT} on 127.0.0.1:${API_PORT}..."
"${COMPOSE[@]}" up -d --build db redis shoppinglistserver

ready=0
for _ in $(seq 1 90); do
  if curl -fsSI --max-time 2 "http://127.0.0.1:${API_PORT}/users/test" >/dev/null 2>&1; then
    ready=1
    break
  fi
  sleep 2
done

if [ "$ready" -ne 1 ]; then
  echo "API did not become ready; recent logs follow:" >&2
  "${COMPOSE[@]}" ps >&2 || true
  "${COMPOSE[@]}" logs --tail=120 shoppinglistserver db redis >&2 || true
  exit 1
fi

echo "▶ API health endpoint responded"
curl -fsSI "http://127.0.0.1:${API_PORT}/users/test"

echo "▶ Checking PostgreSQL schema migration..."
"${COMPOSE[@]}" exec -T db \
  psql -U "$DB_USER" -d "$DB_NAME" -v ON_ERROR_STOP=1 \
  -c 'SELECT COUNT(*) AS profile_picture_rows FROM "ProfilePictureData";'

data_type="$("${COMPOSE[@]}" exec -T db \
  psql -U "$DB_USER" -d "$DB_NAME" -tAc \
  "SELECT data_type FROM information_schema.columns WHERE table_name = 'ProfilePictureData' AND column_name = 'Data';" \
  | tr -d '[:space:]')"
if [ "$data_type" != "bytea" ]; then
  echo "ProfilePictureData.Data is '$data_type', expected 'bytea'" >&2
  exit 1
fi
echo "  ✓ ProfilePictureData.Data is PostgreSQL bytea"

echo "▶ Checking Redis..."
"${COMPOSE[@]}" exec -T redis redis-cli ping | grep -qx PONG

echo "✅ Compose smoke test passed"
