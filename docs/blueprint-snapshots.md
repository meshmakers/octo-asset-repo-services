---
description: "Blueprint updates that save the values they overwrite: host switch, snapshot option, verdict, read endpoints and who sees what."
applies_to: ["**/Services/BlueprintBackup/**", "**/BlueprintSnapshotsController.cs", "**/BlueprintsController.cs", "**/BlueprintsMutation.cs", "**/BlueprintSnapshot*.cs"]
---

# Blueprint snapshots: the values an update overwrites

The engine can save what a blueprint update or install overwrites (`System/BlueprintBackup`) before the first change. What
is saved, the format and the causes why an update cannot be undone are described in
`octo-construction-kit-engine/docs/blueprints.md` ("Backup and Rollback"). This file describes the API around it.

There is no rollback command yet. An operator can read the old values; the way back is manual or a restore of the tenant.

## Switching it on

**Off by default in every environment.** With backups off, updates and installs behave as before: nothing is saved, reserved
or refused because of a backup, and preview, dry run and result name the cause `NoSnapshot`.

| Setting (section `BlueprintSnapshots`) | Environment variable | Default |
|---|---|---|
| `Enabled` | `OCTO_BLUEPRINTSNAPSHOTS__ENABLED` | `false` |
| `KeepPerBlueprint`: newest snapshots kept per blueprint and tenant; older ones are deleted after a successful update | `OCTO_BLUEPRINTSNAPSHOTS__KEEPPERBLUEPRINT` | `5` |
| `MaxTotalBytes`: largest snapshot | `OCTO_BLUEPRINTSNAPSHOTS__MAXTOTALBYTES` | `150000000` |
| `MaxDocumentBytes`: largest stored document (at most the default) | `OCTO_BLUEPRINTSNAPSHOTS__MAXDOCUMENTBYTES` | `15000000` |
| `LockMinutes`: after this time an update counts as crashed and the next one may run | `OCTO_BLUEPRINTSNAPSHOTS__LOCKMINUTES` | `30` |

An invalid value stops the start of the service.

Switch it on per installation, and only when

1. every service that reads runtime entities (bot, MCP, mesh adapter, reporting and others) runs an engine that withholds
   `SnapshotJson`; an older engine returns the saved values in an export, and
2. the engine contains the rule that a revived archived entity takes the values of the seed, so that the snapshot and the
   update follow the same rule.

Switching it off again keeps the snapshots. They stay readable until the blueprint is uninstalled or a later update with
backups on deletes them.

Not covered: blueprints the services apply themselves (`System.*` at start) and the blueprint a tenant create applies. They
never save a snapshot. A `System.*` blueprint that a caller applies again with `force`, or that an install raises as a
dependency, is an ordinary install and saves one.

## Requests

`updates/preview`, `updates/apply` and `apply` (REST) and `previewUpdate`, `applyUpdate` and `install` (GraphQL) take the
optional member `snapshot`:

| `snapshot` | Backups on | Backups off |
|---|---|---|
| not set | the operation stops when nothing can be saved | nothing is saved |
| `AllowWithout` | the operation tries to save and runs also when it cannot; the result then says `NoSnapshot` | nothing is saved |
| `Required` | as not set | `400` / `BAD_REQUEST` |

A client cannot switch backups on: older services of the installation could return the content.

An operation that stopped because of its backup answers `409` problem details (GraphQL: the error `code`) with `code`:

| Code | Meaning |
|---|---|
| `BLUEPRINT_UPDATE_RUNNING` | another update of the same blueprint runs on the tenant |
| `BLUEPRINT_SNAPSHOT_TOO_LARGE` | the snapshot is larger than the limit |
| `BLUEPRINT_SNAPSHOT_FAILED` | the values could not be read or saved |

`detail` says whether something was changed: normally nothing; when the snapshot could not be completed after the CK import,
the raised CK models stay and no entity was written.

## Verdict

Preview, dry run and update result carry `reversibility` (`isReversible`, `reasons` with `cause`, `subject`, `message`) and
`notRestorable` (attributes whose old value is not saved; identity only). The preview also has `snapshotError`, the result
`snapshotId`. An install lists `snapshots`, one per installed blueprint it changed. All members are additive.

A preview runs under the time limit of runtime queries. When only the planning of the backup exceeds it, the preview answers
with `snapshotError`; the update has no such limit and may still succeed, so repeat it without `AllowWithout` first.

## Reading

| Endpoint | Answer |
|---|---|
| `GET {tenantId}/v1/blueprints/snapshots?blueprintName=` | the snapshots, newest first, without entities |
| `GET {tenantId}/v1/blueprints/snapshots/{snapshotId}?skip=0&take=100` | one snapshot with a page of its entities (`take` at most 1000) |

Values are text as in the preview: scalars verbatim, records and lists as JSON.

**Invariant: a snapshot opens no way to a value the caller could not read before.**

- `DataModelManagementPolicy`: scope `octo_api` and the tenant role `DataModelManagement`, else `403`.
- The token must be issued for the tenant of the route, user and service tokens alike, else `403` with the code
  `TenantMismatch`. This holds also while the tenant gate of the service only logs (`FilesTenantGuard.FindMismatch`, the same
  check as for files). An operator who works on a child tenant uses a token exchanged into the child, as for every other call.
- Every value is judged when it is read. A value is withheld (`isWithheld`, no `before` and `written`) when the attribute is a
  Secret, is not readable outside a method, or is unknown to the installed CK models, also as a member of a record. So an
  attribute that became a Secret after the update is not shown either.
- The read filter of the caller's queries (data permissions, default reader rule) decides per CK type. An entity whose type
  the caller may not read in full shows only type, id and action (`isHidden`), and associations to such a type are left out.
  `isIncomplete` and `hiddenEntityCount` cover the whole snapshot, so a page never looks complete when it is not.
- The verdict names an archive (`ArchiveChange`) only to a caller who may read every archive type; others see the cause alone.
- A JSON text in an ordinary string attribute is shown to a caller who can read the attribute; the preview shortens it.
- Neither log nor error text contains saved values. Answers are not cached (`no-store`).
- There is no write endpoint, and GraphQL neither returns `snapshotJson` nor writes the type.

## Tests

`BlueprintSnapshotReaderTests` (what is withheld), `BlueprintSnapshotsControllerTests` (role, tenant, log, through the real
policies and tenant gate), `BlueprintsControllerSnapshotTests` and `BlueprintsMutationCkUpgradeBlockedTests` (option, codes,
verdict), `BlueprintSnapshotFlowTests` (update, secret, retention, other tenant, against MongoDB) and
`BlueprintSnapshotGraphQlTests` (generic reads and writes).
