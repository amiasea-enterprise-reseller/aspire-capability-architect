# aspire-capability-architect / src

AppHost for the reseller solution. OpenSpec id `aspire-capability-architect`. Product context: `workbench/AGENTS.md`. Behavior of the running system: `reseller/README.md` (capability architect workflows, debug vs release, schema generation).

Project: `Amiasea.Aspire.Capability.Architect.AppHost`.

## What lives here

- `AppHost.cs` calls `AddAmiaseaWorkflows()`.
- `AmiaseaWorkflowsExtensions.cs` registers workflows. Default registration is keyed `DataWorkflow` (`data`, auto-start) and `ResellerWorkflow`. `--SchemaGenOnly true` registers only `SchemaGenWorkflow`.
- `Workflows/DataWorkflow.cs` — SQL Server database `reseller`, then `ef-migrations`.
- `Workflows/ResellerWorkflow.cs` — Service Bus emulator, App Configuration emulator, `mock-llm`, LiteLLM, `hub`, `api`, `ui`. It waits for the database, not for the whole data workflow, so API and UI can start while migrations finish.
- `Workflows/SchemaGenWorkflow.cs` — exports `.graphql` into capability `client` projects. Dev-time only.
- `appsettings.json` — queues, agent instructions, Quartz, and (planned) the `Seeding` section.
- `lite-llm/` next to this `src/` tree is the mock and proxy used by the hub. See `../lite-llm/AGENTS.md`.

Host containers come from `solution-primitives` images tagged `latest`. This AppHost does not fork those images. Capability code is bind-mounted at `/external` from `reseller/capabilities` in Debug.

## Planned in the active OpenSpec change

`openspec/changes/dev-workflow-actions-and-seeding` (specs id `aspire-capability-architect`):

- Extract `AppConfigurationWorkflow` so both the reseller workflow and the seeder can use the emulator without starting API, UI, and hub.
- Add `SeedWorkflow` (`seed`) that runs `reseller/dev-seeding` after migrations and App Configuration are ready. `--Seed` defaults on in Development. Tests leave it off.
- When seeding is enabled, `ResellerWorkflow` waits for `SeedWorkflow`. When it is disabled, there is no dependency edge.

An interactive dashboard reset (wipe, confirm, per-level overrides) is designed but not specified yet. Wipe scope and whether overrides are stored are still open in that change's `design.md`. Do not implement the reset until those are decided. Registering an extra always-available dashboard command may require a new helper on `Amiasea.Aspire.Workflow.Contract`; `ResourceBuilder` is internal to that package, which this AppHost consumes as a NuGet package.

## Assistant notes

- `Configure()` on a workflow only registers resources. Resolve `CapabilityCatalog` and other services in `ConfigureResources`.
- Keep `CapabilityCatalog.SeedReferences` unused for the holistic seeder. `SeedWorkflow` runs `dev-seeding` directly.
- Schema generation mounts `capabilities/` read-write. The other hosts mount it read-only.

## SQL Server connection string topology

SQL Server is not managed by Aspire. It runs as an external Docker container (`sqldb`) started separately — via `post-start.sh` in a Codespace, or manually on a local machine. `AppHost.cs` reads `ConnectionStrings:sqlserver` and derives three variants from it:

| Variant | Used by | How it's built |
| --- | --- | --- |
| `appDbCsb` (Docker-facing) | Migration container, hub, API | Replace `localhost`/`127.0.0.1` → `host.docker.internal` |
| `appDbHostCsb` (host-facing) | Seeder (`DotnetProject`, runs as a host process) | Uses `baseConnStr` on local, `hostConnStr` in Codespace (`isInContainer`) |
| `healthCheckConnStr` | AppHost health check (runs in host process) | Replace `localhost` → `127.0.0.1` on local; use `hostConnStr` in Codespace |

The database name is randomized per AppHost run (`appdb_{guid}`). It is passed through `DataWorkflowOptions` — never stored in `IConfiguration` — because multiple AppHost instances can run in parallel and would overwrite each other's config key. `DataWorkflow.StopCoreAsync` drops the database on shutdown.

**Local machine gotcha**: `localhost` on Windows resolves to `::1` (IPv6), but the `sqldb` container binds only on `127.0.0.1`. Set `ConnectionStrings:sqlserver` in user secrets to use `127.0.0.1` explicitly:

```
dotnet user-secrets set "ConnectionStrings:sqlserver" "Server=127.0.0.1,1433;User Id=sa;Password=YourStrongPassword!;TrustServerCertificate=True" --project <AppHost.csproj>
```

`appsettings.json` keeps `localhost` for Codespace compatibility. The user secret overrides it locally.

**`WithEnvironment` gotcha**: passing an `IResourceBuilder<IResourceWithConnectionString>` directly to `WithEnvironment` silently resolves to the `string?` overload (calling `.ToString()`) and produces an empty value. Always use `.Resource.ConnectionStringExpression`:

```csharp
// Wrong — compiles but injects empty string:
.WithEnvironment("SQL_CONNECTION_STRING", Database)

// Correct:
.WithEnvironment("SQL_CONNECTION_STRING", Database.Resource.ConnectionStringExpression)
```
