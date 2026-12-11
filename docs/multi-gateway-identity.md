# Multi-gateway identity

Each edge gateway has a stable configured ID and display name. Keep the ID unique per installation and unchanged across restarts so upstream systems can distinguish messages from multiple gateways.

Configure `GatewayOptions:Identity` in `appsettings.json`, an environment variable source, or another protected deployment configuration:

```text
GatewayOptions__Identity__Id=plant-a-line-1
GatewayOptions__Identity__Name=Plant A Line 1 Gateway
```

The defaults preserve the existing `edge-gateway-001` MQTT identity for current installations. MQTT telemetry includes the configured `gatewayId`; `GET /api/Gateway/status` returns both ID and name. The ID and name must each be non-empty and no longer than 128 characters.

This establishes instance identity only. A central fleet service, remote upgrades, and rollback orchestration remain a separate milestone; this gateway does not download or execute remote upgrade packages.
