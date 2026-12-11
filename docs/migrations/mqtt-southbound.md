# MQTT southbound subscription

This release adds collection protocol value `5` (`Mqtt`) and stable driver ID
`mqtt.client`. Existing protocol values remain unchanged. Startup fills missing driver IDs
and adds `Connections.ConfigurationJson` with an empty-object default; it does not rewrite
existing device or point data.

MQTT devices use `Devices.Address` and `Devices.Port` for the broker endpoint. Their
versioned driver settings are stored in `Connections.ConfigurationJson` and include the
subscription topic, client ID, username, password, QoS, and TLS option. The device API
redacts password, secret, and token fields. A blank password on update retains the saved
password. The SQLite database and its backups contain these credentials, so protect both
with the same access controls as other gateway secrets.

The driver accepts a telemetry envelope compatible with the gateway's MQTT publisher:

```json
{
  "data": [
    { "name": "PUMP_01.PRESSURE", "value": 0.42, "quality": "Good" }
  ]
}
```

`name` is matched against the point Tag; `tag` and `address` are accepted aliases. A
top-level JSON object keyed by Tag or point message field is also accepted. For a single
configured point, a scalar JSON payload is accepted. Point quality is retained when sent
as a known `DataQuality` value. Invalid JSON is logged and ignored without marking the
broker connection unhealthy.

Before upgrading, stop the gateway and back up `gateway.db` as described in
[connection-sharing.md](connection-sharing.md). To roll back, stop the gateway and restore
that backup; the restored database removes the added configuration column and MQTT records.
