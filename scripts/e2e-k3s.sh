#!/usr/bin/env bash
set -euo pipefail

# Full-stack k3s end-to-end test.
#
# Creates an isolated namespace, starts the complete API stack (API, PostgreSQL,
# Redis, Service, HPA, PDB, NetworkPolicy, Traefik Middleware), exercises the
# live API through a port-forward, inspects PostgreSQL/Redis and cluster objects,
# and deletes the namespace afterwards. The shared k3s cluster daemon is not
# started or stopped.
#
# By default it builds and pushes the current source as
# <REGISTRY>/shoppinglist-api:e2e (or E2E_K3S_TAG), using the same
# YOURUSER/GHCR_TOKEN credentials as scripts/deploy.sh. Set E2E_K3S_IMAGE to
# use an already-pushed image instead. It copies the production ghcr-secret for
# pulling; if that namespace does not exist it creates one from the supplied
# credentials.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
cd "$REPO_ROOT"

KUBECONFIG="${KUBECONFIG:-$HOME/.kube/k3s-erp.yaml}"
export KUBECONFIG

if ! command -v kubectl >/dev/null 2>&1; then
  echo "kubectl is required for the k3s end-to-end test" >&2
  exit 1
fi
if ! command -v jq >/dev/null 2>&1; then
  echo "jq is required for the k3s end-to-end test" >&2
  exit 1
fi
K3S_STARTED_BY_TEST=0
stop_k3s_if_started() {
  if [ "$K3S_STARTED_BY_TEST" -eq 1 ] && [ -n "${E2E_K3S_STOP_CMD:-}" ]; then
    bash -c "$E2E_K3S_STOP_CMD" >/dev/null 2>&1 || true
  fi
}
trap stop_k3s_if_started EXIT
if ! kubectl cluster-info >/dev/null 2>&1; then
  if [ -n "${E2E_K3S_START_CMD:-}" ]; then
    echo "▶ Starting k3s via E2E_K3S_START_CMD"
    bash -c "$E2E_K3S_START_CMD"
    K3S_STARTED_BY_TEST=1
  fi
  if ! kubectl cluster-info >/dev/null 2>&1; then
    echo "k3s is not reachable with KUBECONFIG=$KUBECONFIG" >&2
    echo "Start the cluster, set E2E_K3S_START_CMD for a dedicated test host, or point KUBECONFIG at a running k3s cluster." >&2
    exit 1
  fi
fi

NS="shoppinglist-e2e-$(date +%s)-$$"
TMP_DIR="$(mktemp -d)"
PROBE_NS=""
PORT_FORWARD_PID=""
IMAGE="${E2E_K3S_IMAGE:-}"

# Load deploy credentials for the optional image build, while letting explicit
# environment values win over .env.deploy (same contract as deploy.sh).
INHERITED_YOURUSER="${YOURUSER:-}"
INHERITED_GHCR_TOKEN="${GHCR_TOKEN:-}"
INHERITED_REGISTRY="${REGISTRY:-}"
if [ -f "$REPO_ROOT/.env.deploy" ]; then
  # shellcheck disable=SC1091
  source "$REPO_ROOT/.env.deploy"
elif [ -f "$REPO_ROOT/../.env.deploy" ]; then
  # shellcheck disable=SC1091
  source "$REPO_ROOT/../.env.deploy"
fi
[ -n "$INHERITED_YOURUSER" ] && YOURUSER="$INHERITED_YOURUSER"
[ -n "$INHERITED_GHCR_TOKEN" ] && GHCR_TOKEN="$INHERITED_GHCR_TOKEN"
[ -n "$INHERITED_REGISTRY" ] && REGISTRY="$INHERITED_REGISTRY"

cleanup() {
  rc=$?
  if [ "$rc" -ne 0 ]; then
    echo "" >&2
    echo "k3s E2E failed; recent cluster state:" >&2
    kubectl get pods,svc,hpa,pdb,networkpolicy,middleware -n "$NS" -o wide >&2 || true
    kubectl get events -n "$NS" --sort-by=.lastTimestamp 2>/dev/null | tail -n 40 >&2 || true
    kubectl logs -n "$NS" deploy/shoppinglist-api --tail=120 >&2 || true
    kubectl logs -n "$NS" deploy/shoppinglist-api-postgres --tail=40 >&2 || true
    kubectl logs -n "$NS" deploy/shoppinglist-api-redis --tail=40 >&2 || true
  fi
  if [ -n "$PORT_FORWARD_PID" ]; then
    kill "$PORT_FORWARD_PID" >/dev/null 2>&1 || true
    wait "$PORT_FORWARD_PID" >/dev/null 2>&1 || true
  fi
  kubectl delete namespace "$NS" --ignore-not-found --wait=true --timeout=180s >/dev/null 2>&1 || true
  if [ -n "$PROBE_NS" ]; then
    kubectl delete namespace "$PROBE_NS" --ignore-not-found --wait=true --timeout=120s >/dev/null 2>&1 || true
  fi
  stop_k3s_if_started
  rm -rf "$TMP_DIR"
  exit "$rc"
}
trap cleanup EXIT

if [ -z "$IMAGE" ]; then
  if [ -z "${GHCR_TOKEN:-}" ] || [ -z "${YOURUSER:-}" ]; then
    echo "No image to test. Set E2E_K3S_IMAGE, or provide YOURUSER and GHCR_TOKEN" >&2
    echo "(for example in .env.deploy) so the current source can be built and pushed." >&2
    exit 1
  fi
  if ! docker info >/dev/null 2>&1; then
    echo "Docker is required to build the k3s test image; start Docker and rerun" >&2
    exit 1
  fi
  REGISTRY="${REGISTRY:-ghcr.io/${YOURUSER}}"
  TAG="${E2E_K3S_TAG:-e2e}"
  export DOCKER_CONFIG="$TMP_DIR/docker-config"
  mkdir -p "$DOCKER_CONFIG"
  echo "▶ Building and pushing ${REGISTRY}/shoppinglist-api:${TAG}"
  printf '%s' "$GHCR_TOKEN" \
    | docker login "${REGISTRY%%/*}" -u "$YOURUSER" --password-stdin >/dev/null
  REGISTRY="$REGISTRY" TAG="$TAG" YOURUSER="$YOURUSER" \
    bash "$SCRIPT_DIR/build-push.sh" >/dev/null
  IMAGE="${REGISTRY}/shoppinglist-api:${TAG}"
fi
if [ -z "$IMAGE" ]; then
  echo "No image to test: set E2E_K3S_IMAGE or provide build credentials" >&2
  exit 1
fi

echo "▶ k3s E2E namespace: $NS"
echo "  Image:  $IMAGE"
echo "  Kube:   $KUBECONFIG"

echo "▶ Checking the canonical manifests (including Ingress/TLS) with a server dry run"
kubectl apply --dry-run=server -f "$REPO_ROOT/k8s/" >/dev/null

echo "▶ Creating the isolated namespace and secrets"
kubectl create namespace "$NS" >/dev/null
if kubectl get secret ghcr-secret -n shoppinglist-api >/dev/null 2>&1; then
  # The image may be private. Copy the existing pull secret without printing it.
  kubectl get secret ghcr-secret -n shoppinglist-api -o json \
    | jq --arg ns "$NS" '
        .metadata.namespace = $ns
        | .metadata.name = "ghcr-secret"
        | del(.metadata.resourceVersion, .metadata.uid, .metadata.creationTimestamp,
              .metadata.managedFields, .metadata.ownerReferences)
        | del(.metadata.annotations["kubectl.kubernetes.io/last-applied-configuration"])
      ' \
    | kubectl apply -f - >/dev/null
else
  : "${GHCR_TOKEN:?No ghcr-secret to copy and GHCR_TOKEN is not set}"
  : "${YOURUSER:?No ghcr-secret to copy and YOURUSER is not set}"
  registry_host="${REGISTRY:-${IMAGE%%/*}}"
  registry_host="${registry_host%%/*}"
  kubectl create secret docker-registry ghcr-secret -n "$NS" \
    --docker-server="$registry_host" \
    --docker-username="$YOURUSER" \
    --docker-password="$GHCR_TOKEN" >/dev/null
fi
JWT_SECRET="$(openssl rand -base64 48 | tr -d '\n')"
DB_PASSWORD="$(openssl rand -hex 24)"
kubectl create secret generic shoppinglist-api-secrets -n "$NS" \
  --from-literal=AppSettings__Secret="$JWT_SECRET" \
  --from-literal=AppSettings__DbPassword="$DB_PASSWORD" \
  --from-literal=AppSettings__NoReplyEMailPassword="" >/dev/null

echo "▶ Rendering manifests for the isolated namespace"
# Ingress is deliberately not applied live: it would ask cert-manager for a
# certificate for a test host. The full manifests, including Ingress and TLS,
# were validated by the server dry run above.
for src in "$REPO_ROOT"/k8s/*.yaml; do
  base="$(basename "$src")"
  case "$base" in
    namespace.yaml|ingress.yaml) continue ;;
  esac
  sed "s/namespace: shoppinglist-api/namespace: $NS/g" "$src" > "$TMP_DIR/$base"
done
sed "s|example.invalid/shoppinglist-api:latest|$IMAGE|" \
  "$TMP_DIR/deployment.yaml" > "$TMP_DIR/deployment.yaml.tmp"
mv "$TMP_DIR/deployment.yaml.tmp" "$TMP_DIR/deployment.yaml"
if grep -Fq "example.invalid/shoppinglist-api:latest" "$TMP_DIR/deployment.yaml"; then
  echo "Failed to render the test image into the Deployment" >&2
  exit 1
fi
# The test host has no SMTP server; fail mail delivery immediately instead of
# leaving registration requests waiting for an external SMTP connection.
sed \
  -e 's|AppSettings__NoReplyEMailHost: "smtp.1und1.de"|AppSettings__NoReplyEMailHost: "127.0.0.1"|' \
  -e 's|AppSettings__NoReplyEMailPort: "587"|AppSettings__NoReplyEMailPort: "2525"|' \
  -e 's|AppSettings__NoReplyEMailAddress: "noreply@shopping-now.net"|AppSettings__NoReplyEMailAddress: "noreply@example.test"|' \
  "$TMP_DIR/configmap.yaml" > "$TMP_DIR/configmap.yaml.tmp"
mv "$TMP_DIR/configmap.yaml.tmp" "$TMP_DIR/configmap.yaml"

echo "▶ Applying the stack"
kubectl apply -f "$TMP_DIR" >/dev/null

echo "▶ Waiting for PostgreSQL, Redis, and the API"
kubectl rollout status deployment/shoppinglist-api-postgres -n "$NS" --timeout=300s
kubectl rollout status deployment/shoppinglist-api-redis -n "$NS" --timeout=300s
kubectl rollout status deployment/shoppinglist-api -n "$NS" --timeout=300s

echo "▶ Checking cluster objects and configuration"
kubectl get deployment shoppinglist-api shoppinglist-api-postgres shoppinglist-api-redis -n "$NS" >/dev/null
kubectl get service shoppinglist-api-service shoppinglist-api-postgres redis -n "$NS" >/dev/null
kubectl get hpa shoppinglist-api -n "$NS" >/dev/null
kubectl get pdb shoppinglist-api -n "$NS" >/dev/null
kubectl get networkpolicy shoppinglist-api-network -n "$NS" >/dev/null
kubectl get middleware redirect-https -n "$NS" >/dev/null
echo "  ✓ Deployments, Services, HPA, PDB, NetworkPolicy, and Middleware exist"
kubectl exec -n "$NS" deploy/shoppinglist-api -c app -- printenv AppSettings__UseDocker | grep -qx "True"
kubectl exec -n "$NS" deploy/shoppinglist-api -c app -- printenv ConnectionStrings__Redis | grep -q "redis:6379"
echo "  ✓ API receives the expected runtime configuration"
endpoints="$(kubectl get endpoints shoppinglist-api-service -n "$NS" -o jsonpath='{.subsets[*].addresses[*].ip}')"
[ -n "$endpoints" ]
echo "  ✓ API Service has ready endpoints"

echo "▶ Opening a port-forward to the API Service"
PF_PORT="$(python3 - <<'PY'
import socket
sock = socket.socket()
sock.bind(("127.0.0.1", 0))
print(sock.getsockname()[1])
sock.close()
PY
)"
kubectl port-forward -n "$NS" service/shoppinglist-api-service "$PF_PORT:80" \
  >"$TMP_DIR/port-forward.log" 2>&1 &
PORT_FORWARD_PID=$!
ready=0
for _ in $(seq 1 60); do
  if curl -fsSI --max-time 2 "http://127.0.0.1:${PF_PORT}/users/test" >/dev/null 2>&1; then
    ready=1
    break
  fi
  sleep 1
done
if [ "$ready" -ne 1 ]; then
  cat "$TMP_DIR/port-forward.log" >&2 || true
  echo "API port-forward did not become ready" >&2
  exit 1
fi

echo "▶ Running live API flow"
python3 "$SCRIPT_DIR/e2e-api-test.py" --base-url "http://127.0.0.1:${PF_PORT}"

echo "▶ Checking PostgreSQL schema and persisted fixtures"
psql_value() {
  kubectl exec -n "$NS" deploy/shoppinglist-api-postgres -- \
    psql -U shoppinglist -d shoppinglistserver -v ON_ERROR_STOP=1 -tAc "$1" | tr -d '[:space:]'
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
data_type="$(psql_value "SELECT data_type FROM information_schema.columns WHERE table_name = 'ProfilePictureData' AND column_name = 'Data';")"
[ "$data_type" = "bytea" ]
echo "  ✓ ProfilePictureData.Data is PostgreSQL bytea"

echo "▶ Checking Redis"
kubectl exec -n "$NS" deploy/shoppinglist-api-redis -- redis-cli ping | grep -qx PONG
echo "  ✓ Redis responds to PING"
redis_clients="$(kubectl exec -n "$NS" deploy/shoppinglist-api-redis -- redis-cli info clients | tr -d '\r' | awk -F: '/^connected_clients:/ {print $2}')"
[ "${redis_clients:-0}" -ge 2 ]
echo "  ✓ Redis has the API backplane connection ($redis_clients clients)"

echo "▶ Checking NetworkPolicy blocks cross-namespace access"
PROBE_NS="${NS}-probe"
kubectl create namespace "$PROBE_NS" >/dev/null
kubectl run e2e-probe -n "$PROBE_NS" --image=busybox:1.36 --restart=Never \
  --command -- sleep 120 >/dev/null
kubectl wait --for=condition=Ready pod/e2e-probe -n "$PROBE_NS" --timeout=120s >/dev/null
kubectl exec -n "$PROBE_NS" e2e-probe -- nslookup "shoppinglist-api-service.$NS.svc.cluster.local" >/dev/null
set +e
kubectl exec -n "$PROBE_NS" e2e-probe -- wget -q -T 3 -O - \
  "http://shoppinglist-api-service.$NS.svc.cluster.local/users/test" >/dev/null 2>&1
probe_rc=$?
set -e
if [ "$probe_rc" -eq 0 ]; then
  echo "  ✗ FAILED: cross-namespace request reached the API despite NetworkPolicy" >&2
  exit 1
fi
echo "  ✓ Cross-namespace API access is blocked while DNS resolves"

echo "▶ Deleting the k3s test namespaces"
kill "$PORT_FORWARD_PID" >/dev/null 2>&1 || true
wait "$PORT_FORWARD_PID" >/dev/null 2>&1 || true
PORT_FORWARD_PID=""
kubectl delete namespace "$NS" "$PROBE_NS" --wait=true --timeout=180s >/dev/null
if kubectl get namespace "$NS" >/dev/null 2>&1 || kubectl get namespace "$PROBE_NS" >/dev/null 2>&1; then
  echo "  ✗ FAILED: test namespaces were not removed" >&2
  exit 1
fi
PROBE_NS=""
trap - EXIT
rm -rf "$TMP_DIR"
echo "  ✓ k3s E2E namespaces removed"
echo "✅ k3s E2E passed"
