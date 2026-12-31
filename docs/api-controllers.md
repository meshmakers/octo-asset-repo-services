---
description: REST controllers of the system and tenant APIs: tenants, features, models, blueprints, files, diagnostics, tenant delete and scratch tenants.
applies_to: **/SystemApi/**, **/TenantApi/**, **/Consumers/**, **/Diagnostics/**, **/DefaultConfigurationCreatorService.cs, **/ScratchTenantMarkerStore.cs
---

# API controllers and tenant management

## 3. API Controllers
Located in versioned API folders:

**System APIs** (`SystemApi/v1/Controllers/`):
- `DiagnosticsController.cs` - Health and diagnostics
- `BlueprintsController.cs` - Blueprint management
- `CkModelCatalogController.cs` - CK model catalog browsing, search, and cache refresh
- `TenantRegistryController.cs` - `POST system/v1/tenants/reconcile-registry?apply=false`: repairs the system tenant registry. Tenants that a parent lists in its own registry (visible in `GetTenants -r`) but that lack their system registry row (missing in `GetTenants -a`, so client mirror provisioning, token cleanup, CORS and health checks skip them) get the row inserted through the engine's `ISystemContext.ReconcileTenantRegistryAsync`, always with the system tenant as parent (a parent-local row is only a claim). **Dry run is the default**; rows are inserted, never deleted, and changed only to backfill the parent id of legacy rows; disagreeing rows and unreadable parent registries are returned as `conflicts`; idempotent. Runs in one admin transaction. Caller check `SystemAdministratorGuard` (`Security/`, shared with the orphan sweep and the `methodHandlers` query: system-tenant token, user tokens need `AdminPanelManagement`, else 403) plus `SystemAssetApiReadWritePolicy`. Report: `applied`, `walked`, `inserted[]`, `parentBackfilled[]` (platform rows without a parent id that no tenant's registry names, set to the system tenant), `alreadyPresent`, `conflicts[]` (with reason; also `unverified entry` for a database whose ownership marker does not name the tenant, `unconfirmed parent` for a legacy row another tenant's registry claims, `unproven parent claim` for a restored tenant that a non-system parent's registry claims (an operator re-parents it by hand after confirming the parent, see the engine's `docs/tenant-registry-and-clients.md`), `ambiguous claim` when two parent registries name the same missing tenant or two missing ids the same database (nothing is inserted for it), `unregistered parent` for a missing tenant whose only claiming parent stayed unregistered, `duplicate platform row` for an id the platform registry holds several rows for, and `incomplete walk` for every missing tenant of a run in which a registry could not be read: nothing is inserted and no parent id backfilled then), `summary`. Needs an engine release that contains `ReconcileTenantRegistryAsync` (octo-construction-kit-engine-mongodb PR 172). Runbook: dry run, review inserts and conflicts, then `apply=true`, then re-run the client mirror backfill; for every `unproven parent claim` an operator confirms the real parent and re-parents the platform row by hand (until then the tenant is reachable from the system tenant only; steps in the engine's `docs/tenant-registry-and-clients.md`).
- `FilesOrphanSweepController.cs` - `POST system/v1/files/orphan-sweep/{tenantId}?remove=false&gracePeriodMinutes=1440`: finds (dry run, the default) and removes (`remove=true`) orphaned GridFS bytes of linked binaries with the engine's `GridFsOrphanSweeper`; caller check `SystemAdministratorGuard` (shared with `reconcile-registry`: system-tenant token, user tokens need `AdminPanelManagement`, otherwise 403) plus `SystemAssetApiReadWritePolicy`; grace period default 24 h, minimum 10 min (400 below); returns a count report, logs counts only (see `docs/gridfs-orphan-sweep.md`)

**A route tenant that does not exist.** A tenant-scoped action that resolves a tenant that was never created, or was
deleted, gets the bare `TenantException` with `IsTenantNotFound`. The tenant gate of octo-common-services maps it to its
contract (404 for a caller of that tenant, 403 for any other caller) once it leaves the action; the controllers do not map
it themselves. So the catch-all of every `ModelsController` action and of `LargeBinariesController.Get` lets it pass
(`catch (Exception ex) when (ex is not TenantException { IsTenantNotFound: true })`); before, they answered 500 with
`InternalServerErrorDto`. `Models/{modelName}/MigrationHistory` resolves the tenant before it reads the history, because
the migration service answers an empty history (200) for a tenant it cannot find. `BlueprintsController` catches `PersistenceException` (the base of `TenantException`) before its
catch-all and answers 400, unchanged. `Models/ExportRtByQuery`, `ExportRtByDeepGraph` and `ImportRt` only enqueue a job:
they ask the tenant registry first (`ISystemContext.IsTenantRegisteredAsync`, no tenant context and no CK model import) and
throw the tenant-not-found before a file is cached or a job is sent. Their own 400 and 401 answers come before that check.
Tests: `TenantNotFoundGatePipelineTests` (real gate and route constraint, real controllers).

**Tenant APIs** (`TenantApi/v1/Controllers/`):
- `TenantsController.cs` - Tenant management. `GET {tenantId}/v1/tenants` returns **only the child tenants** of the current tenant; `GET {tenantId}/v1/tenants/self` returns the current (own) tenant, including its `Database`. Keeping the two apart is deliberate: an earlier version had injected the own tenant into the *list* as a virtual index 0, which made every list-row action (`Detach`, `Delete` in the Refinery Studio context menu) offer itself on the tenant the operator was signed into — an operation the API must never expose. The own tenant is only resolvable server-side (its `Database` comes from the request's `ITenantContext`; the registry entry describing a tenant lives in its **parent's** database and in the system database, never in its own), which is why `self` exists at all instead of the frontend deriving it. `self` needs no extra tenant check beyond its `TenantAssetApiReadOnlyPolicy`: it sits under the `{tenantId:tenantId}` prefix, so `TenantAuthorizationMiddleware` already 403s a user token whose `tenant_id` claim does not match the route (client-credentials tokens are exempt there by design). Child tenants come back in the underlying query's default order — the endpoint imposes **no explicit sort**, so cross-page ordering is only as stable as that default (`GetChildTenantsAsync` in the engine exposes no sort parameter). **Roles.** The reads are scope-only. The administrative actions `Post` (create), `Attach`, `Detach`, `Move`, `Clear`, `Delete`, `ReRunSetup`, `ClearCache` and `RecomputeDisplayNames` carry `TenantAdministrationPolicy` (`AssetRepositoryAuthorizationPolicies`): full-access scope **plus the tenant role `TenantManagement`** in the caller's token (one `role` claim per role; both the raw `role` and the inbound-mapped `ClaimTypes.Role` spelling are probed); a caller without the role gets 403. The Studio's route guard stays as UX only. octo-cli `CreateTenant`, `ClearCache` and `RecomputeDisplayNames` (and the MCP `clear_tenant_cache`) therefore need `TenantManagement`; the following `ProvisionCurrentUser` is the identity service's admin-provisioning endpoint, which accepts `TenantManagement` or `UserManagement`. Tests: `TenantAdministrationAuthorizationTests` (per action: no role = refused, role = allowed, other roles refused, production policy registration). A new tenant-administration action must carry `TenantAdministrationPolicy` and a negative test. The policy is defined centrally (`AddTenantRolePolicy` and `AddOctoTenantRoleAuthorization()` of octo-common-services) and also guards the Stream Data `enable`/`disable` toggles (`StreamDataToggleAuthorizationTests`); the 403 carries the reason.

  **Default database name and the tenant-database prefix.** `Post` takes `databaseName` as optional: without it
  the controller derives `TenantDatabaseNames.DeriveDefault(System:TenantDatabasePrefix, childTenantId)` (engine-mongodb),
  i.e. the tenant id, prefixed when the instance has a prefix. An explicit name is passed on unchanged; with a prefix
  configured the engine's namespace gate refuses a create or attach whose name lacks it with the generic
  `Database name '<x>' is not available.` (409, reason only in the log). The prefix comes from the bound `System` section
  (`IOptions<OctoSystemConfiguration>`), no own setting here. Tests: `TenantsControllerTests.Post_WithoutADatabaseName_*`,
  `Post_WithADatabaseName_PassesItOnUnchanged_EvenWithAPrefix`, `Post_WhenTheEngineRefusesTheName_AnswersTheGenericConflict`.

  **Ownership is settled before the platform-global stores are read.** The tenant lifecycle
  store knows *every* tenant on the platform, so any endpoint that answers based on its contents leaks
  the state of tenants outside the caller's subtree. `GetLifecycle` and `Delete` therefore both check
  `IsChildTenantExistingAsync` **first** and 404 otherwise — the same idiom `Get(id)` already used —
  and only then consult the store. `GetLifecycle` without that gate defeated the whole point of the
  engine's reason-free conflicts: a caller took the deliberately vague *"Tenant ID is already in use"*
  from `Post` and then read the colliding tenant's database name, last error and lease owner from here.

  **Only registry-confirmed children.** Since the engine checks every child row against the platform registry
  (same id, same database, the caller as parent), `IsChildTenantExistingAsync`, `TryGetChildTenantAsync`,
  `TryGetChildTenantContextAsync` and the listings ignore a row of the caller's own registry that the platform
  registry does not confirm: a forged row naming another tenant's database or a database registered to nobody, a
  tenant that lost its platform row, a legacy platform row without a parent id. `Get(id)`, `Detach`, `Delete`,
  `GetLifecycle`, `RecomputeDisplayNames`, `ReRunSetup` and `ClearCache` answer 404 for them; the listings leave them
  out; `Clear` answers 400 (the engine refuses before any event). The probe of `Delete` runs **before** the lifecycle
  store, the capability read and the tombstone: a tombstone that named a database no tenant claims would let the
  settle sweep drop it.

  **A stale child entry is removed, never deleted through.** Before the ownership probe (it touches only the
  caller's own registry, and the strict probe would refuse the stale row),
  `Delete` calls the engine's `RemoveStaleChildTenantEntryAsync`: when the caller's registry still lists a
  tenant that is not registered as its child any more (deleted from the system tenant before the engine
  cleaned the parent row, or its id now used below another parent or on another database), only that row
  goes and the answer is 200 — no lifecycle tombstone, no events, no database drop, no scratch-marker or
  setup-retry cleanup, no capability read, because all of those are keyed by the tenant id or database name
  and would hit the tenant that uses them today. Before the fix this path answered 500 or, with a reused
  id/database, dropped the other tenant's database. Needs the engine release with
  `ITenantContext.RemoveStaleChildTenantEntryAsync`. Detection of stale rows per cluster (read-only):
  `octo-cli -c ReconcileTenantRegistry` dry run, conflicts whose reason starts with `stale entry`.
  Tests: `TenantsControllerTests.Delete_OfAStaleEntry_*`.

  **Conflicts are the engine's two generic messages, verbatim.** `Post`'s in-flight-deletion guard
  reuses `TenantException.TenantIdNotAvailable(...).Message` rather than naming the lifecycle state,
  because it queries the store globally. `Delete`'s "still being created" guard may state its reason —
  ownership is already established at that point — and must, since *"already in use"* is nonsense as
  the answer to a delete. `Attach` maps `TenantException.IsConflict` to **409** and the namespace
  gate's format-validation `ArgumentException` to **400**, exactly like `Post`; it used to return
  400 for the identical conflict because `TenantException` derives from `PersistenceException`, and
  500 for the identical invalid input because nothing caught the `ArgumentException`.

  **`Delete` ends with a settle tombstone, not a clean slate.** Events and setups already
  in flight across the platform (queued `PosUpdateTenant` echoes, setups whose tenant resolve predates
  the registry commit) can re-seed `tenant_setup_retry` rows and lazily re-create the dropped database
  as an empty `CkModel`+`SysLock` shell — and the create path never reclaims such a
  leftover, so it would permanently block its own database name. The delete therefore clears the retry
  rows, then **upserts** the `Deleting` tombstone via `EnsureDeletingAsync` (covering legacy tenants
  without a lifecycle record, recording the database name, restamping the settle clock at the drop)
  and returns with the tombstone in place. The Standardized reconciler's **settle sweep**
  (`ReconcileDeletingTenantsAsync` in octo-common-services; active only where the lifecycle store is
  wired, i.e. here) completes the delete ~90–120 s later: it re-drops a resurrected shell (never a
  database another tenant has legitimately claimed), clears re-seeded retry rows, and removes the
  tombstone. Until then a re-create of the tenant id answers a retryable 409 via the `Deleting` guard.
  A **failed** delete also leaves its tombstone — the sweep arbitrates: tenant still fully registered
  → tombstone rollback (the delete died before its metadata commit); registry entry gone → the delete
  is completed, including the drop. Crashed deletes therefore converge in both directions instead of
  leaving operator-only orphans. During the settle window the tombstone is load-bearing, so every
  route that could corrode or bypass it is guarded: `Post` **and** `Attach` answer the generic 409
  while it stands, `rerunSetup` refuses it (`RequeueForReconcileAsync` returns null for Deleting), no
  lifecycle writer other than the delete/sweep can leave the Deleting state, and the engine's restore
  refuses a target tenant id or database name that a Deleting tombstone still holds.

  **`Move` re-parents a tenant and keeps all its data.** `POST {tenantId}/v1/tenants/move?childTenantId=&newParentTenantId=&dryRun=false` (`TenantAdministrationPolicy`; octo-cli `MoveTenant`). The route tenant must administer both the tenant's current parent and the new parent: each is the route tenant itself or one of its registered children (the system tenant administers every tenant); a tenant outside that reach and one that does not exist get the same 403 `TenantManagementRequired` (no existence oracle). The controller runs the engine's `MoveChildTenantAsync` as a dry run first (every engine check, reach included), then the scratch rule (below), then the client mirror rule (next paragraph), then the real move, which checks again in its own transaction: the platform registry row, the old parent's child row and the new parent's child row change together; the tenant's database, capabilities, adapters and clients are not touched, so the move works while capabilities are enabled (unlike `Delete` and `Detach`). `dryRun=true` writes nothing. The answer `TenantMoveResultDto` (octo-sdk) lists the registry changes, former ancestors, moved tenants (the tenant and its descendants) and the identity providers and mirrored clients of the moved tenants that name a former ancestor, each with its effect (the move does not change them: `TenantMoveReport`; a mirrored client whose former ancestor no longer tracks it stays as an ordinary client of its tenant). Refusals are problem details with `code` (`TenantMoveProblemCodes`), `message` and `step`: 400 `TenantMoveSystemTenant`, `TenantMoveTargetIsTenant`; 403 `TenantManagementRequired`; 404 `TenantMoveTenantNotFound`, `TenantMoveNewParentNotFound` (system tenant only); 409 `TenantMoveCycle`, `TenantMoveAlreadyChild`, `TenantMoveOwnedByAnotherInstance`, `TenantMoveScratchTenant`, `TenantMoveMirroredClientsTracked`, `TenantMoveConcurrentChange`; 500 `TenantMoveFailed`, `TenantMoveOutcomeUnknown` (the commit may have applied: check the registry before retrying). Known limitation: the scratch rule is checked against the dry-run plan only; the real move does not re-check it. Tests: `TenantsControllerMoveTests`, `TenantAdministrationAuthorizationTests`, `TenantMoveReportTests` (integration).

  **Client mirrors of a former ancestor block the move.** A former ancestor is a tenant that is an ancestor of the tenant before the move and not after it (`TenantMovePlan.FormerAncestors`; the system tenant and a common ancestor never are). Before any write the controller reads the `System.Identity/ClientMirror` rows of every former ancestor (admin repository; `TenantMoveReport.FindTrackedMirrorsAsync`) - the rows identity's mirror sync and reconciliation work from - and keeps those whose `ChildTenantId` is a moved tenant (the tenant or a descendant). Any such row refuses the move: 409 `TenantMoveMirroredClientsTracked`, the message names each mirror and `mirrors` lists them (`clientId`, `trackingTenantId`, `tenantId`). Reason: identity's reconciliation has no subtree check, so after the move the former ancestor would keep syncing the mirror and re-create it when deleted in the child, while its unprovision is refused outside its subtree - it would keep its access. The admin unprovisions each first in a context of the tracking tenant (`UnprovisionClientFromTenant -id <clientId> -ctid <tenantId>`) and moves again. A tracked mirror whose client was already deleted in the child blocks too (the reconciliation would re-create it). With `dryRun=true` the answer lists them in `trackedMirrors` (status 200, the summary says the move would be refused). An ancestor whose tracking rows cannot be read refuses the move (500 `TenantMoveFailed`, step `check`, fail-closed); an ancestor whose CK models do not know `ClientMirror` tracks none. Known limitation: the check runs before the engine's transaction; a mirror provisioned by a former ancestor into a moved tenant between the check and the commit is not seen (identity's provisioning refuses a child outside the parent's subtree once the move is committed, `EnsureChildInParentSubtreeAsync`, subject to its subtree cache).

  **`Delete` and `Detach` refuse while a capability is still enabled.** Stream Data,
  Communication, Reporting and AI Services own state outside the tenant database — CrateDB archives,
  adapters and pools, report storage, AI configuration — that a plain metadata delete/detach would
  orphan in the cluster. Both endpoints therefore answer **409** while any of the four enabled flags is
  set, naming exactly the enabled capabilities, their octo-cli disable verbs (which act on the tenant of
  the active context — there is no tenant argument), the Studio alternative where one exists (not for
  AI), and the advice to `Dump` first if the data is still needed. The flags are the
  `RtTenantConfiguration` documents in the **child's own database**, read through
  `ITenantCapabilityStateReader` from octo-common-services; a missing key and a kept `false` flag both
  mean disabled (Communication/Reporting/AI delete the key on Disable, Stream Data keeps it). The guard
  sits at a fixed place in the order of checks: **after** the ownership probe (the read resolves the
  child and opens its database, which for a foreign tenant would be the existence oracle this check closes),
  on `Delete` **after** the `Creating` guard (resolving a half-built tenant runs the CK auto-imports on
  it) and **before** `MarkDeletingAsync` (a refused delete must not tombstone the tenant id for the
  settle window). A read failure answers 500 and writes nothing — an unreadable state is never
  "disabled" — and there is deliberately no force flag. The guard lives in the controller only, so
  `Dump` (bot-services, `ISystemContext.BackupTenantAsync`) is untouched and works regardless of
  capability state. `Detach` gained the pieces it was missing for this: the ownership probe (foreign
  ids answer the reason-free 404 instead of the engine's 400 naming the tenant), a declared 409, and
  the `TenantException.IsConflict → 409` / `IsTenantNotFound → 404` split — its `PersistenceException`
  branch used to swallow both into 400, the defect `Attach` had before.

  `ReRunSetup` and `ClearCache` act only on the caller's own tenant, a registry-confirmed child, or (from the
  system tenant) any tenant; anything else answers 404 without a requeue or an event. Known limit: a child
  tenant's administrator may still re-open its own provisioning, which puts it back to `Creating` and makes the
  parent's `Delete` answer 409 until the reconciler finishes. `Clear` has no
  lifecycle guard or capability guard (the engine refuses unconfirmed rows), and `Detach` (unlike `Delete`) still has
  no `Creating`/`Deleting` lifecycle guard — both are outside the capability guard.

  **Stream Data.** `StreamDataController.Disable` maps the engine's
  `StreamDataDisableBlockedException` (thrown by `TenantContext.DisableStreamDataAsync` while any archive
  of the tenant is still `Activated`) to **409** with an `OperationFailedErrorDto`: the engine names the
  archives, the controller appends the remediation (`DisableArchive` / `DeleteArchive`, Studio
  **Repository > Archives**, retry `DisableStreamData`); other `StreamDataException`s and
  `ConfigurationException`s stay 400, anything else propagates. `Delete` passes `dropStreamData: true`
  to the engine's `DeleteChildTenantMetadataAsync`, so the CrateDB tables of the tenant's own archives
  (collected before the record is deleted; never "everything in the schema" — tenants whose ids differ
  only in `-`/`_` share a CrateDB schema) go with the database — best-effort, gated on
  `StreamData:Enabled`. Engine `Clear` does the same; a restore over an existing tenant, the
  create-rollback and the settle sweep only swap/re-drop the database and keep the tables; `Detach`
  keeps everything. `Clear` therefore drops the tables of Activated archives without refusing (no guard
  of its own, see above). With CrateDB unreachable the drop of a tenant with archives blocks for up to
  ~2 min in the CrateDB resilience pipeline before logging the error — the delete still succeeds.
- `FeaturesController.cs` - `GET {tenantId}/v1/features/status`: aggregate enabled-state of the four capabilities the delete/detach guard evaluates, read through the same `ITenantCapabilityStateReader` — one state source for the Studio's Tenant Features panel and the guard, so they never disagree. Stream Data additionally carries the instance-level `StreamData:Enabled` flag. Whether Reporting/AI are installed at all is NOT answered here — that comes from the `_configuration` discovery document (empty URL = not installed). Read failures propagate as 500 (an unreadable state must never render as "disabled"). Replaces the former `GET streamdata/status`.
- `ModelsController.cs` - Construction kit and runtime model import/export (includes `ImportFromCatalog` endpoint). `GET IndexStates` lists the declared indexes of the tenant that are applied, failed or missing (`docs/index-states.md`).
- `LargeBinariesController.cs` - Binary file download. Falls back to magic-byte sniffing via `BinaryContentTypeDetector` when the stored `ContentType` is missing or `application/octet-stream` (legacy data uploaded before detection existed). For non-seekable source streams the head bytes are re-prepended via `PrependedReadStream`.
- `FilesController.cs` - **Platform file system bytes API**, `{tenantId}/v1/files`. See `docs/platform-file-system.md`.
- `DiagnosticsController.cs` - Per-tenant diagnostics.
  - `GET slow-mongo-queries` returns the recent in-memory `SlowQueriesBuffer` entries filtered by `Database == tenantId`; backs the Refinery Studio Diagnostics → Slow Queries page.
  - `GET index-usage` runs MongoDB's `$indexStats` across every non-system collection in the tenant's database, classifies each index as `builtin` / `unused` / `lowUsage` / `used`, and orders Unused first then LowUsage. Query params: `minAgeDays` (default 7), `lowUsageOps` (default 10), `includeUsed` (default false — Builtin/Used are filtered out unless explicitly requested). Delegates to `IIndexUsageService` from the engine; tenant resolution happens inside the service via `ISystemContext`. Backs the Refinery Studio Diagnostics → Index Usage page.

## Tenant create with a blueprint

`POST {tenantId}/v1/tenants?childTenantId=..&blueprintId=<Name>-<version>` (octo-cli `Create -b`) creates the child and
applies a catalog blueprint to it in one request, in this order:

1. The blueprint must exist in a registered catalog (`ICreateTimeBlueprintApplier.ExistsAsync`); otherwise `400`
   `Blueprint application failed: ... no tenant was created`, nothing is written.
2. The tenant is created and **committed without the blueprint**. The platform's services hear of a new tenant only after
   the commit and set it up then; the identity service seeds the roles and groups (`System.Identity.Bootstrap`).
3. The request waits until the **base blueprints** are installed in the new tenant (`CreateTimeBlueprintApplier`,
   options section `TenantCreateBlueprint`: `BaseBlueprintNames`, empty means `["System.Identity.Bootstrap"]`, configured names replace it;
   `BaseBlueprintWait`, default 30 s; `PollInterval`, default 1 s). A blueprint that assigns those roles (System.Ai.Starter
   gives its builder client `DataModelManagement` and `CommunicationManagement`) needs them; the engine refuses an
   identity edge to a missing target (message 175, documented in the blueprint docs of octo-construction-kit-engine).
4. The blueprint is applied (`IBlueprintService.ApplyBlueprintAsync`, no runtime query time limit). Success: `204`.

The wait plus the apply stay below the ingress timeout (60 s). When the base blueprints are not installed in time the
answer is `503` (retry later); when the wait or the apply fails it is `400` with the error messages. In each case the
tenant **this request created** is deleted again through the same path as `DELETE` (`DeleteChildTenantCoreAsync`:
tombstone, metadata, database, scratch marker, setup retries; the capability and `Creating` guards of `DELETE` are
skipped for the seconds-old tenant), so no half-set-up tenant is left; its id is free once the deletion has settled. Should that delete fail, the answer says so, and the tenant keeps its scratch marker.
A create of a taken id fails before the blueprint step (`409`) and never deletes the existing tenant. The steps after the
commit ignore the request's cancellation, so a client that gives up does not leave the tenant between them. A create
without `blueprintId` does not wait at all; the MCP starter path (create, then install in a later call) is unchanged.
Tests: `TenantsControllerTests` (`Post_WithBlueprint_*`, `Post_WithoutBlueprint_*`), `CreateTimeBlueprintOrderTests`.

## Scratch tenants

`POST {tenantId}/v1/tenants?childTenantId=..&databaseName=..&scratch=true` creates a child as a **scratch tenant**: the creating
client-credentials client of the direct parent becomes administrator (`TenantOwners`) of it, so an agent can work in the tenant and clean
it up without a human login (identity side: octo-identity-services `CLAUDE.md`, "Scratch tenants").

- Accepted only for a token that is a client-credentials token (no `sub`) with a `client_id`, issued for **the route tenant itself** (the direct
  parent), and the role `TenantManagement` (the endpoint's `TenantAdministrationPolicy`). Anything else: `403` with the reason, nothing written.
  The decision is `ScratchTenantMarker.TryCreateForCaller` (octo-sdk).
- The `ScratchTenantMarker` (creator client, parent, time) is written to the system tenant configuration **before** `CreateChildTenantAsync`
  (identity sets the tenant up on `PosCreateTenant` and must find it then) and taken back when the create fails by a **compare-and-delete**
  (`DeleteIfMatchesAsync`: only the exact marker this request wrote - creator client and creation time - so a parallel request for the same tenant id
  keeps its own; a create of a taken id answers the generic conflict and leaves the existing marker alone). A create without the flag clears a
  stale marker of an id that is gone; `Attach` does the same; `Delete` and `Detach` remove the marker with the tenant. `IScratchTenantMarkerStore`.
- `Move` refuses a scratch tenant whose marker names its current parent (409 `TenantMoveScratchTenant`): a move would orphan the creator's `TenantOwners` grant; delete it and create a new tenant under the new parent instead.
- `GET tenants/all` carries the `parentTenantId` of every tenant as its registry row names it (a tenant directly
  below the system tenant names the system tenant; a row without a parent leaves it empty), the same field
  `GET tenants/descendants` fills from its walk. Tests: `TenantsControllerTests.GetAll_ShowsTheParentOfEveryNestedTenant*`,
  `GetAll_LeavesTheParentEmpty_ForATenantWithoutParent`.
- `GET tenants`, `GET tenants/{id}` and `GET tenants/descendants` carry `isScratch`, `scratchCreatorClientId`, `scratchCreatedAtUtc` and
  `scratchAccessRevoked` on the tenant DTO (not `tenants/all`: it would read one marker per tenant of the installation).
- Tests: `TenantsControllerTests` (user token, token of another tenant, no tenant / no client, creator recorded before the create, taken id, failed
  create, plain create, delete / detach / attach, listing and details).
