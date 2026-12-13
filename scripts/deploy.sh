#!/usr/bin/env bash
set -euo pipefail

# ── Configuration ─────────────────────────────────────────────────────────
PROJECT="shoppinglist-api"
SUBDOMAIN="api"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

# ── Load shared config ────────────────────────────────────────────────────
# Values passed explicitly through the environment (e.g. the VS Code tag
# prompt) must win over .env.deploy, so remember them across the sourcing.
INHERITED_TAG="${TAG:-}"
INHERITED_REGISTRY="${REGISTRY:-}"
INHERITED_YOURUSER="${YOURUSER:-}"
INHERITED_GHCR_TOKEN="${GHCR_TOKEN:-}"
INHERITED_JWT_SECRET="${JWT_SECRET:-}"
INHERITED_DB_PASSWORD="${DB_PASSWORD:-}"
INHERITED_MAIL_PASSWORD="${MAIL_PASSWORD:-}"
INHERITED_KUBECONFIG="${KUBECONFIG:-}"

if [ -f "$REPO_ROOT/.env.deploy" ]; then
  # shellcheck disable=SC1091
  source "$REPO_ROOT/.env.deploy"
elif [ -f "$REPO_ROOT/../.env.deploy" ]; then
  # shellcheck disable=SC1091
  source "$REPO_ROOT/../.env.deploy"
else
  echo "WARNING: .env.deploy not found — copy .env.deploy.example and set YOURUSER and GHCR_TOKEN"
fi

[ -n "$INHERITED_TAG" ] && TAG="$INHERITED_TAG"
[ -n "$INHERITED_REGISTRY" ] && REGISTRY="$INHERITED_REGISTRY"
[ -n "$INHERITED_YOURUSER" ] && YOURUSER="$INHERITED_YOURUSER"
[ -n "$INHERITED_GHCR_TOKEN" ] && GHCR_TOKEN="$INHERITED_GHCR_TOKEN"
[ -n "$INHERITED_JWT_SECRET" ] && JWT_SECRET="$INHERITED_JWT_SECRET"
[ -n "$INHERITED_DB_PASSWORD" ] && DB_PASSWORD="$INHERITED_DB_PASSWORD"
[ -n "$INHERITED_MAIL_PASSWORD" ] && MAIL_PASSWORD="$INHERITED_MAIL_PASSWORD"
[ -n "$INHERITED_KUBECONFIG" ] && KUBECONFIG="$INHERITED_KUBECONFIG"

: "${YOURUSER:?Set YOURUSER in .env.deploy (see .env.deploy.example)}"
: "${GHCR_TOKEN:?Set GHCR_TOKEN in .env.deploy (see .env.deploy.example)}"
if [ "$GHCR_TOKEN" = "ghp_yourTokenHere" ]; then
  echo "ERROR: GHCR_TOKEN is still the example placeholder; set a real token in .env.deploy or the environment." >&2
  exit 1
fi

REGISTRY="${REGISTRY:-ghcr.io/${YOURUSER}}"
IMAGE="${REGISTRY}/${PROJECT}"
TAG="${TAG:-latest}"
REGISTRY_HOST="${REGISTRY%%/*}"

# build-push.sh runs as a child process and must use the same registry/tag that
# this script later renders into the Deployment manifest.
export REGISTRY TAG YOURUSER

KUBECONFIG="${KUBECONFIG:-$HOME/.kube/k3s-erp.yaml}"
export KUBECONFIG

echo "════════════════════════════════════════════════════════════"
echo " $PROJECT Deploy → k3s"
echo " Registry:   $REGISTRY"
echo " Tag:        $TAG"
echo " Namespace:  $PROJECT"
echo " Subdomain:  https://${SUBDOMAIN}.shopping-now.net"
echo "════════════════════════════════════════════════════════════"

# ── Verify cluster connectivity ───────────────────────────────────────────
echo ""
echo "▶ Verifying cluster connection..."
kubectl cluster-info

# ── Build & push ──────────────────────────────────────────────────────────
echo ""
bash "$SCRIPT_DIR/build-push.sh"

# ── Create namespace & pull secret ────────────────────────────────────────
echo ""
echo "▶ Ensuring namespace '$PROJECT'..."
kubectl create namespace "$PROJECT" --dry-run=client -o yaml | kubectl apply -f -

echo "▶ Creating/updating GHCR pull secret..."
kubectl create secret docker-registry ghcr-secret \
  --docker-server="$REGISTRY_HOST" \
  --docker-username="${YOURUSER}" \
  --docker-password="${GHCR_TOKEN}" \
  --namespace="$PROJECT" \
  --dry-run=client -o yaml | kubectl apply -f -
echo "  ✓ Pull secret ready"

# ── Application secrets ───────────────────────────────────────────────────
# Values are taken from .env.deploy (JWT_SECRET, DB_PASSWORD, MAIL_PASSWORD).
# Anything not provided is reused from the existing Secret in the cluster, and
# on the very first deploy the JWT signing key and DB password are generated.
read_secret() {
  kubectl get secret shoppinglist-api-secrets -n "$PROJECT" \
    -o go-template="{{ index .data \"$1\" }}" 2>/dev/null | openssl base64 -d -A 2>/dev/null || true
}

EXISTING_JWT_SECRET="$(read_secret AppSettings__Secret)"
if [ -n "$JWT_SECRET" ] && [ -n "$EXISTING_JWT_SECRET" ] && [ "$JWT_SECRET" != "$EXISTING_JWT_SECRET" ]; then
  echo "WARNING: JWT_SECRET in .env.deploy differs from the existing cluster secret. The API will be restarted to apply it; all previously issued JWT tokens will become invalid."
fi
JWT_SECRET="${JWT_SECRET:-$EXISTING_JWT_SECRET}"
if [ -z "$JWT_SECRET" ]; then
  JWT_SECRET="$(openssl rand -base64 48 | tr -d '\n')"
  echo "▶ Generated a new JWT signing key"
else
  echo "▶ Reusing existing JWT signing key"
fi

EXISTING_DB_PASSWORD="$(read_secret AppSettings__DbPassword)"
if [ -n "$DB_PASSWORD" ] && [ -n "$EXISTING_DB_PASSWORD" ] && [ "$DB_PASSWORD" != "$EXISTING_DB_PASSWORD" ]; then
  echo "WARNING: DB_PASSWORD in .env.deploy differs from the existing cluster secret. PostgreSQL ignores POSTGRES_PASSWORD on an already-initialized data directory, so the database keeps the old password and the API will fail to authenticate. Rotate it inside PostgreSQL (ALTER USER) or reset the PVC instead."
fi
DB_PASSWORD="${DB_PASSWORD:-$EXISTING_DB_PASSWORD}"
if [ -z "$DB_PASSWORD" ]; then
  DB_PASSWORD="$(openssl rand -hex 24)"
  echo "▶ Generated a new database password"
fi

MAIL_PASSWORD="${MAIL_PASSWORD:-$(read_secret AppSettings__NoReplyEMailPassword)}"

# A Deployment only rolls when its pod template changes. ConfigMap/Secret
# content does not affect the template, so record a checksum of the effective
# configuration and restart when it differs from the previous deploy.
CONFIG_CHECKSUM="$(
  {
    cat "$REPO_ROOT/k8s/configmap.yaml"
    printf '%s\n' "$JWT_SECRET" "$DB_PASSWORD" "$MAIL_PASSWORD"
  } | openssl dgst -sha256 | awk '{print $NF}'
)"
PREVIOUS_CONFIG_CHECKSUM="$(
  kubectl get deployment "$PROJECT" -n "$PROJECT" \
    -o go-template='{{ index .metadata.annotations "shoppinglist.io/config-checksum" }}' \
    2>/dev/null || true
)"
if [ "$PREVIOUS_CONFIG_CHECKSUM" = "<no value>" ]; then
  PREVIOUS_CONFIG_CHECKSUM=""
fi

echo "▶ Creating/updating application secret..."
kubectl create secret generic shoppinglist-api-secrets \
  --namespace="$PROJECT" \
  --from-literal=AppSettings__Secret="$JWT_SECRET" \
  --from-literal=AppSettings__DbPassword="$DB_PASSWORD" \
  --from-literal=AppSettings__NoReplyEMailPassword="$MAIL_PASSWORD" \
  --dry-run=client -o yaml | kubectl apply -f -
echo "  ✓ Application secret ready"

# ── Apply Kubernetes manifests ────────────────────────────────────────────
echo ""
echo "▶ Applying manifests..."
# Render the image into a temporary copy before applying. Applying the raw
# manifest first would briefly roll out the non-pullable placeholder image.
RENDERED="$(mktemp -d)"
trap 'rm -rf "$RENDERED"' EXIT
cp "$REPO_ROOT"/k8s/*.yaml "$RENDERED"/
sed "s|example.invalid/shoppinglist-api:latest|${IMAGE}:${TAG}|" \
  "$RENDERED/deployment.yaml" > "$RENDERED/deployment.yaml.tmp"
mv "$RENDERED/deployment.yaml.tmp" "$RENDERED/deployment.yaml"
if ! grep -Fq "image: ${IMAGE}:${TAG}" "$RENDERED/deployment.yaml"; then
  echo "ERROR: failed to render image ${IMAGE}:${TAG} into k8s/deployment.yaml" >&2
  exit 1
fi
kubectl apply -f "$RENDERED"

# ── Wait for PostgreSQL and Redis ──────────────────────────────────
echo ""
echo "▶ Waiting for PostgreSQL..."
kubectl rollout status deployment/shoppinglist-api-postgres -n "$PROJECT" --timeout=300s

echo ""
echo "▶ Waiting for Redis..."
kubectl rollout status deployment/shoppinglist-api-redis -n "$PROJECT" --timeout=300s

# "latest" is mutable, so an unchanged image string does not pull the new
# image. ConfigMap/Secret changes also leave the pod template unchanged.
if [ "$TAG" = "latest" ] || [ "$CONFIG_CHECKSUM" != "$PREVIOUS_CONFIG_CHECKSUM" ]; then
  echo ""
  echo "▶ Restarting API to apply image/config changes..."
  kubectl rollout restart deployment/"$PROJECT" -n "$PROJECT"
fi
kubectl annotate deployment/"$PROJECT" -n "$PROJECT" \
  shoppinglist.io/config-checksum="$CONFIG_CHECKSUM" --overwrite >/dev/null

echo "▶ Waiting for deployment..."
kubectl rollout status deployment/"$PROJECT" -n "$PROJECT" --timeout=300s

# Existing profile pictures are intentionally not migrated. Remove the retired
# MinIO resources only after the PostgreSQL-backed API has rolled out.
echo "▶ Removing retired MinIO resources..."
kubectl delete \
  deployment/shoppinglist-minio \
  service/minio \
  pvc/shoppinglist-minio-data \
  ingress/shoppinglist-minio-ingress \
  secret/shoppinglist-minio-secrets \
  -n "$PROJECT" \
  --ignore-not-found

# ── Show status ───────────────────────────────────────────────────────────
echo ""
echo "▶ Pod status:"
kubectl get pods -n "$PROJECT" -o wide

echo ""
echo "▶ Ingress:"
kubectl get ingress -n "$PROJECT"

echo ""
echo "▶ Services:"
kubectl get services -n "$PROJECT"

echo ""
echo "▶ Certificate:"
kubectl get certificate -n "$PROJECT" || true

echo ""
echo "════════════════════════════════════════════════════════════"
echo " ✅  Deployment complete!"
echo ""
echo "  URL: https://${SUBDOMAIN}.shopping-now.net"
echo "  (TLS certificate may take 2-5 minutes on first deploy)"
echo ""
echo "  Check cert: KUBECONFIG=~/.kube/k3s-erp.yaml kubectl get certificate -n $PROJECT"
echo "  Logs:       KUBECONFIG=~/.kube/k3s-erp.yaml kubectl logs -n $PROJECT -f deploy/$PROJECT"
echo "════════════════════════════════════════════════════════════"
