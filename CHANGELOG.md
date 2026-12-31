# Changelog

## Unreleased

- AB#5373 New: an operator sees which index a CK type declares exists, failed or is missing. GraphQL
  `CkType.declaredIndexes` returns name, kind, fields, unique, state, error text and time; `GET
  {tenantId}/v1/Models/IndexStates` returns the same for a whole tenant in one call, filtered by `modelName`, `ckTypeId` and
  `state`, with counts for scripts. `LibraryStatus` has the new optional members `failedIndexCount` and `missingIndexCount`
  per installed model, null instead of 0 when not every index could be checked; model state, `needsAction` and `isBlocked`
  do not change. An index is missing also when no state was ever recorded. Error texts hold no entity values, for every
  caller. Needs the `octo-construction-kit-engine-mongodb` version with `ITenantContext.GetIndexStatesAsync`. Docs:
  `docs/index-states.md`.
- AB#11302 New: a blueprint update or install can save the values it overwrites before its first change. **Off by default
  in every environment**; switched on per installation with `OCTO_BLUEPRINTSNAPSHOTS__ENABLED=true`, only when every
  service that reads runtime entities runs an engine that withholds the content (`docs/blueprint-snapshots.md`). With
  backups off nothing changes for updates and installs. Preview, dry run and update result (REST and GraphQL) carry the
  verdict `reversibility` with one reason per cause, `notRestorable` and `snapshotError` / `snapshotId`; an install lists
  `snapshots`. New optional request member `snapshot` (`Required`, `AllowWithout`): with `AllowWithout` the operation runs
  also when nothing can be saved, and the result says so. With backups on, an operation that cannot save the values, or
  meets another running update of the blueprint, answers `409` with the code `BLUEPRINT_SNAPSHOT_FAILED`,
  `BLUEPRINT_SNAPSHOT_TOO_LARGE` or `BLUEPRINT_UPDATE_RUNNING`. New read endpoints `GET blueprints/snapshots` and
  `GET blueprints/snapshots/{snapshotId}` (role `DataModelManagement`, token of the tenant): secrets are only named, and
  entities of a type the caller may not read are hidden and mark the answer as incomplete. The newest 5 snapshots per
  blueprint are kept (`OCTO_BLUEPRINTSNAPSHOTS__KEEPPERBLUEPRINT`).
- AB#11250 Fix (results change): `aggregations` of a stored query (`runtimeQuery(rtId) { items { aggregations } }`) now
  uses the same set of entities as its `rows`. Before, it ignored the stored field filters and the stored
  `navigationFilterMode` and aggregated - and loaded - every entity of the CK type. **Visible effect:** for a stored
  query with field filters, counts, sums, minimum, maximum, average and groups of `aggregations` now cover the filtered
  entities only; a query with a column over an N association also counts the entities without an association, as
  `rows` shows them; the stored `navigationFilterMode` applies to navigation columns; and with
  `aggregations(first: n)` the statistics (sum, minimum, maximum, average) cover the first n entities in the stored sort
  order, while `count` is the number of all filtered entities, so sum divided by `count` is not the average (existing
  behaviour of `count`, changes with AB#11255). Unchanged are the `aggregations` of a stored query without filters,
  navigation columns and a sorted page, the `rows` of every stored query, and the MeshBoard, Studio, Office, MCP, report
  and pipeline readers (none selects this field). A stored filter on a Secret attribute is
  refused for `aggregations` as it is for `rows`. A filter without a match yields count and sum 0 and `null` for
  minimum, maximum and average, also in the `rows` of an aggregation query, which failed before. No schema change. Needs
  octo-construction-kit-engine with AB#11250. Known gap of `rows` and therefore of `aggregations`:
  stored text search, attribute search and association (`::`) filters are not evaluated (AB#11299).
- AB#11257 Fix: `aggregation` and `fieldAggregations` of a typed navigation inside an entity (for example
  `children(ckTypeIds: [...], aggregations: {...}) { aggregation { count } }`) return the value of each parent's page
  instead of `null`. The bounds of AB#8917 apply as before (`ASSET1009` in `Enforce`, warning and metric in `Warn`). Known
  gap: the generic connections `associations(...)` and `associations { targets(...) }` accept `aggregations` but have no
  field in the schema that returns the result (AB#11307); for `direction: ANY` the engine computes none (AB#11301).
- AB#11227 Fix (breaking with the default reader rule in Enforce): the GraphQL read surfaces outside the query filter
  honour the engine's default reader rule (AB#10501). `DataPermissionStreamGuard` judges the caller with the read filter
  the queries use: a `…Events` subscription or a stream-data read of a type the caller cannot fully read (no role of
  the type's reader set, or a type derived from it denied) is refused with `FORBIDDEN`; before, the guard judged only
  the data-policy table and let every caller through on a tenant without policies. The subscription also passes the
  caller's session to the repository (`WatchRtEntitiesAsync(IOctoSession, …)`), which judges it once more.
  `FileSystemBaselineDataPermissionResolver` passes the engine's `DefaultReadPolicy` through. GraphQL queries (typed and
  generic) carry the rule through the engine filter; tests with a role-less client, an unrelated role and a reader role
  for each path. Needs octo-construction-kit-engine-mongodb with AB#11227.
  Three more read paths judged only the data-policy table and now follow the caller's read filter too:
  `runtime.documentAuditTrail` reads the document with the caller's own session (a document the caller cannot read
  answers an empty list); the `LargeBinaries` download answers 404 when the filter hides the owning entity's type; a
  static `Read` method of a type the filter hides from the caller in full is `NotVisible`. Since the point read by id
  applies the caller's read filter (engine-mongodb AB#11227), the update checks read the stored entity raw: record-member
  preservation of an entity update and of a query-row update, and the stored-query write guard, so a caller who may
  write but not read an entity keeps its stored Hidden and ReadOnly members.

- AB#8917 New: aggregations at the GraphQL API are bounded (Feature AB#10603). Two new keys of the `RuntimeQueryGuard`
  section: `MaxAggregationEntityCount` (default 10000; `OCTO_RUNTIMEQUERYGUARD__MAXAGGREGATIONENTITYCOUNT`) bounds the
  entities one aggregation loads, `MaxGroups` (default 1000; `OCTO_RUNTIMEQUERYGUARD__MAXGROUPS`) the groups of a
  grouping. They apply to the rows of stored and transient (grouping) aggregation queries and to `aggregation` /
  `fieldAggregations` of entity and association connections, for every resolver, data loader and nested connection of
  a request (the engine bound of engine-mongodb AB#8917, set per request by the document executor). Mode `Warn`
  (default): the query runs unchanged, a warning and the metric `octo.asset.runtime_query.aggregation_above_limit`
  record it. Mode `Enforce`: refused with the new GraphQL code `ASSET1009` (`parameters`: `ckTypeId`, `limitKind`,
  `limit`, `setting`; the entity load stops after limit + 1 documents). Mode `Off`: unchanged. Results below the limits
  are unchanged. Needs octo-construction-kit-engine-mongodb with AB#8917.

- AB#11212 Fix: the fields of a transient or persisted query (`rows`, `aggregations` and every alias of them) each read
  with their own query options. They shared one mutable `RtEntityQueryOptions`, so the field that resolved first left
  its aggregation specs, attribute selection, navigation filter mode or field filters in the next field's read: `rows`
  next to an `aggregations` of a large attribute read that attribute for every row, and an aliased persisted `rows`
  inherited its sibling's `fieldFilter`. The parent now keeps the query's arguments
  (`ResolveConnectionContextExtensions.ReadQueryOptionsArguments`) or definition, and every field builds its own options
  from them. Same results and the same number of reads for a request without siblings; no schema change.
- AB#11230 Fix: `Models/ExportRtByQuery` and `ExportRtByDeepGraph` answer a tenant that does not exist with the tenant
  gate's 404 (caller of that tenant) / 403 (other caller) instead of 200 with the id of a job that then fails. They and
  `ImportRt` check the tenant registry before they cache a file or enqueue a job; existing tenants are unaffected
  (`docs/api-controllers.md`).
- AB#11139 Fix: a GraphQL request on a tenant that is deleted after its user context was built and before its schema was
  built (no cached schema) answers with the tenant gate's contract - 404 for a caller of that tenant, 403 for any other
  caller - instead of an unhandled 500. `TenantDocumentExecutor` throws the tenant-not-found that `SchemaCreationFailed`
  wraps as it is; other schema build failures are unchanged (`docs/architecture.md`).
- AB#11140 Fix: `Models/*` REST actions and `LargeBinaries` `GET` answer a tenant that does not exist (never created or
  deleted) with the tenant gate's 404 (caller of that tenant) / 403 (other caller) instead of 500 with
  `InternalServerErrorDto`; their catch-alls let the tenant-not-found pass to the gate. `Models/{modelName}/MigrationHistory`
  answers the same 404/403 instead of 200 with an empty history (`docs/api-controllers.md`).
- AB#10604 New: GraphQL runtime-entity queries read only the attributes their selection set asks for. The new
  `AttributeSelectionMapper` (`GraphQL/Utils`) maps the selection of `items`, `nodes` and `edges.node` - with aliases,
  named fragments and inline fragments, for every object type of a union or interface - to the engine's attribute
  selection (`RtEntityQueryOptions.SelectAttributes`, AB#8902): a typed attribute field through its CK attribute
  metadata, the generic `attributes(attributeNames: [...])` through the names it lists. Applied to the typed and generic
  entity lists, `runtime.byInterface`, the typed and generic navigations (direct and indirect) and the `rows` of
  persisted and transient queries (their column and group-by paths, only when every column, group-by, filter, search
  and sort path is a plain root attribute or system field of the queried type). Fail open: a selection the mapper cannot
  resolve exactly - the generic `attributes` without `attributeNames`, a field it does not know, a query row path with a
  navigation (`->`), an association meta path (`::`), a record sub-path or an index - reads every attribute as before. Same fields, same results, no schema change; mutations,
  the file system, CK library status, the CK method access check and the stream-data anchor columns read unprojected.
  Docs: `octo-documentation` GraphQL projection note.
- AB#10753 Fix: a nested association connection whose `after` cursor lies at or past a parent's total answers an empty
  page for that parent (`items` empty, its own `totalCount`, `hasNextPage`/`hasPreviousPage` false, cursors null), as a
  parent without items and as the count-only form, instead of a null connection with `INCOMPLETE_SLICE`. A list that
  pages the nested connections of its items with one shared cursor failed for every smaller parent. Affected and fixed:
  `RtEntityGenericAssociationType` `definitions` and `targets` (direct and `includeIndirect`), `RtEntityAssociationType`
  (typed navigations such as `children`), `RtEntityDtoType` typed association fields and generic `associations` of a
  typed entity (direct and indirect) - all through `ConnectionUtils.ToNestedOctoConnection`. Unchanged on purpose:
  top-level connections (`CkQuery` lists, `CkModelDtoType` lists, `runtimeEntities` and typed entity lists, `rows` of
  persisted and transient queries incl. grouping aggregations, stream data `rows`) keep answering a page out of range
  with `INCOMPLETE_SLICE`, the signal the frontend list views reset to page 1 on; a slice that misses items inside the
  total still fails everywhere. Docs: `docs/runtime-query-guard.md` "How to page and count".
- AB#10950 Fix: the CK import pre-check consumer serves the classic command address the bot sends to
  (`MigratesLegacyCommand`); as a plain shared consumer it declared a durable exchange of that name and every request of the
  bot's import methods failed with `PRECONDITION_FAILED`. Found on the lane stack.
- **AB#10950** - the bus pre-check answers `CK_UPGRADE_BLOCKED` with `UpdateSet` and every blocker in structured form
  (`Blockers`, the members of the REST refusal's `blockers`).
- **AB#10950** - the bus pre-check answers `CK_MODEL_COMPILE_FAILED` with `FileName` and every compile finding in
  structured form (`CompileErrors` / `CompileWarnings`, the members of the REST refusal's `errors`/`warnings`).
- **AB#10950** - the pre-checks of `models/ImportCk`, `ImportFromCatalog` and `ImportFromCatalogBatch` moved into one
  service (`ICkImportPreCheckService`); the REST answers are unchanged. New bus consumer `CkImportPreCheckConsumer` on
  `octo::asset-repo::ck-import-pre-check` runs the same checks for the bot service's CK import methods and answers with
  the cache keys of exactly the judged models, or a refusal code (`docs/ck-model-import.md`).
- **AB#10955** - CK method gateway: the method's definition is read from the call tenant's CK cache before the caller-tenant
  check, which takes it (`CkMethodCallerTenantCheck.CheckAsync` with the definition): a method opts in to parent-tenant
  administration through `authorization.allowParentTenantAdministration` (or the transitional closed list). The evaluator gets
  the call context: a parent's user token passes only with a declared role; `anyTenantCaller` admits users of the call tenant
  without a role. Refusals are unchanged for every method without the keys. The gateway writes the parent-tenant grant line
  only for an actual grant, after the scope and role checks. A refused user token of another tenant on an opted-in method
  answers `not-authorized` (the answer of a missing right, from common-services), so the response does not reveal whether the
  target is a child. Docs: `docs/method-gateway.md`.

- **AB#10765** - CK model draft check (`models/ValidateCk`, source path of `ImportCk`): a `.yml` file directly in an
  element folder (`types/pump.yml`) is no longer reported as not read (177), because the CK compiler now reads `*.yml`
  as well as `*.yaml` there. Subfolders, wrong folder names, other extension spellings (`.YAML`, `.YML`) and files at
  the top of the folder are still reported.
- **AB#10767** - dependencies: `Microsoft.Bcl.Cryptography` is pinned to 10.0.16 (GHSA-jhxf-6qff-p2jg); version 10.0.2
  came in transitively through `Microsoft.IdentityModel.Tokens` and failed the restore audit (NU1903). No code change.
- **AB#10746** - docs: `docs/runtime-query-guard.md` §Configuration names the octo-mesh chart values
  `services.assetRepository.runtimeQueryGuard.mode` / `.maxPageSize` that set the guard on a cluster. No code change.
- **AB#3826** - an association field such as `children(ckTypeIds: [A, B])` that names several types now returns the
  children of every requested type (base types still expand to their derived types). Before, when the types had no
  common base type, only the type the association group lists first was searched and the others were silently
  dropped. The query options are checked against every requested concrete type.
- **AB#9631** - `POST {tenantId}/v1/tenants/move?childTenantId=&newParentTenantId=&dryRun=` moves a tenant under another
  parent tenant, keeping all its data (TenantAdministrationPolicy; the calling tenant must administer both the current
  and the new parent). Works while capabilities are enabled (no 409 as with detach). The answer
  (`TenantMoveResultDto`) lists the registry changes, the former ancestors, the tenants that move with it and every
  OctoTenant identity provider and mirrored client of the moved tenants that names a former ancestor, with its effect
  (the move does not change them). Refusals answer problem details with `code`, `message` and `step`
  (`TenantMoveProblemCodes`): 400, 403 `TenantManagementRequired` (also for a tenant that does not exist, no oracle),
  404 (system tenant only), 409 (cycle, already child, other instance, scratch tenant of its parent, concurrent
  change), 500 (failed step, outcome unknown). Needs engine-mongodb and octo-sdk of AB#9631 (merge order: those
  first).
- **AB#9631** (security) - the tenant move is refused (409 `TenantMoveMirroredClientsTracked`, nothing
  written) while a tenant that is an ancestor before the move and not after it still tracks client mirrors in the moved
  tenants (its `System.Identity/ClientMirror` rows): it would keep its access, because identity's mirror reconciliation
  keeps syncing and re-creating a tracked mirror and the former ancestor could no longer unprovision it. The problem
  details name every mirror (`mirrors`: client id, tracking tenant, tenant) and the message says to unprovision them
  first (`UnprovisionClientFromTenant -id <client> -ctid <tenant>` in the tracking tenant); a dry run lists them in
  `trackedMirrors`. Unreadable tracking rows refuse the move too (500 `TenantMoveFailed`, fail-closed). Mirrors of an
  ancestor that stays an ancestor do not block.
- **AB#6550** (security) - a blueprint seed with a pipeline role grant for all adapters
  (`System.Communication/PipelineRoleGrant`, scope `AllAdapters`) is installed, re-applied or updated only by a caller
  of the target tenant that holds `UserManagement`; without such a caller (background apply, tenant create by a parent
  administrator) the operation fails with engine message 57 and writes nothing. New
  `Services/BlueprintPipelineRoleGrantSeedGuard` (the engine's `IBlueprintSeedGuard`). A grant that sets one of its
  attributes twice (e.g. two `GrantScope` ids) is refused for every caller (`DuplicateGrantAttribute`); type and
  attribute ids are read with the engine's `BlueprintSeedElementIds`, like the controller's seed comparison. Needs the
  engine of AB#6550 (merge order: engine, then this). Docs: `docs/blueprint-seed-guard.md`.
  Every grant, for every caller, names only roles its own seed declares and never a platform role (the engine's shared
  `BlueprintPlatformRoleNames`, also used by the communication controller): `PlatformRole`, `ForeignRole`,
  `AmbiguousRole`, `EmptyRoleName` refuse the install with an error naming the role. An adapter reference of a
  `ListedAdapters` grant that matches no adapter of the tenant is a warning of the install and update result
  (`UnmatchedAdapterReference`, engine message 58; new `Services/BlueprintGrantAdapterLookup`).

- AB#10636 Fix (security): the Files API denial (`octo.files.access_denied`) and its warning, and the Files tenant-guard
  lines, name the caller's OAuth client id instead of the subject. The metric label keeps its name `account` (the Dash0
  rule groups by it); its value is now the client id (`none` when the token has none). Tests: `FilesNoSubjectLogTests`,
  `FilesRoleGateTests`.
- AB#10636 Fix (security): no asset repository log line names the caller's subject (`sub`) or user name any more. The
  forced-breaking-update and service-managed-import lines (`CallerDescription`, the private duplicate in
  `ModelsController` removed) say `user|service token of client '<id>'`; the unbounded-query and nested-navigation
  inventory lines, the stream-data role gate lines, the mutation-scope line and the parent-tenant operations-read line
  name the client id through the engine's `RtLoggableCaller` (sanitized, `none` when missing). The audit event of a
  CK method call the gateway refuses carries the caller's client id, so its service log line names the client instead
  of `none`. The Dash0 queries and sample lines of `docs/stream-data-read-enforce-plan.md`,
  `docs/mutation-scope-enforce-plan.md`, `docs/runtime-query-guard.md` and `docs/tenant-enforcement.md` name and group
  by the client now. Tests: `MutationScopeListenerNoSubjectLogTests`, `StreamDataReadRoleGateTests`,
  `RuntimeQueryGuardTests`, `RuntimeQueryNestedNavigationGuardTests`, `CallerDescriptionTests`,
  `ModelsControllerServiceManagedImportTests`, `CkMethodOperationReaderParentTenantTests`, `CkMethodGatewayAuditTests`,
  the upgrade-guard controller tests.

- **AB#10509** - **A generic create or update with an unknown association role fails instead of dropping the association.** An entry
  of `associations` whose `roleName` is not a navigation name of the entity's type (for example the role id
  `System.Communication/HelmRepository` instead of `helmRepository`) used to be ignored: the mutation succeeded without
  the edge. It now fails with `ASSET1004` and a message naming the role, the CK type and the navigation names the type
  offers, and nothing of the mutation is written. Navigation names are matched as before (camelCase or PascalCase).

- **AB#10592** (security) — REST ImportRt passes the token's client id with the job
  (`ImportRtCommandRequest.InitiatedByClientId`), so the bot's write-guard lines name the client, never the `sub`. The
  client id rule (`client_id` claim only, one value, allow-list, at most 128 characters) moved to the engine
  (`RtLoggableCaller.ClientIdFrom`, shared by every service); `GraphQL.Helpers.GetTokenClientId` is gone, behaviour
  unchanged. The export routes pass the same sanitized value instead of the raw claim. Needs the engine and
  `Meshmakers.Octo.Services.Contracts` of AB#10592 (merge order: engine, common-services, then this).

- **The rows of a persisted or transient query and the `definitions` navigation load nothing for a count or pageInfo
  selection.** A `rows` selection of `totalCount`, `pageInfo` and/or `__typename` without items - persisted
  (`runtime.runtimeQuery(…).items.rows`) and transient (`transientQuery.simple(…).items.rows`) - is answered from the
  server-side count; before, only `totalCount` alone was, and `pageInfo` alone loaded every row while the runtime query
  guard rated it bounded. Its `pageInfo` equals the one of the item selection for the same paging arguments (except for
  an `after` cursor at or past the total: an empty page instead of the item path's incomplete-slice error). The guard
  now rates every other `rows` selection of a simple query like `items`, so a simple transient query's `aggregation` or
  `fieldAggregations` alone without `first` is unbounded: **a caller-visible contract change once `Enforce` is on**
  (warning and metric in `Warn`). `associations { definitions(…) }` with such a selection asks the engine for the
  count-only form (take 0): the association records are counted on the server instead of loaded
  (`docs/runtime-query-guard.md`).

- **Tests: the Studio data flow list over a data flow of 1000 pipelines.** The nested connections
  `executedBy`, `statisticsForPipeline(first: 1)` and `executedPipeline(first: 20, sortOrder)` (each with `ckTypeIds`)
  cost the same MongoDB commands for 2 and for 8 pipelines, and a flow of 1000 pipelines costs no command per pipeline
  (only cursor continuations beyond a flow of 3); the 1000-pipeline page
  answers every pipeline as the same query for that pipeline alone, and two cursor pages equal the whole page
  (`DataFlowListBatchingTests`, real System.Communication model). The per-origin batch loaders were fixed by the content
  key of the nested navigations (`QueryOptionsBatchKey`); no code change.

- **Refusals of the deploy-deciding communication types are logged.** With
  `DataPermissions:DefaultWriters:TypeRolesMode=Enforce` (or `CommunicationWriteAuthorization:Mode=Enforce`) a refused
  write (`CommunicationManagementRequired`) now writes a warning to the service log
  (`Default writer rule (Enforce, refused): client '...' ...`), with the fields of the AuditOnly line. Neither line names
  a user's `sub`: the client is the token's `client_id` (for a user the sign-in application), `none` without a usable
  one; lines of an `ImportRt` job in the bot service name `none` (`docs/communication-write-guard.md`). Comes with the
  engine package. The REST ImportRt role gate logs its Enforce refusal the same way
  (`Default writer rule (Enforce, refused): client ...`) and its AuditOnly line names the client id instead of the
  subject (`docs/tenant-enforcement.md`).

- **The default writer rule's log lines name the calling client again.** Since the engine names the caller by the
  session's client id instead of the subject, the asset repository puts the `client_id` claim of the caller's token on
  every caller-scoped session (`RtSecurityContext.ClientId`; never the `sub`, never another claim, only from
  authenticated identities; none when the token has no single value, or the value is longer than 128 characters or
  has a character other than ASCII letters, digits and `. _ - : @ /`). Before, every AuditOnly and Enforce line of
  the asset repository read `client 'none'`. The client id grants nothing: only the log lines read it.

- **Security: child-tenant endpoints act only on children the platform registry confirms (AB#10583).** The engine
  (engine-mongodb) now checks every child resolve, listing and probe against the platform registry, so no endpoint
  follows a row of the caller's own registry that names another tenant's database or a database registered to
  nobody: `GET tenants` and `GET tenants/descendants` leave it out, `GET tenants/{id}`, `PUT recomputeDisplayNames`,
  detach and delete answer `404`, clear answers `400`. `DELETE` removes a stale row first (it touches only the caller's
  own registry) and runs the strict ownership probe before the lifecycle store and the tombstone, so no tombstone can
  name a database the caller does not own. `POST tenants/rerunSetup` and `PUT tenants/clearCache` act only on the
  caller's own tenant or a confirmed child (the system tenant: any tenant), `404` otherwise; before, any tenant
  administrator re-opened the provisioning of, or sent update events for, any tenant by its id. The registry reconcile
  report (`POST system/v1/tenants/reconcile-registry`) lists `parentBackfilled`. **Operators:** the reconcile now
  restores a lost tenant under the system tenant, never under the parent whose registry claims it, and reports that
  parent as an `unproven parent claim`; after `apply=true` the parent reaches the tenant only once an operator has
  confirmed the parent and re-parented the platform row by hand.

- **Security: the engine's per-type writer sets replace the communication write guard.** The GraphQL-only
  `CommunicationWriteRoleGuard` is removed. The engine's default writer rule can require `CommunicationManagement` or
  `TenantManagement` for DeployableWorkload (and derived types), DeploymentSite, HelmRepositoryConfiguration and
  ServiceAccountConfiguration on every engine write path, but **only in a host that sets
  `DataPermissions:DefaultWriters:TypeRolesMode=Enforce`** (default `AuditOnly`: logged, not refused). REST `ImportRt`
  runs in the bot service, and MCP and the mesh adapter are hosts of their own: each of them refuses a
  `DataModelManagement` holder's write of these types only with that setting in its own configuration.
  `CommunicationWriteAuthorization:Mode=Enforce` (or an invalid value) stays a lower bound in the asset repository only:
  it enforces the four communication entries for the asset repository's own writes (GraphQL), so a cluster that armed
  the guard keeps those armed (read at start now: a change needs a restart). Their writer sets become the intersection
  of the operator's entry with the former guard's roles; an entry left out gets both, an entry with neither becomes
  empty and is named in a start-up warning. The refusal keeps the GraphQL code `CommunicationManagementRequired`, with engine message 179
  in the details. The metric `octo.communication_write.decisions` is replaced by the engine's
  `octo.datapermissions.default_write.decisions` (`writer_set="type"`). Details: `docs/communication-write-guard.md`.
- **Security: no stored client or API resource secret value in GraphQL any more (AB#10520).** `clientSecrets.value` and
  `apiSecrets.value` (`System.Identity/Secret`, unsalted SHA-256 hashes) are no longer in the output types of the typed
  schema, are dropped from the generic projection (`runtimeEntities`, `attributes`) and from records of an unknown CK
  record of `System.Identity`, and a filter, sort, column, aggregation, group-by or stored query path that reaches them
  is refused with `ATTRIBUTE_NOT_QUERYABLE` (a `LIKE` filter was an oracle for the hash), also a path that ends on the
  whole record (`clientSecrets`: a group-by on it returned the records with the value) and an entity-selector key on it. This holds for every caller and
  role, `UserManagement` and `ClientProvisioning` included. The secret metadata (`type`, `description`,
  `expirationDateTime`) stays readable and filterable; the input types keep `value`. Writes: a query-row write of a cell that reaches the value (`clientSecrets`,
  `clientSecrets.value`) is now refused by the query guard (`ATTRIBUTE_NOT_WRITABLE`); generic writes of the
  System.Identity types were already refused by their `writeAccess` (identity channel only), so no write that worked
  before is lost. On
  navigation paths the value is matched as `container.value` (`clientSecrets.value`), not by the common name `value`, so
  queries of other `value` attributes are not affected. Needs the engine with `WithheldAttributeValues`. Clients that
  selected `clientSecrets { value }` get a GraphQL validation error for that field; no first-party client does.
- **Breaking (in Enforce): writes need a writer role, REST `Models/ImportRt` needs `DataModelManagement` or
  `TenantManagement` (AB#10093).** The engine's default writer rule judges every GraphQL mutation (typed and generic,
  association changes, CK methods): a principal without a role of the type's writer set (`TenantManagement`,
  `Development`, `DataModelManagement`, `CommunicationManagement`; `DashboardManagement` for System.UI, `BotManagement`
  for System.Bot, `ReportingManagement` for System.Reporting) can no longer create, update or delete entities of types
  without an enforced data policy and without a `writeAccess` by channel (message 178 in the error details; channel
  writes stay role-free). `Models/ImportRt` takes the new `ImportRtPolicy`: full-access scope plus one of the two roles,
  `403` with code `ImportRtRoleRequired` otherwise; the AuditOnly line names the subject, principal kind and the
  caller's roles. Both follow
  `DataPermissions:DefaultWriters:Mode` (chart value per cluster): `AuditOnly` (default of this release) logs and lets
  the call pass, `Enforce` refuses, `Off` disables. The file system baseline resolver passes the mode through. Blueprint
  installs and seeds run as system writes and are not affected. Tests `ImportRtAuthorizationTests`,
  `DefaultWriteRuleWiringTests`.
- AB#10464 Fix: generic GraphQL writes of the System.Communication types that decide what a deploy installs or where
  it goes (`DeployableWorkload` and every derived type - Adapter, Application with its `SecretDefaults`, AdapterPool -,
  `DeploymentSite`, `HelmRepositoryConfiguration`, `ServiceAccountConfiguration`) need `CommunicationManagement` or
  `TenantManagement`: create, update, delete and association edges at either end, on the generic, typed and query-row
  mutations; an update, delete or edge end is also judged on the type the addressed entity is stored as (types share
  a collection, so naming an unguarded sibling type does not bypass it; a failed read refuses). A role-less `octo_api` client could rewrite a workload's chart, repository, values, cluster-secret flag or
  secret defaults, or an adapter's service-account issuer, around the role gate of the CK methods. Staged by
  `CommunicationWriteAuthorization:Mode` (same key as the communication controller): `LogOnly` (default) logs the
  caller, `Enforce` refuses with `CommunicationManagementRequired`; an invalid value means Enforce. Metric
  `octo.communication_write.decisions` (`outcome`, `operation`, `principal_kind`). Before Enforce, the CD client of
  `ensure-ec-captcha-default.sh` needs `CommunicationManagement` (AB#10048). Docs `docs/communication-write-guard.md`;
  tests `CommunicationWriteGuardGraphQlTests` against System.Communication 4.26.0 (testData snapshots, also System.Bot
  3.9.0), including the rows of a persisted query; `CommunicationWriteGuardWithDefaultWriteRuleTests` runs it together
  with the engine's default writer rule, both in Enforce. `ImportRt` stays with the engine's default writer rule
  (AB#10093); follow-up AB#10487.
- AB#9775 Fix: the nested query guard keeps its per-navigation decisions per execution, held weakly by the execution
  object and released with it, so a user context that lives for a whole websocket connection no longer grows them; and
  executions are told apart by object identity instead of identity hashes, so a hash collision can no longer reuse
  another operation's decision and drop its log line. Refusals are unchanged (they follow the mode, never the stored
  decision). The nested guard integration tests page the parents with `first: 1` and assert that every refusal ends in
  the navigation field, so each nested refusal is proven on its own (the negative `first` case no longer passes through
  the parent's refusal). Stale comment on the decision scope fixed. Tests
  `RuntimeQueryNestedNavigationGuardTests` (unit: bound on a long-lived user context, a second execution always logged
  and refused; integration: `NestedRefusalsOnly`).
- AB#10285, AB#10433 Fix: a nested connection page with `sortOrder`, `fieldFilter`, a text or attribute search, `ckTypeIds` or
  aggregations costs the same number of MongoDB commands for a batch of parents as without them, instead of about two
  per parent. The DataLoader key of the nested navigations used `RtEntityQueryOptions.GetHashCode()`, which hashes the
  sort and filter lists by reference, so every parent got a batch loader of its own; the key is now a deterministic text
  of the options' content (`QueryOptionsBatchKey`), which also rules out two different option sets sharing a loader on a
  hash collision. A value the key cannot write completely (a foreign type) makes the key unique for that call: no
  batching, never a shared loader. Pages are unchanged. Measured for `associations(...)` and `targets(...)` with
  `sortOrder` and `fieldFilter`; the typed navigation fields and the other options share the same key, covered by the
  key's unit tests. This also fixes the data-flows page of Refinery Studio, whose sorted typed navigation
  `executedPipeline(first: 20, sortOrder: [...])` on every pipeline used a batch loader per pipeline and exhausted the
  MongoDB connection pool (AB#10433). Tests `QueryOptionsBatchKeyTests`, `SortedNestedPageBatchingTests`
  (commands for 2 vs 8 origins, each page of the batch equals the page of that origin alone). Dates in a filter are
  keyed in the round-trip form, so filters a millisecond apart never share a loader.
- AB#10286 Fix: an indirect navigation (`associations(…, includeIndirect: true)` of a typed entity,
  `associations { targets(…, includeIndirect: true) }` of a generic entity) and a top-level `runtime.<CkType>` /
  `runtime.runtimeEntities` connection that select `totalCount` and/or `pageInfo` without items no longer load every
  target or entity: the indirect navigations ask the engine for its count-only form (take 0), the top-level connections
  answer `pageInfo` from the server-side count like `totalCount`, with the `pageInfo` of the item selection for the same
  paging arguments. `aggregation` and `fieldAggregations` of a typed entity connection (top-level and nested; the generic
  connections have neither) are computed from the loaded entities, so the unbounded query guard now classifies them like
  `items`: without `first` they are warned in `Warn` and refused with `ASSET1007` in `Enforce` - a caller-visible
  contract change once `Enforce` is on, none before. `after` without `first`
  stays answered by the count path and refused by the item path; `docs/runtime-query-guard.md` names the behaviour per
  form. Tests `TopLevelCountOnlyPageInfoTests`, `NestedAssociationTakeReachesRepositoryTests` (indirect forms),
  `RuntimeQueryGuardTests` and `RuntimeQueryNestedNavigationGuardTests` (AB#10286 cases, unit and integration).
  A selection of `__typename` alone takes the count path as well (it needs no entity and the guard treats it as
  bounded); test `TopLevelCountOnlyPageInfoTests.TypeNameAlone_LoadsNoEntity`. The caller inventory found no GraphQL
  caller that selects an aggregation without `first`. Known gap, documented: the `rows` of a persisted or transient query
  take the count path for `totalCount` alone; `pageInfo` or `__typename` alone without `first` still loads every row.
  The key lookup of the entry points (`rtId` / `rtIds`) takes the count-only form too: `totalCount`, `pageInfo` or
  `__typename` alone asks the repository for take 0 and loads no document, also for more keys than the guard's limit
  (before, it loaded every listed entity while the guard rated the selection bounded); test
  `TopLevelCountOnlyPageInfoTests.KeyLookupWithoutItems_ManyKeys_LoadsNoEntity_AndEqualsTheItemSelection`.
  Merge order: the indirect count-only form needs octo-construction-kit-engine-mongodb e257d58b (take 0 on indirect
  association targets) released first; an older engine refuses take 0 there.
- AB#10393 New: counter `octo.graphql.deprecated.calls` (meter `Meshmakers.Octo.GraphQlDeprecation`, Dash0
  `octo_graphql_deprecated_calls_total`): one increment per executed selection of a deprecated GraphQL field or mutation
  (a field with a deprecation reason, `@deprecated` in SDL), labels `field` (`<type>.<field>`, capped at 1000 values),
  `operation_type`, `client_id` (the rules of `octo.rest.deprecated.calls`, shared code from octo-common-services) and
  `outcome` (`ok`/`error`); never tenant, user, `sub`, argument or token. Introspection, validation failures and
  not-deprecated fields never count; requests without deprecated fields are unchanged. Needs the octo-common-services
  package with `DeprecatedCallClientId`. Tests `GraphQlDeprecationCounterTests` (unit) and
  `ArchiveMethodFacadeTests.DeprecatedStreamDataMutation_IsCounted_TheMethodAndIntrospectionAreNot`. Docs:
  `docs/graphql-deprecation.md`.

- AB#10365 Fix: `Models/ValidateCk` (MCP `validate_ck_model`) and `Models/ImportCk` with a source draft (MCP
  `import_ck_model`) refuse a draft that compiles to an empty model. The compiler reads only `*.yaml` directly in
  `types/`, `records/`, `enums/`, `attributes/`, `associations/` and `interfaces/` and skipped every other file silently,
  so a draft with `types/room.yml` or `Types/room.yaml` was valid and imported without its types. New errors: 177
  `CkModelDraftFileNotRead` per skipped YAML file in the `ConstructionKit/` folder (says where it belongs; not for
  `migrations/` or a compiled `ck-*.yaml`/`ck-*.yml` at the top of the folder) and 176 `CkModelDraftDeclaresNoElements`
  when the model has no type, record, enum or interface (lists the files not read). Models with only enums, records or
  interfaces stay valid; ImportCk refuses with `CK_MODEL_COMPILE_FAILED` before anything is cached or queued. Tests
  `CkModelDraftValidatorTests` (unit) and `CkModelDraftValidationTests` (real compiler). Docs: `docs/ck-model-api.md`.
- AB#10141 Fix: `GET {tenantId}/v1/tenants/all` (octo-cli `GetTenants --all`) returns the `parentTenantId` of every
  tenant from its registry row; before, it was empty for every tenant, also for nested ones. The system
  tenant's `GET tenants` list carries it too (same mapping); a child tenant's `GET tenants` list still leaves it empty. Tests: `TenantsControllerTests.GetAll_*Parent*`. Docs: `docs/api-controllers.md`.

- AB#10244 Fix: a tenant create with a blueprint (`POST tenants?blueprintId=`, octo-cli `Create -b`) applies the blueprint
  only after the tenant is committed and the platform's base blueprints are installed in it (`TenantCreateBlueprint`
  options: `BaseBlueprintNames`, empty means `System.Identity.Bootstrap`; `BaseBlueprintWait`, default 30 s), the order the
  MCP starter path follows. Before, the blueprint ran inside the create transaction, before identity knew the tenant, so
  the role assignments of System.Ai.Starter were dropped and its builder client had no roles. An unknown blueprint is
  refused before anything is created; when the base blueprints do not arrive in time (503) or the wait or apply fails (400, with
  the engine's messages) the tenant this request created is deleted again, never one that existed before. A create
  without a blueprint does not wait. Tests `TenantsControllerTests` (`Post_WithBlueprint_*`, `Post_WithoutBlueprint_*`)
  and `CreateTimeBlueprintOrderTests` (controller, engine and MongoDB: both roles after the create, 503 and no tenant
  left, the separate create-then-install path), `CreateTimeBlueprintApplierTests`.

- AB#9350 Docs: `docs/stream-data-management.md` narrows "the guard's WARN line is the only line at Warning or above" to the
  controller and the guard, names the engine's activation Error line (its message and fields carry no archive id since
  octo-construction-kit-engine #405, merged as 5669ad5f) and lists the lines at Warning or above that can still name the target id: every line
  written while the request runs through the ASP.NET Core hosting scope attribute `RequestPath` (exported as a log
  attribute; host level), the engine's other lines (computed column add, rollup activation, rewind and
  recompute-not-started, hidden-column re-validation during the request; backfill, repair and recompute failures in the
  background jobs; not exhaustive), an unhandled fault that ends in a `500`, the
  store's exception on the audit recorder's Error line; states that a `resultType` outside the enum
  is refused by model binding before the action runs (new test
  `ArchiveMethodFacadeHttpTests.AResultTypeOutsideTheEnum_IsRefusedByModelBinding_400_AndAddsNothing`), that every
  `InvalidOperationException` of a column change answers `400` / `STREAMDATA_ERROR`, and that uploads and downloads of
  archive data and dumps (octo-bot-services tus and job endpoints) stay REST, out of scope of the Archive methods (AB#5702).
  No behaviour change.

- AB#9832 Fix: a nested direct navigation connection that selects `pageInfo` without `items`, `edges` or `nodes` (alone or
  with `totalCount`, e.g. `children { totalCount pageInfo { hasNextPage } }` without `first`) no longer loads every
  target document: it asks the engine for its count-only form (`take: 0`) like a selection of `totalCount` alone, and
  answers `pageInfo` (`hasNextPage`, `hasPreviousPage`, `startCursor`, `endCursor`) from the total and the paging
  arguments - the cursors are offsets, so the values are the ones the item selection reports for the same `first`,
  `after`, `last` and `before` (except `after` without `first`, which the item selection refuses with `PagingNeeded`).
  Tests `NestedAssociationTakeReachesRepositoryTests` (the take that reaches the
  repository for pageInfo selections, and pageInfo of the count-only answer equal to the item selection's on the three
  nested forms), `CountOnlyPageInfoTests` (every combination of total and paging arguments against the item path),
  `NestedAssociationTakeTests`.

- AB#9436 New: the large binary download (`LargeBinariesController`) judges the owner of the binary's entity with the
  engine's shared predicate `RtDataOwnership.IsOwnedBy`, so a StringArray owner attribute (an owner set) lets every listed
  owner download and nobody else with an owner-scoped grant (before, the value was compared as a single string and every
  owner of such a record was refused). Tests `OwnerSetDataPermissionTests` (test type `SharedCaseFile`): GraphQL query
  per owner and for a full-scope role, create and owner-list update refused for owner-scoped writers, method gateway
  (`METHOD_TARGET_NOT_FOUND` for a non-owner, dispatched for a co-owner).

- AB#9760 New: the engine's released-document refusals answer their stable code on GraphQL instead of the generic data
  store error `ASSET1001`: `RELEASED_DOCUMENT_LOCKED` (message 168, or 174 when the caller supplies the number on a range that numbers on
  release; `extensions.messageNumber`, `rtId`, `ckTypeId`,
  `operation`, `numberRange` and `items` with every refused document and the names of what it would change),
  `STORNO_REFUSED` (169 to 172) and `DOCUMENT_AUDIT_ENTRY_APPEND_ONLY` (173), both with `messageNumber` and `items`.
  The whole mutation is rejected and nothing is written. REST writes go through the asynchronous `Models/ImportRt` job;
  a write to a released document fails the job, whose error message starts with the same code and names message 168.
  Needs the engine packages of the same change. Code: `ReleasedDocuments/ReleasedDocumentError`. Tests:
  `ReleasedDocumentLockGraphQlTests` (typed update and generic delete of a released document, the same calls on a
  draft, delete of an audit entry), `ReleasedDocumentErrorTests` (storno codes, wrapped refusal); the test CK model gains `ReleasedDocumentTestInvoice`. Docs: `docs/ck-model-api.md`.
- AB#9763 New: `runtime.numberRangeGapReport(numberRange, fiscalYear)` - the gap report of a number range per fiscal
  year: missing numbers (intervals), duplicate numbers with every document id, and irregular numbers. Read-only, with
  the caller's data-permission read filter (a document the caller may not read counts as missing; a range the caller
  may not read answers null), through the index on the number attribute the document model declares. Needs the
  engine-mongodb packages of the same change. The test CK model gains `NumberRangeTestInvoice` with that index. Code:
  `NumberRangeGapReportQueryField`. Tests: `NumberRangeGapReportQueryTests` (two users). Docs: `docs/runtime-queries.md`.
- AB#9762 New: `runtime.documentAuditTrail(rtId)` returns the audit trail of a released document
  (`System/DocumentAuditEntry`: release, storno and refused changes) in time order, through the index
  `(DocumentRtId, Timestamp)`. Only a caller who may read the document gets it (the engine's data-permission check on
  the document); for a document the caller may not read, or that does not exist, the answer is the same empty list.
  Read-only; the engine refuses every API write of an entry. The field is absent on a tenant whose System model has no
  audit entry type. Needs the engine packages of the same change. Code: `DocumentAuditTrailQueryField`. Tests:
  `DocumentAuditTrailQueryTests` (two users; entries whose document no longer exists answer the empty list also for an
  unrestricted reader). Docs: `docs/runtime-queries.md`.
- AB#9861 Fix: `runtime.runtimeEntities` without `ckId` (or with `ckId: null`) is refused before any database read
  with `INVALID_ARGUMENT` and `extensions.argument` = `ckId`, instead of `ASSET1002` with an `ArgumentNullException`
  from the secret attribute guard. A query without type is not supported; the argument stays nullable in the schema.
  The guard itself passes a missing type on like an unknown one instead of throwing. An unbounded query (no `first`)
  in `Enforce` mode still gets the unbounded query guard's `ASSET1007` first. Docs `docs/runtime-queries.md`, `docs/secret-attributes.md`.
- AB#10108 Fix (security): `ImportRt` passes the caller's roles (from the token, the same mapping as the export caller)
  with the import job (`ImportRtCommandRequest.InitiatedByRoleNames`), so the import applies the caller's
  data-permission write rules: a type the caller may not write, and under an owned-only grant a foreign record or a
  foreign owner value, fail the job and nothing is written. Needs the engine (fail closed without roles) and
  octo-common-services (contract) of AB#10108. Tests: `ModelsControllerImportRtCallerTests`,
  `ImportRtCallerDataPolicyTests` (real engine and MongoDB).
- AB#6054 Test: an agent token (scope `octo_agent`) of the route's own tenant gets `403 AgentTokenNotAccepted` on GraphQL
  queries and mutations and on REST in every mode of the tenant gate, also on a REST action whose scope policy
  (`TenantAssetApiReadOnlyPolicy`) refuses it first (`TenantGatePipelineTests`, with the production policies and result
  handler); the refusal comes from octo-common-services.
- AB#9750 Fix: a nested association connection that selects `totalCount` alone (`children { totalCount }`, the generic
  `associations(…) { totalCount }` of a typed entity and `associations { targets { totalCount } }` of a generic entity)
  asks the repository for its count-only form (`take: 0`) instead of passing `first` on: no target document reaches the
  asset repository (with a security or field filter the engine still probes each target by `_id` on the server, see
  `docs/runtime-query-guard.md`), and `first: 0`, a larger `first` and an omitted `first` give the same total. Any other selection pages as before.
  Before, `children { totalCount }` without `first` loaded every target document of every parent. Indirect navigations
  (`includeIndirect: true`) are unchanged. Needs the octo-construction-kit-engine-mongodb package of the same change
  (with an older package the count is still right, but its count-only form loads the targets). Code:
  `ResolveConnectionContextExtensions.GetAssociationTake`, `ConnectionUtils.ToCountOnlyOctoConnection`. Tests:
  `NestedAssociationTakeTests` (unit), `NestedAssociationTotalCountOnlyTests` (GraphQL),
  `NestedAssociationTakeReachesRepositoryTests` (GraphQL: the `take` each resolver passes to the repository, recorded
  through a wrapped tenant repository - 0 for `totalCount` alone, `first` with items). CK compatibility: no CK model,
  API or schema change.
- AB#9371 New: `POST {tenantId}/v1/blueprints/validate` validates a blueprint draft (zip of the blueprint folder or a
  single `blueprint.yaml`) without installing it, with the engine's shared `IBlueprintDraftValidator` (same checks as
  `octo-bpm validate` and the install path, CK dependency ranges against the CK model catalogs). Always 200 with the
  result; findings with stable codes 149-167, errors first, bounded to 200 (`totalFindings`, `truncated`); an
  unreadable zip is finding 167. Same read-only policy and size limit as `models/ValidateCk`. Used by MCP
  `validate_blueprint`. Blueprint install now runs the same validator first (engine AB#9371).

- AB#8502 Fix: `POST {tenantId}/v1/Models/ValidateCk` (MCP `validate_ck_model`) reports every refusal under a number of
  the engine message catalog: an unreadable draft is 147 (`CkModelDraftUnreadable`, parameter `detail`), a dependency
  that cannot be resolved is 146 (`CkModelDependencyNotResolvable`, `detail`, and `modelId` once the model id is
  known), a system reference mismatch 145 (`CkModelSystemReferenceMismatch`). The number 8492 and its `reason`
  parameter are gone. Needs octo-construction-kit-engine-mongodb with AB#8502. Docs `docs/ck-model-api.md`.
- AB#9370 New: `GET system/v1/ckmodelcatalog/{catalogName}/{modelId}/types` reads the types (attributes,
  associations), association roles and enums of a catalog CK model version without importing it into a tenant - the
  builder agent checks public kits before it models its own. Read-only, same authorization as
  `GET system/v1/ckmodelcatalog/{catalogName}/{modelId}` (`SystemAssetApiReadOnlyPolicy`); one bounded page (take ≤ 50,
  descriptions ≤ 300 characters); stable problem codes `InvalidCkModelId`, `CkCatalogNotFound`, `CkCatalogModelNotFound`,
  `CkCatalogUnavailable` (503: the catalog cannot be read; never reported as "not found").
  Docs `docs/ck-model-api.md`.
- AB#9788 Fix: a GraphQL mutation whose MongoDB transaction failed with `TransientTransactionError` (e.g. parallel
  creations of an auto-numbered type colliding on the counter, AB#9753) is executed again as a whole - new transaction,
  every resolver again from the variables - up to `GraphQl:TransientTransactionRetry:MaxAttempts` times (default 10) with
  a jittered backoff (20 ms doubling, at most 1 s), and only within a time budget
  (`GraphQl:TransientTransactionRetry:MaxElapsed`, default 10 s), so a long transaction the server aborted is not run
  again. Only mutations whose top-level fields are all `runtime` and that
  dispatch no CK method call are retried; `UnknownTransactionCommitResult` is never re-executed; errors without the label
  surface as before. Side effects and limits: `docs/graphql-transient-transaction-retry.md`. No CK model change.

- AB#9058 New: the 16 stream-data archive REST endpoints that are facades of the Archive methods are deprecated in the wave
  `StreamDataWave4`: `POST archives/{id}/activate`, `/disable`, `/enable`, `/retry`, `DELETE archives/{id}`,
  `POST archives/{id}/freeze`, `/unfreeze`, `/rewind`, `/recompute`, `/backfill-from-source`, the six column and
  computed-column endpoints. Every response carries `Link: <docs …/streamData/archives/reference>; rel="deprecation"`, OpenAPI
  marks them `deprecated` and calls are counted in `octo.rest.deprecated.calls`; the `Deprecation` header is sent only once
  `RestDeprecation:Waves:StreamDataWave4:Since` is configured (Helm `restDeprecation.waves.StreamDataWave4.since`, set at
  rollout). No `Sunset` header (to be announced). Routes, bodies and status codes are unchanged. `enable` / `disable`,
  `insert` / `insertTimeRange`, the reads and the rollup consistency check and repair queue stay REST and are not marked.
  Docs `docs/stream-data-management.md`.

- AB#8908 New: the unbounded-query guard (AB#8898) also checks the navigation connections inside an entity - typed
  navigation fields (`children`, …), the generic `associations(…)` of a typed entity and `associations { targets definitions }`
  of a generic entity. A to-many navigation that selects items without `first`, with `first` above `MaxPageSize`, or with
  more keys than `MaxPageSize` is logged and counted (`Warn`, once per request and field path, however many parents resolve
  it) or refused with `ASSET1007` (`Enforce`); the message and `parameters.fieldPath` name the field path. To-one
  navigations (multiplicity `One` / `ZeroOrOne`, e.g. `parent`) are exempt in every mode; whatever is not provably to-one
  (`includeIndirect: true`, unknown role, `direction: ANY`) counts as to-many. `rtId: null` / `rtIds: []` on a navigation
  are no key lookup (the navigation resolver would load every target). A negative `first` counts with its absolute value,
  which the connection resolvers page with (also for the top-level entry points: `first: -5000` was classified as within
  the limit). `Off` keeps today's behaviour. No CK model and no
  configuration change; docs `docs/runtime-query-guard.md`.
- AB#9608 Chore: NuGet dependencies updated within the .NET 10 line (FluentAssertions 8.11.0, Microsoft.NET.Test.Sdk 18.12.0, NLog.Web.AspNetCore 6.3.0, Testcontainers.MongoDb 4.17.0, coverlet.collector 10.1.1, xunit.runner.visualstudio 4.0.1, xunit.v3.mtp-off 4.0.3); the SeaweedFS test container maps its S3 identity file with the non-deprecated `WithResourceMapping` overload. No runtime behaviour change.
- AB#9325 Test: the System.Identity major-upgrade flow test sets up its tenant on System.Identity 2.30.0 through the
  service path (`ImportCkModelAsync(CkModelId)` from a 2.30.0 snapshot in the embedded catalog of the test host)
  instead of the caller import, which the engine will refuse for every `System`/`System.*` model
  (`CK_SERVICE_MANAGED_MODEL`). Test code only; it passes with the current and the refusing engine.
- AB#9578 New: the `BlueprintApplied` and `BlueprintUpdated` events on the distribution event hub carry the CK model
  dependencies of the blueprint (`CkModelDependencies`, as the blueprint engine reports them), so the Communication
  Controller and the AI service enable the capabilities a blueprint needs for its tenant without `EnableCommunication` /
  `EnableAi`. Additive: older consumers ignore the property. Needs the engine and octo-common-services packages of the same
  change.
- AB#8501 Fix: `POST {tenantId}/v1/Models/ImportCk` compiles a zip of the source `ConstructionKit/` folder (a zip that holds
  `ckModel.yaml`) instead of reading one of its files as a compiled model. The draft is compiled on the path of
  `Models/ValidateCk` (same extraction limits, same engine compiler, dependencies from the configured catalogs); the compiled
  model is what the service-managed refusal and the upgrade guard judge and what the import job imports, so a draft that
  validated is imported as validated. A draft with compile errors is refused with `400` problem details, `code`
  `CK_MODEL_COMPILE_FAILED`, and the findings in `errors` / `warnings` as `ValidateCk` reports them (file relative to
  `ConstructionKit/`, element path, no server path); nothing is queued. Compiled uploads (json, yaml, a zip of one) are
  unchanged. `ValidateCk` now also probes a zip by its header (not only by content type or `.zip` name) for `ckModel.yaml`.
- AB#8897 New: runtime-entity queries have a server-side time limit. Every query and count by type, by id, by type with
  navigation and by CK interface is sent to MongoDB with `maxTimeMS` from `RuntimeQuery:MaxTimeMs`
  (`OCTO_RUNTIMEQUERY__MAXTIMEMS`, default 120000 ms, 0 = off; helm value `assetRepository.runtimeQuery.maxTimeMs` of the
  `octo-mesh` chart). The limit applies to each MongoDB operation (page and count of a paged query each get
  the full limit). A query above the limit is stopped on the database and answered with the coded error `ASSET1008`
  (GraphQL: `extensions.code`, `errorId`, `parameters.ckTypeId` / `maxTimeMs` / `elapsedMs`; REST: `504` problem
  details with the same code) instead of the generic `ASSET1002` or a hung request, and logged once as a warning with
  tenant, CK type, duration, limit and error id. A query that completes after more than 80 % of its limit is logged as a
  warning; the client gets its result. Blueprint install, update and uninstall run without the limit (explicit
  override at the call site); the read-only update previews keep it. CK migrations and the blueprint of a new child
  tenant run without it in the engine. Not covered yet: association and deep-graph queries. Needs
  `Meshmakers.Octo.Runtime.Engine.MongoDb` with the time limit.
- AB#9057 New: the six REST column and computed-column endpoints are facades of the Archive column methods of AB#8600
  (System.StreamData 1.28.0): `POST {tenantId}/v1/streamdata/archives/{id}/computed-columns` → `Archive.AddComputedColumn-1`,
  `POST archives/{id}/columns` → `Archive.AddColumn-1`, `DELETE archives/{id}/computed-columns/{name}` →
  `Archive.RemoveComputedColumn-1`, `PUT archives/{id}/computed-columns/{name}` → `Archive.UpdateComputedColumnFormula-1`,
  `POST .../computed-columns/{name}/retry` → `Archive.RetryComputedColumnBackfill-1`, `POST .../computed-columns/{name}/repair`
  → `Archive.RepairComputedColumn-1`. Each call goes through the method gateway (caller tenant, role `StreamDataAdmin`, data
  permission on the archive) and the in-process dispatcher outside the request's Mongo session and writes exactly one Method
  audit event; it runs under the host's stopping token as before. Routes, parameters, status codes and bodies are unchanged
  (parity table in `docs/stream-data-management.md`); a Hidden attribute is still refused with `400` (AB#6247). While the
  method cannot serve the call (switch off, or System.StreamData older than 1.28.0) the endpoints keep their direct call behind
  `ArchiveMethodFallbackGuard` (AB#9337). **Changed answers:** a token of another tenant is `403` / `METHOD_FORBIDDEN`
  (`tenant-not-allowed`) and a caller whose data permission refuses the archive `403` / `METHOD_FORBIDDEN` (`data-permission`),
  on both paths - before, these endpoints had neither check; update, retry and repair of an unknown computed column answer
  `400` with the engine message on both paths (update answered an unhandled `500` before); a `resultType` value outside the
  enum on add is refused over HTTP by model binding (`400` validation problem details for `resultType`, as before; the
  method's own `METHOD_VALIDATION_FAILED` answers only a caller of the method itself); every `InvalidOperationException` of
  the engine's column change (the known case is an unknown computed column) is `400` / `STREAMDATA_ERROR` with its message on
  both paths; on the method path a change that
  takes longer than the methods' 60 s limit answers `504` / `METHOD_TIMEOUT` while it keeps running (the direct call had no
  limit). The old WARN line with the archive
  id and the engine message of an engine refusal is gone (Debug with the exception type; the guard's WARN line on the
  fallback). REST is not deprecated and has no Sunset header.
- AB#9349 Fix (Security): on the archive fallback path (`ArchiveMethodFallbackGuard`) an engine refusal (`400`) of the REST
  lifecycle endpoints, `recompute` and `backfill-from-source` no longer logs a second WARN line with the archive or rollup id and
  the engine message; the endpoint logs it at Debug with the exception type only, the guard's one WARN line stays, and the caller
  still gets `400` with the engine message. **Changed answer:** in a tenant with a strict audit (`FailCallOnAuditFailure`) whose
  audit write fails, an engine refusal on the fallback now answers `METHOD_OUTCOME_UNKNOWN` (REST `500`, the mutation's error)
  instead of `400` / `STREAMDATA_*`, the answer of the method path's audit filter; refusals of the guard itself stay the refusal.
  Authorised callers otherwise keep their status codes and bodies.
- AB#9337 Fix (Security): archive calls that do not run through their CK method get the checks of the method path. Affected: the
  REST endpoints `POST {tenantId}/v1/streamdata/archives/{id}/activate`, `disable`, `enable`, `retry`, `DELETE
  archives/{id}`, `freeze`, `unfreeze`, `rewind`, `recompute` and `backfill-from-source` and the deprecated mutations
  `activateArchive`, `disableArchive`, `enableArchive`, `retryArchiveActivation`, `deleteArchive`, `freezeRollupArchive`,
  `unfreezeRollupArchive` and `rewindRollupWatermark` while the method cannot serve them (the **fallback**:
  `Methods:StreamData:Enabled=false`, or a tenant whose System.StreamData does not declare the method), and the deprecated mutations
  `recomputeArchive` and `backfillRollupFromSource` always (they never went through a method). Before, these calls ran the lifecycle
  service directly without the caller-tenant check, the data-permission check and the audit. Now `ArchiveMethodFallbackGuard`
  runs the caller-tenant check of the gateway (`CkMethodCallerTenantCheck`, including `TenantAuthorization:CrossTenantServiceClientIds`)
  and the data-permission check on the archive with the same rule and archive resolution as the method path, writes exactly one
  Method audit event per call (transport `fallback`, also for a refusal) and one WARN line (operation, method id, reason
  `switch-off` / `method-not-declared` / `not-routed`; never target id, parameters, user or token). **New refusals:** a token of
  another tenant (`403` / `METHOD_FORBIDDEN`, reason `tenant-not-allowed`, also while the HTTP tenant gate runs in LogOnly) and a
  caller whose data permission refuses the archive (`403` / `METHOD_FORBIDDEN`, reason `data-permission`; an archive the caller
  cannot see answers like a missing one), on REST and on the mutations, including `recomputeArchive` and
  `backfillRollupFromSource`. Authorised callers keep their answers (`204`, `400`, the job); the method path is unchanged. No
  option turns the checks off. The data-permission answer and the audit event of the gateway moved into the shared
  `CkMethodCallChecks`, which the gateway and the guard both use.
- AB#9056 New: `System.StreamData/RollupArchive.Recompute-2` and `BackfillFromSource-2` (System.StreamData 1.30.0, GraphQL
  fields `recompute2` / `backfillFromSource2`), the asynchronous recompute and backfill: the call returns an operation handle at
  once and `runtime.operations` shows the operation `RUNNING`, then `SUCCEEDED` with the job (`RecomputeJobInfo`) or `FAILED`
  with `STREAMDATA_RECOMPUTE_FAILED` (`jobRtId`, `reason`) for a job that ended Failed. `BackfillFromSource-2` reports the queued
  job (`QUEUED`, `jobRtId`) and follows it until it ended. The work runs detached from the caller in this service's operation
  runner (`AddCkMethodOperations`); roles as before (`StreamDataAdmin`), no right widened. `Recompute-1` and
  `BackfillFromSource-1` keep working and are deprecated; the mutations `recomputeArchive` and `backfillRollupFromSource` name the
  `-2` versions. The REST endpoints `POST {tenantId}/v1/streamdata/archives/{id}/recompute` and `/backfill-from-source` are
  facades of the `-2` methods: route, parameters and answer unchanged (`RecomputeJobInfo`, a Failed job with `200`, `204` for an
  empty source); `recompute` answers when the operation ended, `backfill-from-source` once the operation reported its queued job
  (bounded by `Methods:StreamData:BackfillQueueTimeout`, default 60 s, then `504` naming the operation). **Behaviour change on an
  error path:** recompute/backfill-from-source on a deleted or non-rollup archive now answers 400 (not found) instead of 200 with
  a Failed job (the gateway refuses the call before any job exists; no job is persisted, no operation accepted). The polling of
  the job and of the operation record retries transient read errors (`Methods:StreamData:OperationPollInterval` and
  `BackfillQueueTimeout` must be greater than zero, checked at startup). Other behaviour changes as for the lifecycle facades: one Method audit event per call (outcome `Accepted`), a data permission that refuses the rollup refuses the
  call (`403`), a token of another tenant is `403` `METHOD_FORBIDDEN` / `tenant-not-allowed`. No Sunset header. With
  `Methods:StreamData:Enabled=false`, or in a tenant whose System.StreamData is older than 1.30.0, the endpoints keep their direct
  call. Needs octo-construction-kit-engine with System.StreamData 1.30.0 (minEngineVersion 3.5.67).
- AB#9293 Fix (Security): `POST {tenantId}/v1/Models/ImportCk`, `ImportFromCatalog` and `ImportFromCatalogBatch` (and with them
  octo-cli, SDK and MCP) refuse every service-managed CK model - `System` and `System.*`, name compared case-insensitively -
  whatever its version (upgrade, same version, downgrade) and whoever calls, `forceBreakingUpdate` included: `403` problem
  details with `code: CK_SERVICE_MANAGED_MODEL`, `message` and `models`, logged at WARN; nothing is cached, queued or imported.
  The check reads the model the uploaded or catalog bytes actually parse to (every CK model entry of a zip, the requested and the
  loaded ids of a catalog import), and `ImportCk` caches exactly the bytes it judged. **Behaviour change:** before, a caller with
  `DataModelManagement` could replace a service-managed model with a self-built one (for example System.Identity without the
  write-channel restriction of AB#9291) or downgrade it explicitly; that was a bug. Service-managed models reach a tenant only
  through the services' embedded import (recovery: `ClearCache` / `ReRunTenantSetup`), blueprint and system import and tenant
  restore. Also fixed: a zip upload to `ImportCk` / `ValidateCk` was answered with 500 by the real serializer (the zip entry
  stream cannot be rewound); entries are buffered now. A file or zip entry that cannot be read as a compiled model is a `400`
  (was a `500` with the real serializer), and a zip model entry that cannot be read refuses the upload instead of being skipped.
- Refactor: the REST archive lifecycle and rollup endpoints (`POST {tenantId}/v1/streamdata/archives/{id}/activate`,
  `/disable`, `/enable`, `/retry`, `DELETE .../archives/{id}`, `POST .../archives/{id}/freeze`, `/unfreeze`, `/rewind`) and the
  deprecated mutations `activateArchive`, `disableArchive`, `enableArchive`, `retryArchiveActivation`, `deleteArchive`,
  `freezeRollupArchive`, `unfreezeRollupArchive` and `rewindRollupWatermark` call the Archive methods of System.StreamData
  (`Archive.Activate-1` … `RollupArchive.RewindWatermark-1`) through the method gateway and the in-process dispatcher instead
  of the lifecycle services: one Method audit event per call, the handler outside the request transaction. Routes, bodies,
  status codes and the mutation schema are unchanged; REST gets no Sunset header. Behaviour changes: a data permission that
  refuses the archive now refuses the call (REST `403` / `METHOD_FORBIDDEN`, before there was no data-permission check); a
  caller token of another tenant is refused by the method with `METHOD_FORBIDDEN` / `tenant-not-allowed` (REST `403` problem
  details) also while the HTTP tenant gate only logs; platform failures of the method answer with their documented codes
  (`METHOD_VALIDATION_FAILED` `400`, `METHOD_TIMEOUT` `504`, ...). With `Methods:StreamData:Enabled=false` (default true)
  the endpoints and mutations keep their direct lifecycle call, and so they do in a tenant whose CK model does not declare
  the method (System.StreamData older than the methods, or not resolved), instead of answering `403`.
- New: `System.StreamData/Archive.RedactHiddenColumns-2` (System.StreamData 1.29.0, GraphQL field `redactHiddenColumns2`), the
  redaction of Hidden archive columns with the columns the administrator confirmed: required `expectedColumns`; when the Hidden
  columns at execution time are not exactly that set, the call answers `STREAMDATA_REDACTION_COLUMNS_CHANGED` (parameters
  `expectedColumns`, `currentColumns`) and drops nothing. Same role (`StreamDataAdmin`), confirmation and result as `-1`, which
  is deprecated (it drops whatever is Hidden when it runs). Both handlers share one implementation. Needs System.StreamData 1.29.0
  (octo-construction-kit-engine).
- AB#8600 New: archive columns and computed columns as CK methods of System.StreamData 1.28.0, handled in-process like the
  other archive methods: `Archive.AddComputedColumn-1`, `AddColumn-1`, `RemoveComputedColumn-1`, `UpdateComputedColumnFormula-1`
  (answer `ArchiveTransitionResult`), `RetryComputedColumnBackfill-1` and `RepairComputedColumn-1` (answer the queued job as
  `RecomputeJobInfo` with `computedColumnName`). Role `StreamDataAdmin`, the mutations' error codes; a path that reaches a Hidden
  attribute is refused as with `addArchiveColumn`. Differences: `STREAMDATA_NOT_ENABLED` without stream data, and
  `STREAMDATA_ERROR` (engine message) for an unknown computed column in update, retry and repair, where the mutations answer
  their generic error (removing an unknown column changes nothing, as with the mutation). The mutations `addComputedColumn`, `addArchiveColumn`, `removeComputedColumn`,
  `updateComputedColumnFormula`, `retryComputedColumnBackfill` and `repairComputedColumn` keep working and are `@deprecated` with
  the method id, so every `streamData` mutation is deprecated now; a unit test fails for a new one without a method. The rollup
  methods' `RecomputeJobInfo` also carries `computedColumnName` (null for a rollup job). Needs System.StreamData 1.28.0
  (octo-construction-kit-engine with AB#8600).
- AB#6247 New: `System.StreamData/Archive.RedactHiddenColumns-1` (System.StreamData 1.27.0), the documented way out of an
  archive the engine set to `Failed` because a CK model change made one of its columns Hidden. **Destructive:** drops these
  columns and their stored values from the table and the definition, audited, and activates the archive again; requires
  `StreamDataAdmin` and `confirmDataLoss: true` (`STREAMDATA_CONFIRMATION_REQUIRED`), refused while a rollup aggregates a
  column (`STREAMDATA_REDACTION_BLOCKED`). Such a Failed archive now keeps answering stream-data queries for its history
  without the Hidden columns, and `Archive.StatusReason` / `Archive.HiddenColumns` say why. A CK model import in another
  service (identity, communication controller, platform services) now triggers the same re-check here through the
  tenant-update event. Needs octo-construction-kit-engine, octo-construction-kit-engine-mongodb and octo-common-services
  with AB#6247.
- AB#8998 Fix: the GraphQL schema build survives a CK cache unload during the build. When a `PreUpdateTenant` (CK import,
  revalidation) or the stale-type fallback unloaded the tenant's CK cache between the load and `Initialize`, the request
  failed with HTTP 500 "Schema creation failed" (inner "CkCache for tenant 'x' not found"; prod-2, tenant sbeg,
  2026-11-15). `SchemaContext` now builds once more from a fresh load when a `CkCacheException` meets a CK cache that was
  unloaded or reloaded during the build (WARN with AB#8998); one retry, no loop. A CK error on a cache that stayed
  loaded is not retried. AB#8667 covered only a reload. The schema build log line gains `attempt {Attempt}`.

- AB#8896 New: a paged runtime-entity query counts the matching entities only when the selection needs the total
  (Feature AB#8793). `runtime.<CkType>`, `runtime.runtimeEntities`, persisted query `rows` and transient query `rows`
  (standard queries) pass `includeTotalCount` to the engine: true when `totalCount` or `pageInfo` is selected or the
  query pages from the end (`last`/`before`); otherwise no count query runs and only the page is read. With the
  engine-mongodb change of the same story a paged query no longer loads every matching document (no `$facet`).
  Queries by `rtId`/`rtIds` and aggregation queries are unchanged. The engine now counts in a read of its own after
  the page, so entities deleted in between can report a total below the page end; the connection then reports the
  page end as the total (`ConnectionUtils.TotalCoveringThePage`) instead of dropping edges or failing the slice check.
  Needs octo-construction-kit-engine-mongodb with AB#8896.
- AB#8986 New (security): an administrator of a parent tenant calls `System.Bot/TenantRepository.Dump-1`, `Restore-1`,
  `ExportArchiveData-1` and `ImportArchiveData-1` on a registered child tenant with the parent's user token and reads those
  operations through `runtime.operations`, mirroring the REST jobs rule (octo-common-services `CkParentTenantAdministrationMethods`).
  The GraphQL endpoint carries the per-request predicate `GraphQlParentTenantAdministrationRequest` (only a single
  `application/json` POST made exclusively of those calls or operation reads). **Stricter:** `runtime.operations` no longer
  answers a user token of another tenant that is not a parent administrator of the route tenant (before, on hosts where the HTTP
  gate only logs, such a token read its own records there). Needs the octo-common-services package with AB#8986.
- AB#9099 Fix: the stream-data recompute integration tests follow the late-data rules of AB#9016 (engine: scoped, debounced
  recompute; engine-mongodb: in-place refresh of the affected series). Six tests of `RollupMultiSourceRecomputeTests` and
  `RollupLateDeliveryLastBucketTests` called the drain right after a late write, while the default
  `StreamData:Recompute:LateDataDebounce` of 5 min held the window back, so no recompute ran yet (main CI 70436). No recompute was
  lost: with the debounce at zero the late values land in the right buckets, the last hourly bucket before a pause included.
  `ImmediateSweepStreamDataFixture` now sets the debounce to zero, and the tests that check a late delivery also assert that the run
  refreshed only its series. The new `DefaultDebounceStreamDataFixture` keeps the production debounce:
  `RollupLateDeliveryDebounceTests` checks that the first drain holds a late delivery back, and `RollupManualWriteTests` moved
  there, so a manual write is still shown to run on the first drain. Tests only; production configuration and behaviour unchanged.

- AB#8966 New: blueprint uninstall reports what it erased and what it kept, and has a dry run. The engine now erases unedited
  tenant-owned seed entities on uninstall and keeps edited and referenced ones (octo-construction-kit-engine, same story). The
  uninstall result (`DELETE {tenant}/v1/blueprints/{name}`, GraphQL `blueprints { uninstall }`) gains `dryRun`,
  `deletedEntities` (key, ckTypeId, entityId, wellKnownName, tenantOwned) and `tenantOwnedKept` (the same identity plus `reason`
  `Edited` | `Referenced` | `NotComparable` | `EraseFailed` and `referencedBy`); identity only, never attribute values. New dry run:
  `POST {tenant}/v1/blueprints/{name}/uninstall/preview?cascade=` (same status codes as the uninstall, `DataModelManagementPolicy`)
  and the GraphQL argument `uninstall(dryRun: true)`. The dry run has a route of its own instead of a `DELETE` flag, so an
  asset repository without AB#8966 answers an empty 404 instead of ignoring the flag and uninstalling; "not installed" is a 404
  with an `OperationFailedErrorDto` message on both routes (was an empty 404 on `DELETE`). Additive; older clients keep working.

- AB#8722 Fix: the asset repository starts reliably on the first rollout of the System.StreamData archive methods (AB#8598), also with
  several replicas starting at once. On a system tenant without System.StreamData the import at startup unloaded the system tenant's CK
  cache (own import, or a cache that lacked the model another replica had just installed) and nothing loaded it again before the
  startup validation of the in-process method registrations, which reads only a loaded cache: the pod stopped with "the CK cache of
  tenant(s) 'octosystem' has no such method" and started after a restart (test-2, 2026-11-10). `SystemTenantStreamDataModelImport` now
  loads the cache after the import and checks that it holds the model; a cache loaded from the state before the import is loaded again.
  A registration for a method the model does not have still fails the start. Startup behaviour only; no CK model change.

- AB#8898 New: unbounded runtime-entity query guard at the GraphQL API boundary (Feature AB#8793). A query on
  `runtime.<CkType>`, `runtime.runtimeEntities`, persisted query `rows` or transient query `rows` that selects
  `items`/`edges`/`nodes` is unbounded when it has no `first` or a `first` above `RuntimeQueryGuard:MaxPageSize` (default 1000),
  unless it is a key lookup (`rtId`/`rtIds`) with at most that many keys; a `first` within the limit bounds the query whatever
  the key count. `RuntimeQueryGuard:Mode` (`OCTO_RUNTIMEQUERYGUARD__MODE`): `Off` (no
  check), `Warn` (default: the query runs, one warning log line per query and the counter `octo.asset.runtime_query.unbounded`,
  Prometheus `octo_asset_runtime_query_unbounded_total`, labels `tenant`, `ck_type`, `client_id`, `mode`) or `Enforce` (refused
  with `ASSET1007` before the entities or rows are read, message naming CK type and limit, `extensions.errorId` and `extensions.parameters`;
  never capped). totalCount-only selections and aggregation queries are always bounded; in-process engine
  calls (`ITenantRepository`) are never checked or counted. The asset repository has no REST runtime-entity query endpoint (REST
  exports are background jobs), so REST needs no guard. ASSET1007 moves to the coded error contract of AB#6244 when it exists.
  See `docs/runtime-query-guard.md`.
- AB#8895 New: a runtime-entity query that selects only `totalCount` (no `items`, `edges`, `pageInfo`, `aggregation` or
  `fieldAggregations`; aliases and `__typename` allowed) is counted on the server without loading any document - the typed
  query (`runtime.<type>`), the generic `runtime.runtimeEntities(ckId: ...)` and the `rows` of a simple persistent query.
  The count is the same as with items selected (data permissions, filters, search and the archived flag apply; paging
  arguments do not change a total count). Before, such a query without `first` loaded every matching document into the
  asset repository (ASSET1002 OUT_OF_MEMORY on large entities, AB#8793). Needs octo-construction-kit-engine-mongodb with
  AB#8895 (`ITenantRepository.CountRtEntitiesByTypeAsync`, `CountRtEntitiesGraphByTypeAsync`).
- AB#8778 New: blueprint update preview and result carry two more tenant-owned lists, `TenantOwnedRefreshed` (unedited
  tenant-owned seed entities that receive the changed seed; not in `Safe` mode) and `TenantOwnedUpdateAvailable` (entities the
  update keeps although the seed changed, because their content differs from the installed seed or the comparison was not
  possible; subset of `TenantOwnedSkipped`) - REST `BlueprintUpdatePreviewDto` / `BlueprintUpdateResultDto`,
  GraphQL `previewUpdate` / `applyUpdate` (`tenantOwnedRefreshed`, `tenantOwnedUpdateAvailable`). Additive, empty by default.
  Needs octo-construction-kit-engine with AB#8778.
- AB#8599 New: rollup control and recomputation as CK methods of System.StreamData 1.25.0, handled in-process like the AB#8598
  archive methods: `RollupArchive.Freeze-1`, `Unfreeze-1`, `RewindWatermark-1` (answer `ArchiveTransitionResult`),
  `Recompute-1` and `BackfillFromSource-1` (answer `RecomputeJobInfo`, synchronous like the mutations; `BackfillFromSource-1`
  answers no job - `value` is null - when the source holds no data to backfill, so there is nothing to poll). Role `StreamDataAdmin`,
  the mutation's error codes. The mutations `freezeRollupArchive`, `unfreezeRollupArchive`, `rewindRollupWatermark`,
  `recomputeArchive` and `backfillRollupFromSource` keep working and are `@deprecated` with the method id. Needs System.StreamData
  1.25.0 (octo-construction-kit-engine with AB#8599).
- AB#8707 Fix: the archive create methods (`TimeRangeArchive.CreateArchive-1`, `RollupArchive.CreateArchive-1`) bind the generated
  parameter records of System.StreamData (`TimeRangeArchiveCreateArchiveParameters`, `RollupArchiveCreateArchiveParameters`); the
  plain look-alike classes of AB#8598 are removed. Behaviour unchanged (same validation, same source rules, same answers). Needs
  octo-common-services with AB#8707 (`CkMethodJson` binds record arrays of generated records).
- AB#8776 Fix (security): the CK method gateway refuses a caller token of another tenant first, before the role check, the target
  load and the parameter validation: `METHOD_FORBIDDEN` with `reason = tenant-not-allowed` for an existing and a missing target, a
  missing role and invalid parameters alike (before: `METHOD_TARGET_NOT_FOUND` or a role refusal told the caller whether an entity
  exists in a tenant it has no access to). Same rule as the in-process filter of AB#8711 (allow-listed service clients pass),
  independent of the HTTP tenant gate's mode. Needs octo-common-services with AB#8776 (`CkMethodCallerTenantCheck`). Test
  principals of the method tests now carry `tenant_id`, as every identity token does.
- AB#8711 Refactor: the archive CK methods (AB#8598) no longer check the caller tenant themselves; `ArchiveMethodCallerTenantGuard`
  is removed. The check moved into the in-process transport of octo-common-services (`CkMethodCallerTenantFilter`), which applies
  the same rule to every in-process method of this service before any handler runs: a caller token issued for another tenant is
  `METHOD_FORBIDDEN` with `reason = tenant-not-allowed`, also while the HTTP tenant gate only logs; clients on
  `TenantAuthorization:CrossTenantServiceClientIds` keep working. Answer unchanged for the archive methods (code and reason; the
  error now also names `methodId`). Needs octo-common-services with AB#8711.
- AB#8709 Fix (security, **breaking for callers without the role**): the stream-data REST endpoints that change an archive or
  its columns require the tenant role `StreamDataAdmin` on top of the `octo_api` scope (new `StreamDataAdministrationPolicy`),
  the same rule as the `streamData` GraphQL mutations and the Archive CK methods. Covered: archive lifecycle
  (`activate`, `disable`, `enable`, `retry`, `DELETE archives/{id}`), rollup `freeze` / `unfreeze` / `rewind` / `recompute` /
  `backfill-from-source`, `POST rollups/repair` (also the dry run), computed columns (add, formula change, remove, retry, repair)
  and `POST archives/{id}/columns`. Before, they carried the scope-only `TenantAssetApiReadWritePolicy`, so any `octo_api` token
  without a stream-data role could activate, disable and delete archives (reproduced on test-2). **Callers without
  `StreamDataAdmin` now get `403`** with `{"message": "...", "code": "StreamDataAdminRequired"}` and nothing changes; grant the
  role to users and client-credentials clients that run these calls (the group `TenantOwners` carries it). Unchanged: tenant
  `enable` / `disable` (`TenantManagement`), `insert` / `insertTimeRange` (scope for automated points, `StreamDataAdmin` for
  manual points, AB#8590) and the reads.
- AB#8705 New: the asset repository tells the CK engine whether a write comes from a person or a service client.
  `GraphQL.Helpers.GetSecurityContext` sets `RtSecurityContext.PrincipalKind` from the token (`Security/CallerPrincipalKind`):
  user tokens (authorization code, device code, cross-tenant token exchange) are `Interactive`; client-credentials tokens
  (no `sub`), delegated/on-behalf-of and impersonated tokens (`act` or `amr` `delegation`/`impersonation`) are `Client`
  (decision Odin 2026-11-10); a token with neither `sub` nor `client_id` is `Unknown`. It covers GraphQL, REST and the
  ImportRt user path (`ImportRtCommandRequest.InitiatedByPrincipalKind`, consumed by bot services). CK types with a
  `writeAccess` block (engine AB#8574) refuse `Client`/`Unknown` writers as declared (message 144, nothing persisted);
  unrestricted types are unaffected. No identity change. Docs: `docs/principal-kind.md`. Needs the engine with
  `RtPrincipalKind` (octo-construction-kit-engine #362), engine-mongodb #240 (persists the block) and common-services
  `ImportRtCommandRequest.InitiatedByPrincipalKind`.

- AB#8679 Fix: when the archive write stays incomplete (CrateDB did not store every row, also after one retry), `insert` and
  `insertTimeRange` answer 503 with a short `application/problem+json` body (`archiveRtId`, `rowsInAffectedWrite`,
  `rowsNotStored`) and `Retry-After: 30`. The counts belong to the one write statement that failed, not to the request;
  other points of the request may have been stored, so the caller reloads before retrying. The body no longer carries the exception text with the internal `schema.table` and the CrateDB breaker
  detail; the full detail is logged server-side.
- AB#8590 Fix: `insert` and `insertTimeRange` answer 400 instead of 500 for an `archiveRtId` that is not a runtime id (naming
  the field), for a point `rtId` of `insertTimeRange` that is not one (naming the point and the field, like `insert`), and for a
  `null` array element (`Point i is null.`); nothing is read or written.

- AB#8667 Fix: the GraphQL schema of a tenant follows its CK cache. The cached schema remembers the CK cache load it was
  built from and is rebuilt when the cache was unloaded or reloaded since - also when no `PosUpdateTenant` reached this
  process (a reload by the AB#5415 fallback or the display-rule sweeper, or an event published before the service listened
  to the bus at start). Before, a schema built at start from a cache that predated another service's import (e.g. the
  System.StreamData bump that adds the time-range archive types) stayed without the new types until a manual ClearCache,
  and Studio showed "Failed to load archive content". An unchanged cache keeps the cached schema. Needs engine-mongodb
  AB#8667 for the cache itself to drop the stale model at start.

- AB#8622 Fix: a manual point of `insert` and `insertTimeRange` may leave the ranking columns out (the column keys of the
  archive's `ConflictPrecedence`); they keep their stored value. Every other ingested column still has to be named (AB#8590).
  Before, a correction of a row whose ranking column is stored as NULL was impossible: naming the column needs a value, and
  `null` is refused. The null-refusal message no longer tells a manual point to send a value only.
- AB#8622 Fix: `insert` and `insertTimeRange` refuse an explicit `null` on a ranking column (a column key of the archive's
  `ConflictPrecedence`; `$Origin` is no column) with 400 naming the point and the key; nothing of the batch is written. Applies to
  automated and manual points (`ArchivePointValidation.CheckColumns`, keys matched like the storage column). The engine refuses it
  as well (engine-mongodb AB#8622). A ranking column the point leaves out keeps its stored value, and the conflict guard compares
  the point against that merged value. **Behaviour change:** a REST caller that sent `DataQuality: null` or
  `SourceDocumentDate: null` to a ranked archive now gets 400; a manual point leaves such a column out instead (see the
  ranking-column exemption above).
- AB#8622 Docs: `insert` and `insertTimeRange` name the absent-versus-null rule of the archive writes (engine-mongodb AB#8622):
  an attribute the point does not name keeps the stored value of its column, an attribute sent as `null` clears it, and a
  new row stores NULL for every column the point does not name. **Behaviour change for automated points** (no code change
  here, it comes with the engine package): a partial re-delivery no longer clears the columns it did not send. The REST
  body keeps the two apart (`RtAttributesConverter` keeps a JSON `null` as a key with a null value). Manual points must
  still name every ingested column (AB#8590): a manual point protects the whole row.
- AB#8590 Fix: `insertTimeRange` refuses unknown and computed columns and sub-millisecond windows, with the same rules as the raw
  `insert` (shared `ArchivePointValidation`). A key that is no ingested column of the archive, a computed column, or a second key for
  the same column used to be dropped by the repository while the call answered 200, so a manual correction looked stored. Such a
  point, and a `from` or `to` that is missing or has sub-millisecond precision, now answers 400 naming the point and the field, and
  nothing of the batch is written. Applies to automated and manual points; REST callers that send extra keys must drop them
  (pipeline nodes write through the repository and are not affected). `from`/`to` without offset are read as UTC, with offset converted.
- AB#8590 Fix: `insertTimeRange` refuses a manual point that leaves columns out. The time-range upsert writes every ingested
  column of the archive and binds an unsent attribute as NULL, so a manual correction that sent only the changed column
  silently cleared the stored values of the other columns. A point with origin `manual` must now name every ingested column
  (explicit `null` allowed), exactly like the raw `insert`; otherwise the batch answers 400 listing the missing columns and
  nothing is written. Same check as the raw endpoint (`ArchivePointValidation`, shared). Automated points are unchanged.
  Callers that send manual points (Studio sends the whole row) must send every column.
- AB#8590 New: `POST {tenantId}/v1/streamdata/archives/{archiveRtId}/insert` writes and corrects rows of a raw archive with
  `origin` (`manual` | `automated`) and an optional `reason`, through the existing raw `IStreamDataRepository.InsertAsync` (origin,
  writer, manual protection and write result since AB#5968). Row identity: archive + `rtId` + `timestamp` (UTC, milliseconds);
  protection is per row. A manual point must name every ingested column (explicit null allowed). Client errors (invalid id,
  origin, reason without manual, token without writer, ckTypeId mismatch, unknown or computed column, sub-millisecond timestamp,
  time-range or rollup archive, value not fitting its column) answer 400 naming point and field; 200 with the write result, 204
  for an empty batch, 409 when a manual row was not stored. The ckTypeId check of `insertTimeRange` is shared, unchanged.
- AB#8590 New (security): a write with origin `manual` - on the new `insert` and on the existing `insertTimeRange` - needs the
  tenant role `StreamDataAdmin` (the role Studio checks for corrections) besides the write scope; without it the whole batch
  answers 403 `ForbiddenErrorDto` naming the role and nothing is written, also when it mixes manual and automated points.
  Automated writes keep the scope-only check (`TenantAssetApiReadWritePolicy`), so pipelines and adapters are unaffected.
  **Before the rollout**, grant `StreamDataAdmin` to every user or client that sends manual points over REST (pipeline nodes
  write through the repository and are not affected).

- AB#8598 New: the archive lifecycle as CK methods of System.StreamData 1.24.0, handled in-process (`StreamData/Methods/`):
  `Archive.Activate-1`, `Disable-1`, `Enable-1`, `RetryActivation-1`, `DeleteArchive-1`, `TimeRangeArchive.CreateArchive-1`,
  `RollupArchive.CreateArchive-1`. Same engine calls, result shapes and STREAMDATA_* error codes as the mutations; role `StreamDataAdmin`
  (METHOD_FORBIDDEN without it). The seven `streamData` mutations they replace keep working and are deprecated with
  `Use <method id>`. Switch `Methods:StreamData:Enabled` (default true). At startup the embedded System.StreamData is imported into the
  system tenant (Order 12) so the registration validation finds the methods. Needs the engine package with System.StreamData 1.24.0.
  A caller token of another tenant is refused with `METHOD_FORBIDDEN` / `tenant-not-allowed` (claim rule of the bus host, also
  while the HTTP tenant gate runs in LogOnly).

- AB#8647 New: the transient `downsampling` query takes the optional argument `groupByColumnPaths: [String!]` (supported:
  `["rtId"]`) and returns one row per series and bin instead of one total per bin. The value goes to the engine's
  `StreamDataDownsamplingQueryOptions.GroupByColumnPaths` (AB#7360); the series key is the cell `rtId` after `timestamp` and the
  first entry of `columns`. With local-day bins (`timeZone` / `binOrigin` / `binInterval`) every series gets every bin of the range,
  an empty one with `COUNT` 0 and the other aggregations null, on raw archives and on `CalendarDay` rollups (a series without data in the
  whole range gets no rows; the engine builds the whole result and refuses more than 100,000 bins x series rows, independent of the
  page size); with fixed-width bins (`limit`) there is no per-series fill and no such cap, an empty bin stays one row with a null `rtId`. `totalCount` and paging count series x bins. Other paths are refused with an error that names them (the engine's downsampling row carries
  no other group value; use `groupingAggregation`). Additive: without the argument the query, its engine call and its cells are
  unchanged; the simple-downsampling path (AB#4233) keeps its cells. Code `GraphQL/StreamDataDownsamplingGroupColumns`. Tests
  `UnitTests/GraphQL/StreamDataDownsamplingGroupColumnsTests`, `IntegrationTests/StreamData/DownsamplingGroupByGraphQlTests`
  (3 series x gas days 23/24/25, empty gas day Count 0 on raw and rollup, paging, ungrouped unchanged, introspection).

- AB#8559 Fix (security, staged): stream-data reads require one of the tenant roles `StreamDataReader`, `StreamDataWriter`
  or `StreamDataAdmin`. Until now every authenticated token of a tenant read all stream data, because the GraphQL endpoint only
  requires an authenticated user and the data-policy check (AB#4973) is open for CK types without a policy; the seeded role
  `StreamDataReader` was never checked. The requirement covers every stream-data read resolver (transient `simple`,
  `aggregation`, `groupingAggregation`, `downsampling`, the persisted `streamDataQuery` and its `rows` / `aggregations`; all go
  through `DataPermissionStreamGuard.EnsureStreamReadAllowedAsync`, the role check runs before the data-policy check) and is
  staged by `StreamDataReadAuthorization:RoleEnforcement` (env `OCTO_STREAMDATAREADAUTHORIZATION__ROLEENFORCEMENT`):
  `Off` (unchanged), `Warn` (**default of this release**: the read goes ahead and a warning names tenant, query kind, subject
  and client id, once per caller, tenant and query kind within `StreamDataReadAuthorization:WarnLogInterval`, default 1 h) and
  `Enforce` (refused with the GraphQL error code `StreamDataReadRoleRequired`). In-process executions without a principal and
  system security contexts always read. **Before switching an environment to `Enforce`**, every caller of the warn log must
  hold a stream-data role. Only callers that read stream data **through the asset-repository API with their own token** are
  affected: app clients and service accounts that call the GraphQL API with a client-credentials token, and Grafana / Excel /
  Studio users that read time series. Pipelines the mesh adapter runs (e.g. EC allocation, billing, simulation) read archives
  in-process through the engine and never reach this gate (corrected by AB#8583). **Operator note:** pipeline service accounts
  need no manual grant - the communication controller adds `StreamDataReader` to declarative pipeline service accounts on
  reconcile (AB#8563), and identity grants it to legacy `octo-pipeline-sa-*` accounts at every tenant setup (AB#8581); the
  manual `octo-cli -c AddClientToRole ... StreamDataReader` step is no longer needed once those versions run and a
  reconcile or tenant setup has granted the role (until then the account may lack it and its reads fail under `Enforce`).
  Archive metadata queries (`rollupsFor`, `coverageFor`, `recomputeJobsFor`, `archivesStorageStats`, `rollupQueryMetadata`, `resolveSeriesQuery`) are not gated. Tests
  `UnitTests/GraphQL/StreamDataReadRoleGateTests`, `IntegrationTests/StreamData/StreamDataReadRoleGateTests` (mode x caller x
  query kind).
- AB#8529 New (**breaking change for external clients**): changing a tenant's data model requires the tenant role
  `DataModelManagement`. `DataModelManagementPolicy` is now scope `octo_api` AND the role (central `AddTenantRolePolicy`; until now
  it was scope-only, so every `octo_api` token passed it), and it guards `Models/ImportCk` (before: any read-write token),
  `Models/ImportFromCatalog`, `Models/ImportFromCatalogBatch` (octo-cli `FixAll`), `blueprints/apply`, `blueprints/updates/apply`,
  `DELETE blueprints/{name}` (before: any read-write token) and the CK model / blueprint catalog refresh endpoints. The GraphQL
  blueprint mutations `install`, `applyUpdate`, `uninstall` require `DataModelManagement` in addition to `AdminPanelManagement`.
  A caller without the role gets `403` with `{"message": "...", "code": "DataModelManagementRequired"}` (GraphQL: error code
  `DataModelManagementRequired`) and nothing changes. Members of `TenantOwners` (tenant creators, provisioned administrators,
  scratch-tenant creators) already hold the role; other users and client-credentials clients that import models or install
  blueprints must be granted it (`octo-cli -c AddUserToRole -un <user> -r DataModelManagement`, or a group that carries it).
  Service-internal installs (service CK models, service-managed blueprints) run in-process and are not affected. Needs
  octo-common-services with the AB#8529 error code. Tests `UnitTests/Configuration/DataModelManagementAuthorizationTests`,
  `UnitTests/GraphQL/BlueprintsMutationCkUpgradeBlockedTests`.
- AB#6926 New: the GraphQL CK meta reports the execution mode of a method. `CkMethodExecution.mode: String!` is the effective
  mode: `sync` (default when undeclared, also for tenant documents written before the field) or `async` (the call returns an
  operation handle once the handler accepted the work; `timeoutSeconds` bounds that accept step). Additive on the v2-only meta
  type; queries that do not select the field are unchanged. Test `IntegrationTests/GraphQL/CkV2/CkMetaIntrospectionTests`
  (async `IssueToken-1`, explicit sync `ResetPassword-2`, undeclared `Touch-1`, a query without the field).
- AB#8322 Fix: a query-row update of a record member keeps the other members of the record. `runtimeQuery(rtId) { update }`
  writes cells such as `detail.label`, `detail.inner.text` or `entries[0].label`; the update document held only the cell values,
  so the whole stored record was replaced and every member the row did not carry was lost - the `MethodOnly` and `Hidden` members
  the caller can neither see nor write, `ReadOnly` ones and visible siblings alike. The stored value of each record (or record
  array) attribute whose member a cell writes is now copied into the update first (`GraphQL/Mapping/QueryRowRecordMerge`, without
  Secret members, which the engine carries over), so a cell changes exactly its path. Record array elements are addressed by
  position and changed in place (with or without a record key; before, such a cell failed with `MAPPING004`). An explicit value
  for a protected member is still refused with `ATTRIBUTE_NOT_WRITABLE`. Tests `UnitTests/GraphQL/QueryRowRecordMergeTests`,
  `IntegrationTests/GraphQL/CkV2/QueryRowRecordMemberPreservationTests` (test record `AccessTestKeyedDetail`).
- AB#8355 Refactor: `PersistedQueryLookup` (AB#8273) delegates to the engine's `GetActiveRtEntityByRtIdAsync`, the same rule the
  mesh-adapter node `GetQueryById@1` and the MCP persisted-query tools use now. Behaviour unchanged.
- AB#8331 New: repair of an active computed column. `POST streamdata/archives/{archiveRtId}/computed-columns/{name}/repair?from=&to=`
  and the GraphQL mutation `repairComputedColumn(rtId, name, from, to)` queue a recompute job that re-evaluates the rows whose
  cell is NULL although an operand of the formula is not NULL (default range: first row to now); the column stays Active, the job
  appears in the recompute jobs with `computedColumnName`. Additive (new endpoint and mutation). With the engine of AB#8331 a
  computed-column backfill no longer runs out of memory on multi-million-row archives (mXparser formula parsed once per thread
  instead of per row) and an evaluation aborted by an exception is never stored as NULL: ingest fails the write, the backfill retries
  the page once and then fails its job with the affected time slice in the reason. With mXparser 4.4.2 (BSD-2, engine change of AB#8364) there is no license warning.
- AB#8273 Fix: a deleted persisted query no longer runs. The default delete archives a query entity (`rtState = Archived`), and
  the lookup by id returned it anyway, so `streamData.streamDataQuery(rtId)`, `runtime.runtimeQuery(rtId)` and the query-row
  mutations `runtimeQuery(rtId) { create / update }` kept working for anyone who knew the rtId while the query lists no longer
  showed it (found on test-2 `energyiq`). They now answer the not-found error of a query that never existed
  (`RtQuery with id '…' not found` / `Query with id '…' not found`, code `GraphQlModelValidationErrors`) and no row. There is no
  query-definition cache: every execution reads the stored query, so an update is visible at once on every replica.
  `GraphQL/Utils/PersistedQueryLookup`; tests `UnitTests/GraphQL/PersistedQueryLookupTests`,
  `IntegrationTests/StreamData/DeletedPersistedQueryTests`.
- AB#8275 New: the REST rollup list `GET streamdata/archives/{archiveRtId}/rollups` returns `referenceTimeZone` and
  `dayStartOffsetMs` per rollup, with the same values as GraphQL `rollupsFor` (null when the rollup has none). Additive JSON
  fields; the other fields and the response shape are unchanged. SDK clients read them once `RollupArchiveInfoDto` carries them
  (octo-sdk change of AB#7362); then octo-cli `ListRollupsForArchive` and MCP `list_rollups_for_archive` can show a gas-day
  rollup (`Europe/Vienna`, `21600000` = 06:00).
- AB#7361 New: gas days through GraphQL. `createRollupArchive` takes the optional `dayStartOffsetMs` (local day start of a
  `CALENDAR_DAY` rollup in ms after local midnight in `referenceTimeZone`, e.g. `21600000` = 06:00); the engine validates it at
  create time and an invalid value (outside `[0, 86400000)`, not a whole minute, another alignment, a chained rollup with another
  day start or zone) is refused as STREAMDATA_ERROR naming `DayStartOffsetMs`; an unknown `referenceTimeZone` now answers
  a message naming the field instead of the masked "An error occurred". `rollupsFor` returns `dayStartOffsetMs`.
  The transient `downsampling` query takes `timeZone`, `binInterval` (whole days) and `binOrigin` (`HH:mm`): with any of them the
  bins are local days (23/24/25 h across DST, cut like `CALENDAR_DAY` rollups) and `limit` is no longer required (it became
  optional; without the new arguments it is still required). `resolveSeriesQuery` takes `dayStartOffsetMs` or `binOrigin` and sets
  the engine's `QueryDayStartOffsetMs`, so a gas-day request is answered from the gas-day rollup and a midnight request never from
  gas days (before, every request counted as a midnight request). Invalid arguments are refused naming the argument. The schema
  change is additive (new optional fields and arguments, `limit` relaxed from `Int!` to `Int`). Persisted `RtDownsamplingSdQuery`
  keeps its shape. Raw-archive local-day bins need the engine-mongodb package of AB#7360.
- AB#8228 Fix: the asset repository recovers without a restart after a tenant's MongoDB user was dropped and re-created. A request that
  fails with a MongoDB authentication error (error 13 / 18, failed SCRAM) evicts the tenant's cached MongoDB clients, at most once per 15 s and
  tenant, so the next request authenticates anew. GraphQL errors never reach the HTTP pipeline and resolvers map their own exceptions, so the
  eviction is called from the central error mapping (`HandleException`) and from the unhandled-exception hook.
  Needs the common-services package of AB#8228 (`TenantDatabaseUserHealer.EvictOnAuthenticationFailureAsync`).
  Round 3: the CK model observability sweep (background read per tenant) evicts on an authentication failure too; REST controllers that answer
  their own 500 (e.g. `ModelsController`) are covered by the common-services result filter (`TenantPoolEvictionResultFilter`).
- AB#8168 Fix: an aggregation with several STATE_DURATION columns on the same attribute (for example state 0 and state 100) no longer
  fails with ASSET1002. A single STATE_DURATION column keeps the result key `<attribute>_stateduration`; when the same attribute has
  several, each key carries its comparison value (`position_stateduration_0`, `position_stateduration_100`; rule:
  `StreamDataAggregationOutputNaming` in the engine: the comparison value is trimmed and lower-cased, ASCII letters and digits are kept,
  `-` becomes `neg`, every other character becomes `_`, runs of `_` are collapsed and leading/trailing `_` removed, a value with nothing left
  becomes `x`; `low  power` gives `low_power`, `-1.5` gives `neg1_5`).
  Clients that read the result by key must use that key for those columns. Needs the engine package of AB#8168.
- AB#7812 New: Stream-data queries return attributes of the anchor entity of a row as columns. A column `anchor.<attributePath>`
  in the column list of a simple stream-data query (persisted `SimpleSdQuery` and transient `simple`, on raw, time-range and
  rollup archives) shows an attribute of the entity the row's `rtId` points at, for example the OBIS code and the unit of an
  energy measurement. Enum values come as names (`resolveEnumValuesToNames`), the anchors of one page are read in one query with
  the caller's data permissions (a hidden or missing anchor gives null cells), and an unknown path is refused with an error that
  names the column and the CK type. Display only in v1: an anchor column in a filter, sort order, aggregation, grouping or
  downsampling query (also a downsampling mode on `rows`) is refused, and Hidden and Secret attributes of the anchor cannot be shown. The value is the current value of the anchor. No CK model, CrateDB or rollup change; queries
  without anchor columns behave as before.
