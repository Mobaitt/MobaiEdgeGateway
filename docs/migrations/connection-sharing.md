# Connection sharing migration

This release adds a `Connections` table and nullable `Devices.ConnectionId`. The old
transport columns remain on `Devices` for compatibility. Startup creates one connection
for each legacy Modbus TCP device and groups RTU devices that use the same normalized
serial port and identical baud rate, data bits, parity, and stop bits. TCP devices are
never merged by matching host and port. DataPoint IDs, addresses, slave IDs, mappings,
and rule references are left intact.

The device response exposes `connectionId`. API clients can pass an existing ID when
creating or updating a device to explicitly share that connection; transport settings
must match the selected connection.

## Before upgrading

Stop the gateway and back up the SQLite database. For example, with the SQLite CLI:

```text
sqlite3 gateway.db ".backup gateway.db.pre-connection-migration.bak"
```

Startup performs a preflight check before inserting migrated connection rows. If two
legacy RTU devices use the same normalized serial port with different serial settings,
startup stops and lists the affected devices and settings. Make their settings consistent
or assign the devices to distinct physical ports, then start the gateway again.

All RTU reads and writes sharing a physical connection are placed in one FIFO request
queue. A control request connects first; a write waits behind an in-flight request or
reconnect, and fails with a communication error if the session is still unavailable when
its turn begins.

## Rollback

The migration adds a table and a nullable column, and does not rewrite or delete legacy
device or point data. To return to the previous release, stop the gateway and restore the
backup file over the active database. Restoring the backup also removes any connection
rows created by this migration. Keep the backup until the upgraded gateway has started and
the device configuration has been reviewed.
