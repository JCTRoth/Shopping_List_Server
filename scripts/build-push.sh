#!/usr/bin/env bash
set -euo pipefail

# Build and push the ShoppingListServer API image for linux/amd64.
# Registry and tag come from .env.deploy or the environment. There is no
# default registry user: set YOURUSER (or REGISTRY) explicitly.

PROJECT="shoppinglist-api"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

# Values passed explicitly through the environment (e.g. the VS Code tag
# prompt) must win over .env.deploy, so remember them across the sourcing.
INHERITED_TAG="${TAG:-}"
INHERITED_REGISTRY="${REGISTRY:-}"
INHERITED_YOURUSER="${YOURUSER:-}"

if [ -f "$REPO_ROOT/.env.deploy" ]; then
  # shellcheck disable=SC1091
  source "$REPO_ROOT/.env.deploy"
elif [ -f "$REPO_ROOT/../.env.deploy" ]; then
  # shellcheck disable=SC1091
  source "$REPO_ROOT/../.env.deploy"
fi

[ -n "$INHERITED_TAG" ] && TAG="$INHERITED_TAG"
[ -n "$INHERITED_REGISTRY" ] && REGISTRY="$INHERITED_REGISTRY"
[ -n "$INHERITED_YOURUSER" ] && YOURUSER="$INHERITED_YOURUSER"

if [ -z "${REGISTRY:-}" ]; then
  : "${YOURUSER:?Set YOURUSER (or REGISTRY) in .env.deploy or the environment — see .env.deploy.example}"
  REGISTRY="ghcr.io/${YOURUSER}"
fi
IMAGE="${REGISTRY}/${PROJECT}"
TAG="${TAG:-latest}"

echo "▶ Building & pushing ${IMAGE}:${TAG}..."
docker buildx build \
  --platform linux/amd64 \
  --tag "${IMAGE}:${TAG}" \
  --push \
  "$REPO_ROOT"
echo "  ✓ Pushed"
