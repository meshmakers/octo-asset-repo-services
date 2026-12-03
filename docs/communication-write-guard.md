# Communication write guard (AB#10464)

The generic GraphQL write paths refuse writes of the `System.Communication` types that decide **what a deploy installs or
where it goes**, unless the caller holds `CommunicationManagement` or `TenantManagement` in the tenant. Source:
`src/AssetRepositoryServices/GraphQL/Utils/CommunicationWriteRoleGuard.cs`.

## Invariant

A caller without `CommunicationManagement` or `TenantManagement` changes no attribute and no association edge of a guarded
type, and creates or deletes no guarded entity, through:

- `runtime.runtimeEntities.create` / `update` / `delete` (generic),
- `runtime.<type>.create` / `update` (typed, e.g. `systemCommunicationApplications.update`),
- the query-row `create` / `update` / `delete` of a persisted query.

The CK methods keep their own role lists (`DeployableWorkload.SetChartVersion-1` / `Deploy-1` accept `WorkloadDeployment`
as well, AB#9894); the guard does not change them. A `WorkloadDeployment`-only client (the CD client) therefore deploys
through the methods and gets no generic write.

## Guarded types

| Listed type | Why |
|---|---|
| `DeployableWorkload` and every derived type (`Adapter`, `Application` with its `SecretDefaults`, `AdapterPool`, and every type another model derives from them) | chart name, chart version, values, `ReceivesClusterSecrets`, ingress, the `HelmRepository` and `Hosts` associations |
| `DeploymentSite` | the site a workload is installed on |
| `HelmRepositoryConfiguration` | repository URL and credentials the chart is pulled with |
| `ServiceAccountConfiguration` | client id, secret and issuer projected into an adapter's deploy (`DeploymentSiteService.AppendPipelineServiceAccountOverridesAsync` in the communication controller): an issuer set by an attacker would receive the client secret |

A write is judged on the type the caller names: a create on exactly that type, an update, a delete and each end of an
association edge also on the types derived from it, because a write that names a base type can hit a stored entity of a
derived type (same rule as the engine's `writeAccess`). Pipeline configuration types (MQTT, SFTP, SAP, ...) and runtime
state types (pipeline executions, statistics, triggers, lent pools) are not listed: they decide no deploy. The integration
test `EveryTypeWithDeployDecidingFields_IsGuarded` fails when a new type with chart, values, repository or issuer fields
is not covered.

Not judged: system sessions and in-process callers without a principal (blueprint seeds and installs, the communication
controller, the operator and platform services write through the engine, not through this API).

## Mode

| Key | Environment variable | Values |
|---|---|---|
| `CommunicationWriteAuthorization:Mode` | `OCTO_COMMUNICATIONWRITEAUTHORIZATION__MODE` | `LogOnly` (**default**, also when unset), `Enforce`; any other value means `Enforce` with a warning (fail closed) |

It is the same key as the communication controller's REST write policy (AB#10096), so one setting per cluster arms both
services; each service reads its own configuration. The value is read on every write, a change needs no restart.

- **LogOnly**: the write goes ahead. One warning per caller, type and operation every 10 minutes: `Generic update of
  'System.Communication/Application' in tenant <t> without a writer role would be refused when
  CommunicationWriteAuthorization:Mode is Enforce: subject <sub> / client <client_id>, required any of
  [CommunicationManagement,TenantManagement] (AB#10464)`. This line is the caller inventory a cluster is switched from.
- **Enforce**: nothing of the mutation is written. GraphQL error with `extensions.code` = `CommunicationManagementRequired`
  (the same code as the communication controller's REST 403) and a message that names the type and the roles, never the
  caller or a value.

## Metric

`octo.communication_write.decisions` (meter of `CkModelObservabilityMetrics`), counted for refusals and would-be refusals
only. Labels: `outcome` (`would_deny`, `denied`), `operation` (`create`, `update`, `delete`, `association`),
`principal_kind` (`user`, `service`). Never tenant, subject, client id, type or values.

## How it combines with the other gates

| Gate | Decides | Key |
|---|---|---|
| Scope gate (`MutationScopeListener`, [mutation-scope-enforce-plan.md](mutation-scope-enforce-plan.md)) | whether a token may mutate at all (`octo_api`) | `GraphQl:EnforceMutationScope` |
| Engine default writer rule (AB#10093, engine `docs/data-permissions.md`) | the broad floor: a type without an enforced data policy is written only by `TenantManagement`, `Development`, `DataModelManagement`, `CommunicationManagement` (plus model roles); also on `ImportRt`, MCP and adapter writes | `DataPermissions:DefaultWriters:Mode` |
| Engine `writeAccess` (AB#8574, [principal-kind.md](principal-kind.md)) | which principal kinds may write `DeployableWorkload` and `HelmRepositoryConfiguration` (pipeline sessions are refused) | CK model |
| **This guard** | the narrow rule for the deploy-deciding types: only `CommunicationManagement` or `TenantManagement` | `CommunicationWriteAuthorization:Mode` |

All of them must pass. While the scope gate is log-first, the guard still judges every authenticated caller by its roles.
Arm a cluster in this order: the scope gate, then this guard and the communication controller's write policy together,
after the LogOnly inventory shows no legitimate caller without a writer role.

## Legitimate generic writers (checked 2026-12-03)

| Writer | Path | Role it needs under Enforce |
|---|---|---|
| Refinery Studio, Integration section | typed/generic GraphQL | `CommunicationManagement` (or `TenantManagement`) |
| octo-cli `SetWorkloadResources`, MCP `WorkloadResourcesAccess` | typed `systemCommunicationAdapters/Applications.update` (sizing) | `CommunicationManagement`; without it the caller gets `CommunicationManagementRequired`, not a 500 |
| CD `ensure-ec-captcha-default.sh` (octo-mesh-deployment) | generic update of `Application.secretDefaults` with the `ci-deploy-<cluster>` client | `CommunicationManagement`: the client's own role or step is decided in AB#10048, before Enforce |
| Pipeline service accounts (mesh adapter `ApplyChanges` on these types) | GraphQL with the account's token | hold `CommunicationManagement` by provisioning |

## Known residuals

- `ImportRt` is judged by the engine's default writer rule only (AB#10093: the endpoint needs `DataModelManagement` or
  `TenantManagement`), so a `DataModelManagement` holder can still import workloads. The follow-up AB#10487 moves this
  guard into the engine as a per-model writer set, one rule for every path.
