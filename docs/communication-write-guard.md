# Communication write guard

Writes of the `System.Communication` types that decide **what a deploy installs or where it goes** need
`CommunicationManagement` or `TenantManagement` in the tenant. This is a rule of the **engine**: the default
writer rule's per-type replacement writer sets (engine `docs/data-permissions.md`, "Replacement writer sets per type",
`RtDefaultWritePolicy.RolesByType`). The asset repository's own GraphQL guard (`CommunicationWriteRoleGuard`)
is removed; the engine rule judges every write path with one decision: generic and typed GraphQL mutations, query-row
mutations, REST `ImportRt`, the MCP CRUD tools and mesh-adapter pipelines. It **refuses** only in a host whose
configuration sets `DataPermissions:DefaultWriters:TypeRolesMode=Enforce` (default `AuditOnly`: logged, not refused);
`ImportRt` runs in the bot service, MCP and the mesh adapter are hosts of their own (see "Mode"). Source of the asset repository's remaining
part: `src/AssetRepositoryServices/GraphQL/Utils/CommunicationWriteAuthorization.cs`.

## Invariant

A non-system caller without `CommunicationManagement` or `TenantManagement` changes no attribute and no association edge
of a guarded type, and creates or deletes no guarded entity, on any write path. In Enforce nothing of the change set is
written. A `DataModelManagement` or `Development` holder (writers of the broad set) is no exception.

The CK methods keep their own role lists (`DeployableWorkload.SetChartVersion-1` / `Deploy-1` accept `WorkloadDeployment`
as well); a `WorkloadDeployment`-only client (the CD client) deploys through the methods and gets no generic write.

## Guarded types

| Listed type | Why |
|---|---|
| `DeployableWorkload` and every derived type (`Adapter`, `Application` with its `SecretDefaults`, `AdapterPool`, and every type another model derives from them) | chart name, chart version, values, `ReceivesClusterSecrets`, ingress, the `HelmRepository` and `Hosts` associations |
| `DeploymentSite` | the site a workload is installed on |
| `HelmRepositoryConfiguration` | repository URL and credentials the chart is pulled with |
| `ServiceAccountConfiguration` | client id, secret and issuer projected into an adapter's deploy by the communication controller: an issuer set by an attacker would receive the client secret |
| `AiConfiguration`, `McpConfiguration` | which account a pipeline uses and where its tokens go |

`AiConfiguration`, `McpConfiguration` and `ServiceAccountConfiguration` are the engine's token-deciding types
(`RtDefaultWritePolicy.TokenDecidingTypes`): their writer sets are always enforced, whatever `TypeRolesMode`,
`TypeRolesModeByType` or `CommunicationWriteAuthorization:Mode` say, and a configured writer set for them can only narrow
`CommunicationManagement`, `TenantManagement`. The other entries follow the mode below.

A create is judged on the type it names; an update, a delete and each end of an association edge on the named type and
its derived types. A write that names an unguarded sibling of the same collection root (e.g. `MqttConfiguration` with the
rtId of a `ServiceAccountConfiguration`) is refused by the engine's stored-type invariant like a
missing entity, so the asset repository no longer reads the stored type itself. Pipeline configuration types (MQTT, SFTP,
SAP, ...) and runtime state types (pipeline executions, statistics, triggers, lent pools) are not listed: they decide no
deploy and keep the broad writer set. The integration test `EveryTypeWithDeployDecidingFields_IsGuarded` fails when a new
type with chart, values, repository or issuer fields is not covered by `RtDefaultWritePolicy.DefaultRolesByType`.

Not judged: system sessions (blueprint seeds and installs, the communication controller, the operator, platform services).

## Mode

| Key | Environment variable | Values |
|---|---|---|
| `DataPermissions:DefaultWriters:TypeRolesMode` (engine, every host) | `OCTO_DATAPERMISSIONS__DEFAULTWRITERS__TYPEROLESMODE` | `Off`, `AuditOnly` (**default**), `Enforce` |
| `CommunicationWriteAuthorization:Mode` (asset repository: lower bound only) | `OCTO_COMMUNICATIONWRITEAUTHORIZATION__MODE` | `LogOnly` (default) or unset: no effect (the token-deciding types stay enforced by the engine); `Enforce` or any other value (fail closed): every entry of `RtDefaultWritePolicy.DefaultRolesByType` is enforced in the asset repository |

The second key is the former guard's key, shared with the communication controller's write policy. It stays a **lower
bound** in the asset repository so that a cluster that armed the former guard keeps the GraphQL writes armed exactly as
before: it sets `TypeRolesModeByType` of every communication entry of `RtDefaultWritePolicy.DefaultRolesByType` to `Enforce` (not the global `TypeRolesMode`, so
another `RolesByType` entry an operator stages keeps its own mode; an operator's mode entry for one of these types, in
any key spelling, gives way) and bounds their writer sets by `CommunicationManagement`, `TenantManagement` the way the
former guard and the engine rule did together, as an intersection that only narrows: an entry the operator did not
configure gets both roles; a configured entry keeps only its roles inside that set. So an empty entry stays empty, and
an entry with neither role becomes empty: no non-system caller may write that type, and the asset repository logs one
warning at start that names the type key (`The configured writer set of <type> holds neither CommunicationManagement
nor TenantManagement ...`). A type of another model derived from a guarded type is refused just the same, but answers the generic
model-validation code instead of `CommunicationManagementRequired` (the engine message names the refused type only).
**Difference to the former guard:** the key is read once at start (the former guard read it on every write); a change
needs a restart of the asset repository. The communication controller keeps reading
`CommunicationWriteAuthorization:Mode` for its REST endpoints.

**The lower bound arms only the asset repository's own writes** (GraphQL, and REST endpoints that write in this
process). REST `ImportRt` only queues a job: the import runs in the bot service. MCP and the mesh adapter are hosts of
their own as well. Each of them enforces the type writer sets only when its own configuration sets
`DataPermissions:DefaultWriters:TypeRolesMode=Enforce`; the old key does not reach them.

- **AuditOnly**: the write goes ahead. The engine logs one warning per type and operation of each write call
  (`Default writer rule (AuditOnly, not blocked): client '<client_id>' (<kind>, roles: ...) operation 'update' on
  'System.Communication/Application-1' in tenant '<t>' through the write funnel (channel none) without a role of
  [CommunicationManagement, TenantManagement] (type writer set)`) and publishes the audit event
  `DataPermissions.DefaultWriteViolation` (which carries the subject). These lines are the caller inventory a cluster
  is switched from. The client is the `client_id` claim of the caller's token, which the asset repository puts on the
  session; it is `none` when the token has none, several different ones, or one longer than 128 characters or with a
  character other than ASCII letters, digits and `. _ - : @ /` (so a client name cannot forge a line or a field of
  it), and never the user's `sub`. It names the caller only and grants nothing. Enforce refusals are logged the same
  way with the outcome `refused`.
- **Enforce**: nothing of the change set is written. Engine message 179; GraphQL answers it with
  `extensions.code` = `CommunicationManagementRequired` (the same code as the communication controller's REST 403) and
  the engine message in `extensions.OctoDetails`, which names the type and the roles, never a value. The engine logs
  the refusal with the same line and fields, prefixed `Default writer rule (Enforce, refused)`, once per type and
  operation of each write call, so the log store shows which callers and types are refused. An `ImportRt` job
  fails the whole file with the same message and a line of the same form when the bot service runs
  `TypeRolesMode=Enforce`; that line names the client of the caller's token, which travels with the job
  (`ImportRtCommandRequest.InitiatedByClientId`; a job of an older asset repository names `none`).

Both lines name the token's `client_id` (for a signed-in user the application the user signed in with), `none` without
a usable one, and never carry a user's `sub` or name, a token, an entity id or attribute values.

## Metric

`octo.datapermissions.default_write.decisions` (engine meter `Meshmakers.Octo.DataPermissions`), counted for refusals and
would-be refusals only. Labels: `outcome` (`would_deny`, `denied`), `writer_set` (`type` for this rule, `default` for the
broad set), `operation`, `path`, `principal_kind`. Never tenant, subject, client id, type or values. It replaces the
asset repository's former `octo.communication_write.decisions`.

## How it combines with the other gates

| Gate | Decides | Key |
|---|---|---|
| Scope gate (`MutationScopeListener`, [mutation-scope-enforce-plan.md](mutation-scope-enforce-plan.md)) | whether a token may mutate at all (`octo_api`) | `GraphQl:EnforceMutationScope` |
| Engine default writer rule, broad set | a type without an enforced data policy is written only by `TenantManagement`, `Development`, `DataModelManagement`, `CommunicationManagement` (plus model roles) | `DataPermissions:DefaultWriters:Mode` |
| Engine default writer rule, **per-type sets** (this page) | the deploy-deciding types: only `CommunicationManagement` or `TenantManagement` | `DataPermissions:DefaultWriters:TypeRolesMode` |
| Engine `writeAccess` ([principal-kind.md](principal-kind.md)) | which principal kinds may write `DeployableWorkload` and `HelmRepositoryConfiguration` (pipeline sessions are refused) | CK model |

All of them must pass. A caller that holds no broad role either is judged by the stricter of the two default-writer
modes; a broad writer without a communication role by `TypeRolesMode` alone
(`CommunicationWriteGuardWithDefaultWriteRuleTests`). Arm a cluster in this order: the scope gate, then
`TypeRolesMode=Enforce` together with the communication controller's write policy, after the AuditOnly inventory shows no
legitimate caller without a writer role.

## Legitimate generic writers

| Writer | Path | Role it needs under Enforce |
|---|---|---|
| Refinery Studio, Integration section | typed/generic GraphQL | `CommunicationManagement` (or `TenantManagement`) |
| octo-cli `SetWorkloadResources`, MCP `WorkloadResourcesAccess` | typed `systemCommunicationAdapters/Applications.update` (sizing) | `CommunicationManagement`; without it the caller gets `CommunicationManagementRequired`, not a 500 |
| Deployment scripts that write `Application.secretDefaults` generically | generic update with their client | `CommunicationManagement` |
| Pipeline service accounts (mesh adapter `ApplyChanges` on these types) | engine write funnel with the pipeline identity | hold `CommunicationManagement` by provisioning |
| REST `ImportRt` of workloads | engine RT import, caller path | `CommunicationManagement` or `TenantManagement` (the endpoint itself needs `DataModelManagement` or `TenantManagement`) |

## Tests

Engine: `DefaultWriteTypeWriterSetTests`, `DefaultWriteTypeWriterSetRepositoryTests`,
`ImportRtModelCommandDefaultWriteTests` (179). Asset repository: `CommunicationWriteGuardGraphQlTests` (the former guard's abuse
cases, now against the engine rule), `CommunicationWriteGuardWithDefaultWriteRuleTests` (both modes Enforce,
DataModelManagement and Development callers), `CommunicationWriteAuthorizationTests` (lower bound, error code). MCP:
`DefaultWriterRoleLessWriteTests` (the caller's roles reach the engine unchanged).
