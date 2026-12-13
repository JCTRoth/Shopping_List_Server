# Deploy the Shopping List Server API

The API is deployed to the k3s cluster at `https://api.shopping-now.net`. The canonical Kubernetes
configuration is in `k8s/`; deploy it with `scripts/deploy.sh`.

## Architecture

All application resources use the `shoppinglist-api` namespace:

| Resource | Name | Purpose |
|---|---|---|
| Deployment | `shoppinglist-api` | ASP.NET Core API, port 5678 |
| Service | `shoppinglist-api-service` | ClusterIP routing to API pods |
| Ingress | `shoppinglist-api-ingress` | Traefik ingress, TLS for `api.shopping-now.net`, and HTTP-to-HTTPS redirect |
| Middleware | `redirect-https` | Traefik scheme redirect used by the Ingress |
| Deployment | `shoppinglist-api-postgres` | PostgreSQL 16 and persistent application data |
| Deployment | `shoppinglist-api-redis` | Redis SignalR backplane |
| Secret | `shoppinglist-api-secrets` | JWT signing key, database password, and SMTP password |

Profile-picture bytes and relational data are stored in PostgreSQL. API pods have no data volume,
and Redis contains only ephemeral SignalR backplane messages. The HPA can scale the API to five
replicas because the replicas share hub messages through Redis.

The old MinIO image store has been retired. The migration clears old image metadata and does not
copy existing image bytes; users must upload profile pictures again. The deploy script removes old
MinIO resources in `shoppinglist-api` only after the new API rollout succeeds. It does not remove
legacy MySQL resources or PVCs in the old `shopping-list` namespace.

## Prerequisites

- Docker with the buildx plugin
- `kubectl` configured for the cluster (default: `~/.kube/k3s-erp.yaml`)
- `openssl` for generating and reading deployment secrets
- DNS `A` record for `api.shopping-now.net` pointing to the k3s server
- GHCR credentials with `read:packages` and `write:packages`
- cert-manager installed in the cluster with a `ClusterIssuer` named `letsencrypt-prod`
  (the Ingress in `k8s/ingress.yaml` references it; without it, TLS provisioning stalls)
- Traefik as the ingress controller (`ingressClassName: traefik`); its pods are expected in the
  `kube-system` namespace with label `app.kubernetes.io/name=traefik` (see `k8s/networkpolicy.yaml`)
- A default StorageClass in the cluster for the PostgreSQL PVC (`k8s/postgres.yaml` does not name one)

Log in to GHCR before deploying:

```bash
echo "YOUR_GITHUB_TOKEN" | docker login ghcr.io -u YOUR_GITHUB_USERNAME --password-stdin
```

## Configure and deploy

Create `.env.deploy` from the example:

```bash
cp .env.deploy.example .env.deploy
```

Set `YOURUSER` and `GHCR_TOKEN`; the image is pushed to
`ghcr.io/<YOURUSER>/shoppinglist-api` unless `REGISTRY` is set explicitly. The script uses
`~/.kube/k3s-erp.yaml` by default; set `KUBECONFIG` in your shell if your cluster config is
elsewhere. `JWT_SECRET` and `DB_PASSWORD` may be left blank on the first deployment; the script
generates them and reuses the values stored in the Kubernetes secret on subsequent deployments.
Keep `.env.deploy` private.

Run:

```bash
bash scripts/deploy.sh
```

The script builds and pushes a `linux/amd64` image for the requested tag, creates/updates the
namespace and secrets, applies `k8s/`, points the Deployment at that exact image, waits for
PostgreSQL and Redis, then rolls out and waits for the API deployment.
EF Core migrations run automatically when the API starts.

## Verify

```bash
KUBECONFIG=~/.kube/k3s-erp.yaml kubectl get pods,ingress,svc,certificate -n shoppinglist-api -o wide
KUBECONFIG=~/.kube/k3s-erp.yaml kubectl logs -n shoppinglist-api -f deploy/shoppinglist-api
```

The API is available at `https://api.shopping-now.net`. TLS certificate provisioning may take a few
minutes on a first deployment.

## Caveats

- **Plain `kubectl apply -f k8s/` is not a complete deployment:** the API Deployment carries the
  non-pullable placeholder `example.invalid/shoppinglist-api:latest` and references the `ghcr-secret`
  pull secret. Use `scripts/deploy.sh`; it creates the pull secret and renders the exact image it
  built into the manifests before applying them.
- **Changing `DB_PASSWORD` does not rotate the database password:** PostgreSQL only applies
  `POSTGRES_PASSWORD` when the data directory is first initialized. If you change `DB_PASSWORD` in
  `.env.deploy` for an existing cluster, the API will use the new password while PostgreSQL keeps the
  old one and authentication fails. Rotate the password inside PostgreSQL (`ALTER USER`) or reset the
  PVC; `scripts/deploy.sh` warns when the provided value differs from the existing Secret.

## Optional application credentials

- **Apple Sign-In:** mount the `.p8` key from a Kubernetes Secret into the API Deployment at
  `/app/auth/`, then set the Apple key ID, team ID, and key path in `k8s/configmap.yaml`.
- **Firebase push notifications:** mount the service-account JSON into the API Deployment, set
  `GOOGLE_APPLICATION_CREDENTIALS` to that file path in `k8s/configmap.yaml`, and set
  `UseFirebase: "true"` there as well.

The API starts without these optional integrations; Apple sign-in and push notifications require
their respective credentials.

## Troubleshooting

```bash
kubectl describe pod -n shoppinglist-api
kubectl get secret ghcr-secret shoppinglist-api-secrets -n shoppinglist-api
kubectl logs -n shoppinglist-api deploy/shoppinglist-api
kubectl logs -n shoppinglist-api deploy/shoppinglist-api-postgres
kubectl logs -n shoppinglist-api deploy/shoppinglist-api-redis
```

- `ImagePullBackOff`: check `GHCR_TOKEN` permissions and that the image name is lowercase.
- API database errors: verify `shoppinglist-api-secrets` and that the PostgreSQL deployment is ready.
- Ingress 404s: check the service selector and target port against `k8s/deployment.yaml`.
