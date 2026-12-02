#!/usr/bin/env bash
set -euo pipefail

# Build and push the ShoppingListServer API image for linux/amd64.
# Registry and tag come from .env.deploy or the environment; defaults match the
# main repository (ghcr.io/danielroth1/shoppinglist-api:latest).

PROJECT="shoppinglist-api"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

if [ -f "$REPO_ROOT/.env.deploy" ]; then
  # shellcheck disable=SC1091
  source "$REPO_ROOT/.env.deploy"
elif [ -f "$REPO_ROOT/../.env.deploy" ]; then
  # shellcheck disable=SC1091
  source "$REPO_ROOT/../.env.deploy"
fi

REGISTRY="${REGISTRY:-ghcr.io/${YOURUSER:-danielroth1}}"
IMAGE="${REGISTRY}/${PROJECT}"
TAG="${TAG:-latest}"

echo "▶ Building & pushing ${IMAGE}:${TAG}..."
docker buildx build \
  --platform linux/amd64 \
  --tag "${IMAGE}:${TAG}" \
  --push \
  "$REPO_ROOT"
echo "  ✓ Pushed"
