# Gateway fleet heartbeat

An instance can report a read-only status snapshot to a coordinator. The coordinator stores the latest heartbeat in its SQLite database and exposes the fleet to authenticated system administrators. The feature is disabled unless a heartbeat URL or per-gateway agent tokens are configured.

## Configure an agent

Issue a dedicated random token of at least 32 characters for each gateway. Set the agent's ID and name under `GatewayOptions:Identity`, then configure the coordinator endpoint and its token through protected deployment configuration:

```text
GatewayOptions__Identity__Id=plant-a-line-1
GatewayOptions__Identity__Name=Plant A Line 1 Gateway
GatewayManagement__CoordinatorHeartbeatUrl=https://coordinator.example/api/gateway-management/heartbeats
GatewayManagement__AgentToken=<dedicated-token>
GatewayManagement__HeartbeatIntervalSeconds=30
```

## Configure the coordinator

Map each allowed gateway ID to its own token in a protected configuration source:

```text
GatewayManagement__AgentTokens__plant-a-line-1=<dedicated-token>
GatewayManagement__OfflineThresholdSeconds=90
```

The coordinator stores and returns heartbeat snapshots from `GET /api/gateway-management/gateways`, which requires `system:admin`. Agents send `POST /api/gateway-management/heartbeats` using a bearer token. The heartbeat endpoint accepts status counts only; update assignments use the separate signed release API. Heartbeats use HTTPS; HTTP is allowed only for loopback during development.

The local Docker deployment scripts build a commit-tagged image, back up both SQLite databases, wait for the readiness health check, preserve the previous container, and can roll back that container. They do not automatically restore a database after a schema change.

The coordinator now publishes RSA-PSS signed, digest-pinned releases and tracks one assignment per gateway. See [remote gateway updates](remote-gateway-updates.md) for the signing format and API. Fleet-wide automatic rollout still requires the host-side updater. The gateway container must not gain access to the Docker socket just to update itself; that would grant application code control of the host.
