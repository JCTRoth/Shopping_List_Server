# Server Setup Resolution Plan

## Agreed direction

- Use PostgreSQL as the application's relational database and profile-image store.
- Store profile-image bytes in a PostgreSQL `bytea` column. Existing MinIO images do not need to be migrated; clear stale profile-image references during the schema migration.
- Remove MinIO from application code, Compose, Kubernetes, and deployment documentation.
- Add a self-hosted Redis SignalR backplane to the canonical local Compose and Kubernetes deployments. This enables multiple API replicas to share hub messages.
- Make the root `docker-compose.yml` and `Dockerfile` the canonical Compose setup; retire the conflicting `docker/` MySQL setup.
- Keep Kubernetes secrets managed by `scripts/deploy.sh` or an external secret manager; remove the obsolete checked-in Secret template workflow.
- Align the remaining Kubernetes resources, debug launch path, and documentation with the selected architecture.

## Implementation sequence

1. Replace the object-storage service with PostgreSQL-backed profile-image persistence, add the schema migration, and preserve the profile-picture authorization and API behavior for new uploads. Existing MinIO objects and their stale metadata are intentionally discarded.
2. Configure the Redis SignalR backplane and add Redis to the root Compose stack and Kubernetes manifests.
3. Remove obsolete MySQL/MinIO setup files, reconcile Kubernetes resource names and namespaces, and update Compose environment configuration.
4. Update local debugging instructions and deployment documentation to describe only the supported PostgreSQL, Redis, and `bytea` setup.
5. Validate focused tests, the solution build, Compose configuration, Kubernetes manifest references, and the final documentation/configuration for stale setup paths.

## Acceptance criteria

- Profile images are written to and served from PostgreSQL; old image references do not appear as valid pictures after the migration.
- Profile-picture authorization behavior remains covered by tests.
- SignalR is configured to use Redis when the deployment supplies its Redis connection string; tests and local development do not require a separate managed service.
- The canonical Compose and Kubernetes configurations use PostgreSQL and Redis and contain no MinIO dependency.
- Kubernetes deployment resources, namespace, secrets, probes, and services agree with the deploy script.
- The .NET debug launch path runs the API rather than a Python command.
- Documentation and validation commands match the implemented setup.
