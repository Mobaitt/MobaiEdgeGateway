# Driver plugins

The gateway can load trusted `EdgeGateway.DriverSdk` factories during startup. Plugins are disabled by default. Installation is an explicit local command; there is no upload endpoint.

## Trust and deployment

1. Build the plugin against `EdgeGateway.DriverSdk` and create a ZIP with `plugin.json` at its root, plus the entry DLL, its `.deps.json`, and all private dependencies.
2. Verify the ZIP's SHA-256 against a value obtained through a trusted source. The installer requires this expected hash and safely extracts into a staging directory. It rejects path traversal, links, special files, duplicate paths, excessive entry counts, and oversized or highly compressed payloads.
3. Install the ZIP using the gateway executable:

   ```powershell
   dotnet .\EdgeGateway.WebApi.dll --install-driver-plugin .\Acme.S7.zip <trusted-archive-sha256> D:\Gateway\plugins
   ```

   The command reports a second hash for the extracted directory. It refuses to overwrite an existing plugin folder; stop the gateway and move the previous folder before installing an upgrade.
4. Keep the installed plugin directory writable only by the administrator who controls the gateway configuration. At startup the gateway computes a SHA-256 over every regular file in that directory, including normalized relative paths and file lengths. Symbolic links and reparse points are rejected. Calculate that directory hash again if a package changes:

   ```powershell
   dotnet .\EdgeGateway.WebApi.dll --hash-driver-plugin .\plugins\acme.s7
   ```

   Or while developing:

   ```powershell
   dotnet run --project .\src\EdgeGateway.WebApi -- --hash-driver-plugin .\plugins\acme.s7
   ```

5. Add the extracted-directory 64-character hash to `DriverPlugins:TrustedSha256` through a protected configuration source such as an environment variable or user secrets, and set `DriverPlugins:Enabled` to `true`. The allow-list is external to the plugin package; a manifest cannot trust itself. A package change requires calculating and approving a new hash.

Example environment configuration:

```text
DriverPlugins__Enabled=true
DriverPlugins__Directory=D:\Gateway\plugins
DriverPlugins__TrustedSha256__0=<extracted-directory-sha256>
```

## Manifest

Each plugin directory contains a `plugin.json` manifest. `sdkMinVersion` is inclusive; `sdkMaxVersionExclusive` is exclusive. `entryAssembly` must be a DLL filename in the plugin root.

```json
{
  "id": "acme.s7",
  "version": "1.0.0",
  "name": "Acme S7 Driver",
  "protocolId": "s7",
  "legacyProtocol": "S7",
  "sdkMinVersion": "1.0.0",
  "sdkMaxVersionExclusive": "2.0.0",
  "capabilities": ["Polling", "Read", "Write", "TcpTransport"],
  "configurationVersion": 1,
  "configurationSchema": {
    "type": "object",
    "required": ["address"],
    "properties": {
      "address": { "type": "string", "title": "PLC 地址" }
    }
  },
  "entryAssembly": "Acme.S7.Driver.dll",
  "entryType": "Acme.S7.DriverFactory",
  "executionMode": "IsolatedProcess"
}
```

`entryType` must be a public concrete class implementing `IDriverFactory`; its `DriverId` must match the manifest ID. A plugin currently maps to one of the existing persisted `CollectionProtocol` values. Adding a wholly new persisted protocol requires a separate domain/database/API migration.

`executionMode` is optional and defaults to `InProcess` for existing packages. Set it to `IsolatedProcess` to run each device session in a child process. The worker supports the SDK connection lifecycle, polling reads, subscription streams, and writes over a JSON-lines pipe. The factory must be constructible by `ActivatorUtilities` using the worker's built-in logging services; the worker does not receive arbitrary host services. Keep values and raw values JSON-serializable. The gateway verifies the installed directory hash again when each worker starts.

## Runtime limits

`InProcess` plugins load in a dedicated `AssemblyLoadContext` so they can resolve private dependencies and share the host's DriverSdk contract. The context stays alive until process exit; hot unload is not supported.

`IsolatedProcess` protects gateway availability from a worker crash or protocol-driver failure. It is a fault boundary, not a security sandbox: the child inherits the gateway account's operating-system permissions. Only install trusted packages, keep their directories administrator-writable, and use operating-system isolation if a plugin must have fewer privileges.
