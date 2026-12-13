#!/usr/bin/env bash
set -euo pipefail

# Fast validation gate: build, integration tests, Compose config, Kubernetes
# manifest references, shell syntax, and secret/stale-dependency hygiene.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
cd "$REPO_ROOT"

echo "== .NET restore, build, and tests =="
dotnet restore WebApi.sln
dotnet build WebApi.sln -c Release --no-restore
dotnet test WebApi.sln -c Release --no-build --logger "console;verbosity=minimal"

echo
echo "== Publish output =="
PUBLISH_DIR="$(mktemp -d)"
trap 'rm -rf "$PUBLISH_DIR"' EXIT
dotnet publish WebApi.csproj -c Release --no-build --no-restore -o "$PUBLISH_DIR" >/dev/null
for publish_file in appsettings.json; do
  if [ ! -f "$PUBLISH_DIR/$publish_file" ]; then
    echo "  ERROR: publish output is missing $publish_file" >&2
    exit 1
  fi
done
echo "  ✓ Published app contains appsettings.json"

echo
echo "== Docker Compose configuration =="
if command -v docker >/dev/null 2>&1; then
  export DB_NAME="${DB_NAME:-shoppinglistserver}"
  export DB_USER="${DB_USER:-shoppinglist}"
  export DB_PASSWORD="${DB_PASSWORD:-test-only-password}"
  export JWT_SECRET="${JWT_SECRET:-test-only-secret-0123456789abcdef0123456789abcdef}"
  export USE_HTTPS_REDIRECT="${USE_HTTPS_REDIRECT:-False}"
  docker compose -f docker-compose.yml config --quiet
  docker compose -f docker-compose.yml -f docker-compose.debug.yml config --quiet
  echo "  ✓ Base and debug Compose files are valid"
else
  echo "  ! docker not found; skipping Compose validation"
fi

echo
echo "== Application settings JSON =="
if ! command -v python3 >/dev/null 2>&1; then
  echo "  ERROR: python3 is required for JSON/YAML validation" >&2
  exit 1
fi
if ! python3 -c 'import yaml' >/dev/null 2>&1; then
  echo "  ERROR: PyYAML is required for Kubernetes manifest validation" >&2
  exit 1
fi
python3 - <<'PY'
import json
from pathlib import Path

for name in ("appsettings.json", "appsettings.Development.json"):
    json.loads(Path(name).read_text(encoding="utf-8-sig"))
    print(f"  ✓ {name} is valid JSON")
PY

echo
echo "== Kubernetes manifests =="
python3 - <<'PY'
import re
import sys
from pathlib import Path

import yaml

DOCS = []
for path in sorted(Path("k8s").glob("*.yaml")):
    for doc in yaml.safe_load_all(path.read_text(encoding="utf-8")):
        if isinstance(doc, dict):
            DOCS.append((path, doc))

errors = []

def fail(message):
    errors.append(message)

def meta(doc):
    return doc.get("metadata") or {}

def name(doc):
    return meta(doc).get("name")

by_kind = {}
for path, doc in DOCS:
    by_kind.setdefault(doc.get("kind"), []).append((path, doc))

services = {name(doc): doc for _, doc in by_kind.get("Service", [])}
deployments = {name(doc): doc for _, doc in by_kind.get("Deployment", [])}
configmaps = {name(doc): doc for _, doc in by_kind.get("ConfigMap", [])}
ingresses = {name(doc): doc for _, doc in by_kind.get("Ingress", [])}
hpas = {name(doc): doc for _, doc in by_kind.get("HorizontalPodAutoscaler", [])}
pdbs = {name(doc): doc for _, doc in by_kind.get("PodDisruptionBudget", [])}

if not any(doc.get("kind") == "Namespace" and name(doc) == "shoppinglist-api" for _, doc in DOCS):
    fail("k8s/namespace.yaml does not define the shoppinglist-api Namespace")

for path, doc in DOCS:
    kind = doc.get("kind")
    if kind != "Namespace" and meta(doc).get("namespace") != "shoppinglist-api":
        fail(f"{path}: {kind} {name(doc)} must use namespace shoppinglist-api")

# ConfigMap -> Service names.
configmap = configmaps.get("shoppinglist-api-config")
if not configmap:
    fail("missing ConfigMap shoppinglist-api-config")
else:
    data = configmap.get("data") or {}
    db_host = re.search(r"Host=([^;]+);", data.get("AppSettings__DbServerAddressDocker", ""))
    if not db_host:
        fail("ConfigMap is missing a host in AppSettings__DbServerAddressDocker")
    elif db_host.group(1) not in services:
        fail(f"ConfigMap database host {db_host.group(1)!r} has no matching Service")

    redis_host = (data.get("ConnectionStrings__Redis") or "").split(",")[0].split(":")[0]
    if not redis_host:
        fail("ConfigMap is missing ConnectionStrings__Redis")
    elif redis_host not in services:
        fail(f"ConfigMap Redis host {redis_host!r} has no matching Service")

# Deployment -> ConfigMap/Secret/service references.
for deployment_name, deployment in deployments.items():
    spec = deployment.get("spec", {}).get("template", {}).get("spec", {})
    pod_labels = deployment.get("spec", {}).get("template", {}).get("metadata", {}).get("labels", {})

    for container in spec.get("containers", []):
        for source in container.get("envFrom", []):
            ref = (source.get("configMapRef") or {}).get("name")
            if ref and ref not in configmaps:
                fail(f"Deployment {deployment_name} references missing ConfigMap {ref}")

        for env in container.get("env", []):
            secret_ref = (env.get("valueFrom") or {}).get("secretKeyRef") or {}
            if secret_ref.get("name") and secret_ref["name"] != "shoppinglist-api-secrets":
                fail(
                    f"Deployment {deployment_name} references unexpected Secret "
                    f"{secret_ref['name']!r}; scripts/deploy.sh manages shoppinglist-api-secrets"
                )

    for container in spec.get("initContainers", []):
        command = " ".join(container.get("command", []))
        for host, port in re.findall(r"nc -z (\S+) (\d+)", command):
            service = services.get(host)
            if not service:
                fail(f"initContainer {container.get('name')} waits for missing Service {host}")
                continue
            ports = {entry.get("port") for entry in service.get("spec", {}).get("ports", [])}
            if int(port) not in ports:
                fail(f"initContainer {container.get('name')} waits for {host}:{port}, which the Service does not expose")

    for service_name, service in services.items():
        selector = service.get("spec", {}).get("selector") or {}
        if selector and all(pod_labels.get(key) == value for key, value in selector.items()):
            break
    else:
        fail(f"Deployment {deployment_name} pod labels match no Service selector")

# Ingress -> Service and HTTPS redirect middleware.
middleware_names = {name(doc) for _, doc in by_kind.get("Middleware", [])}
if "redirect-https" not in middleware_names:
    fail("missing Traefik Middleware redirect-https")
for ingress_name, ingress in ingresses.items():
    annotations = (ingress.get("metadata") or {}).get("annotations") or {}
    middleware_refs = annotations.get("traefik.ingress.kubernetes.io/router.middlewares", "")
    if "shoppinglist-api-redirect-https@kubernetescrd" not in middleware_refs:
        fail(f"Ingress {ingress_name} does not use the HTTPS redirect middleware")

    for rule in ingress.get("spec", {}).get("rules", []):
        for path in rule.get("http", {}).get("paths", []):
            backend = (path.get("backend") or {}).get("service") or {}
            service_name = backend.get("name")
            service = services.get(service_name)
            if not service:
                fail(f"Ingress {ingress_name} references missing Service {service_name}")
                continue
            port = (backend.get("port") or {}).get("number")
            ports = {entry.get("port") for entry in service.get("spec", {}).get("ports", [])}
            if port not in ports:
                fail(f"Ingress {ingress_name} targets {service_name}:{port}, which the Service does not expose")

# Secret keys: scripts/deploy.sh must create exactly the keys the manifests consume.
deploy_sh = Path("scripts/deploy.sh").read_text(encoding="utf-8")
created_keys = set(re.findall(r"--from-literal=([A-Za-z0-9_]+)=", deploy_sh))
consumed_keys = set()
for deployment in deployments.values():
    cspec = deployment.get("spec", {}).get("template", {}).get("spec", {})
    for container in cspec.get("containers", []):
        for env in container.get("env", []):
            key = ((env.get("valueFrom") or {}).get("secretKeyRef") or {}).get("key")
            if key:
                consumed_keys.add(key)
if created_keys != consumed_keys:
    fail(
        f"Secret keys created by scripts/deploy.sh {sorted(created_keys)} do not match "
        f"keys consumed by the manifests {sorted(consumed_keys)}"
    )

# Deployment image must be rendered before apply; the raw manifest must not be
# pullable and the deploy script must not rely on a separate `kubectl set image`.
deployment_yaml = Path("k8s/deployment.yaml").read_text(encoding="utf-8")
if "image: example.invalid/shoppinglist-api:latest" not in deployment_yaml:
    fail("k8s/deployment.yaml must use the non-pullable image placeholder")
if "example.invalid/shoppinglist-api:latest" not in deploy_sh:
    fail("scripts/deploy.sh must render the image placeholder before applying")
if "kubectl set image" in deploy_sh:
    fail("scripts/deploy.sh must render the built image instead of applying the placeholder first")

# Database name/user: ConfigMap (API side) must match the PostgreSQL container env.
postgres = deployments.get("shoppinglist-api-postgres")
if configmap and postgres:
    cm_data = configmap.get("data") or {}
    pg_env = {}
    for container in postgres.get("spec", {}).get("template", {}).get("spec", {}).get("containers", []):
        for env in container.get("env", []):
            if "value" in env:
                pg_env[env.get("name")] = env.get("value")
    if cm_data.get("AppSettings__DbName") != pg_env.get("POSTGRES_DB"):
        fail("ConfigMap AppSettings__DbName does not match POSTGRES_DB in k8s/postgres.yaml")
    if cm_data.get("AppSettings__DbUser") != pg_env.get("POSTGRES_USER"):
        fail("ConfigMap AppSettings__DbUser does not match POSTGRES_USER in k8s/postgres.yaml")

# Listening port: Dockerfile, containerPort, Service targetPort and probes must agree.
api = deployments.get("shoppinglist-api")
if api:
    api_spec = api.get("spec", {}).get("template", {}).get("spec", {})
    api_container = (api_spec.get("containers") or [{}])[0]
    container_port = ((api_container.get("ports") or [{}])[0]).get("containerPort")
    api_service = services.get("shoppinglist-api-service") or {}
    service_target = ((api_service.get("spec", {}).get("ports") or [{}])[0]).get("targetPort")
    if container_port != service_target:
        fail(f"API containerPort {container_port} != Service targetPort {service_target}")
    for probe_name in ("startupProbe", "readinessProbe", "livenessProbe"):
        probe_port = (((api_container.get(probe_name) or {}).get("tcpSocket") or {}).get("port"))
        if probe_port is not None and probe_port != container_port:
            fail(f"API {probe_name} port {probe_port} != containerPort {container_port}")
    dockerfile = Path("Dockerfile").read_text(encoding="utf-8")
    expose_match = re.search(r"^EXPOSE (\d+)", dockerfile, re.M)
    entrypoint_match = re.search(r'"--urls", "http://0\.0\.0\.0:(\d+)"', dockerfile)
    if not expose_match or int(expose_match.group(1)) != container_port:
        fail("Dockerfile EXPOSE port does not match the API containerPort")
    if not entrypoint_match or int(entrypoint_match.group(1)) != container_port:
        fail("Dockerfile entrypoint --urls port does not match the API containerPort")

# HPA/PDB -> Deployment.
for hpa_name, hpa in hpas.items():
    target = hpa.get("spec", {}).get("scaleTargetRef", {}).get("name")
    if target not in deployments:
        fail(f"HPA {hpa_name} targets missing Deployment {target}")
    elif "replicas" in (deployments[target].get("spec") or {}):
        fail(f"Deployment {target} sets replicas while HPA {hpa_name} owns the scale")

for pdb_name, pdb in pdbs.items():
    selector = pdb.get("spec", {}).get("selector") or {}
    labels = (selector.get("matchLabels") or {})
    app = deployments.get("shoppinglist-api")
    if app:
        pod_labels = app.get("spec", {}).get("template", {}).get("metadata", {}).get("labels", {})
        if not all(pod_labels.get(key) == value for key, value in labels.items()):
            fail(f"PDB {pdb_name} selector does not match the shoppinglist-api Deployment")

    if "minAvailable" in pdb.get("spec", {}):
        hpa = hpas.get("shoppinglist-api")
        min_replicas = (hpa or {}).get("spec", {}).get("minReplicas", 1)
        if min_replicas <= 1:
            fail(
                f"PDB {pdb_name} uses minAvailable with HPA minReplicas={min_replicas}; "
                "voluntary evictions would be impossible"
            )

if errors:
    print("\nKubernetes validation failed:", file=sys.stderr)
    for error in errors:
        print(f"  - {error}", file=sys.stderr)
    sys.exit(1)

print(f"  ✓ {len(DOCS)} Kubernetes objects parsed; references and disruption budgets are consistent")
PY

echo
echo "== Shell syntax =="
for script in scripts/*.sh; do
  bash -n "$script"
done
echo "  ✓ All scripts parse"

echo
echo "== Secret hygiene =="
if ! git check-ignore -q .env; then
  echo "  ERROR: .env is not ignored by git" >&2
  exit 1
fi
if ! git check-ignore -q .env.deploy; then
  echo "  ERROR: .env.deploy is not ignored by git" >&2
  exit 1
fi
for secret_file in .env .env.deploy; do
  if git ls-files --error-unmatch "$secret_file" >/dev/null 2>&1; then
    echo "  ERROR: $secret_file is tracked by git" >&2
    exit 1
  fi
done
tracked_databases="$(git ls-files '*.db' '*.db-shm' '*.db-wal' '*.sqlite' '*.sqlite3')"
if [ -n "$tracked_databases" ]; then
  echo "  ERROR: local database files are tracked by git:" >&2
  printf '%s\n' "$tracked_databases" | sed 's/^/    /' >&2
  exit 1
fi
for pattern in '**/.env' '**/.env.deploy' '**/auth' '**/*.p8'; do
  if ! grep -qxF "$pattern" .dockerignore; then
    echo "  ERROR: .dockerignore does not exclude $pattern" >&2
    exit 1
  fi
done
echo "  ✓ .env and .env.deploy are ignored and untracked; Docker context excludes auth keys; no local database files are tracked"

echo
echo "== Retired storage references =="
if grep -RInE 'AWSSDK|IObjectStorage|S3ObjectStorage|ObjectStorageSettings|FakeObjectStorage' \
  --exclude-dir=.git --exclude-dir=bin --exclude-dir=obj --exclude=test.sh .; then
  echo "  ERROR: retired object-storage code or dependencies remain" >&2
  exit 1
fi
if grep -RIniE 'minio|mysql' k8s docker-compose.yml docker-compose.debug.yml; then
  echo "  ERROR: a Compose or Kubernetes file still depends on MinIO/MySQL" >&2
  exit 1
fi
echo "  ✓ No retired storage code or service references"

echo
echo "✅ All checks passed"
