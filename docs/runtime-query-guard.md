---
description: Unbounded runtime-entity query guard: scope, classification, configuration, log and metric, error ASSET1007 and how to page.
background: true
---

# Unbounded runtime-entity query guard

One query over a CK type with large attributes (for example `Basic.Energy/EdaMessage` with ~72 KB of raw XML per entity) that
loads every matching entity can exhaust the memory of the asset repository and cause 503s for every tenant.
The guard finds such queries at the API boundary and, once switched to `Enforce`, refuses them before the entities are read.

## Scope: the API boundary only

The guard wraps the resolvers of the GraphQL entry points that load runtime entities:

| Entry point | Example |
|---|---|
| `runtime.<CkType>` | `runtime { basicEnergyEdaMessage { items { rtId } } }` |
| `runtime.runtimeEntities` | `runtime { runtimeEntities(ckId: "Basic.Energy/EdaMessage") { items { rtId } } }` |
| persisted query rows | `runtime { runtimeQuery(rtId: "…") { items { rows { items { … } } } } }` |
| transient query rows | `runtime { transientQuery { simple(…) { items { rows { items { … } } } } } }` |

SDK, CLI and MCP tools reach the asset repository through these entry points and are covered. The schema visitor
`GraphQL/Utils/RuntimeQueryGuardSchemaVisitor.cs` wraps only these fields when a tenant schema is built; every other field
resolves without overhead.

Not covered:

- **In-process engine calls** (`ITenantRepository` inside a service: communication controller, background jobs, blueprint
  install, CK migrations) are never checked, refused, logged or counted (decision 2026-11-12).
- **REST**: the asset repository has no REST endpoint that queries runtime entities. `Models/ExportRtByQuery` and
  `Models/ExportRtByDeepGraph` enqueue background export jobs (bot services), which are internal callers.
- `runtime.byInterface` is bounded by its required `take` (at most 1000).
- To-one navigations inside an entity (see below).
- Association columns of persisted and transient queries (`QueryColumnPathResolver`, `RtQueryRowDtoType`): the rows are
  paged by the guarded `rows` connection, the association values of one row are not.

## Navigations inside an entity

Navigation connections inside an entity load the associated entities of each parent and are checked with the same rules
as the entry points above:

| Navigation | Example | To-one when |
|---|---|---|
| typed navigation field | `children(ckTypeIds: […]) { items { … } }`, `parent(…)` | every association behind the field name has the multiplicity `One` or `ZeroOrOne` (from the CK model, when the schema is built) |
| generic `associations` of a typed entity | `associations(roleId: "System/ParentChild", direction: INBOUND, ckId: "…") { items { … } }` | the role's multiplicity in that direction is `One` / `ZeroOrOne` (tenant CK cache) |
| `associations { targets(…) }` of a generic entity | `runtimeEntities(…) { items { associations { targets(…) { items { … } } } } }` | as above |
| `associations { definitions(…) }` of a generic entity (association records) | `definitions(roleId: "…", direction: INBOUND) { items { targetRtId } }` | as above; without `roleId` never |

- **To-one navigations are exempt** in every mode: they return at most one entity per parent. `parent` (System/ParentChild
  outbound) is to-one, `children` is to-many.
- **To-many navigations** are bounded only by `first` ≤ `MaxPageSize`, a key lookup (`rtId` / `rtIds` with at least one and
  at most `MaxPageSize` keys) or a selection without `items` / `edges` / `nodes` (`totalCount` only). `rtId: null`,
  `rtIds: null` and `rtIds: []` are **no** key lookup on a navigation: unlike the entry points, the navigation resolver
  then loads every target. `definitions(relatedRtId: …)` counts as a key lookup of one key.
- **Fail closed**: whatever is not provably to-one counts as to-many - `includeIndirect: true` (all ancestors or
  descendants), an unknown or malformed role, `direction: ANY`, a field without multiplicity metadata.
- The field is checked where it is declared (the resolver of the entity type), so aliases, fragments, inline fragments on
  interfaces or unions, `first` from a variable, mutations and subscriptions that return entities, and navigations nested
  inside navigations are all covered.
- **Once per operation**: a navigation is resolved once per parent entity. Its decision is taken once per operation,
  mode, response path (list indices left out) and facts (CK type, reason, `first`, keys): one warning and one metric
  increment, whatever the number of parents. Type-specific variants of one response path (fragments on the members of a
  union) are decided each with their own facts. The mode is read on every call, so a switch to `Enforce` applies at once,
  also on a user context that outlives one operation (a subscription connection, a batched request). In `Enforce` every
  parent's navigation is refused with `ASSET1007` and the same error id, before its load is queued; the parents themselves
  (paged by their own connection) are returned.
- Code: `RuntimeQueryGuard.CheckNested` / `IsToOneNavigation`; the fields carry the metadata `Statics.NestedNavigation`
  (and `Statics.NavigationToOne` for typed navigations), which the schema visitor wraps.

Log line of a navigation (the field path uses field names, not aliases):

```
Unbounded nested navigation (NoFirst) at runtime.basicEnergyCommunity.items.children on CK type System/Entity-2 in tenant
<tenant>: requested first (null), keys (null), limit 1000, entry point NestedTypedNavigation, operation Communities, client
octo-studio, mode warn, error id 3f2c…
```

The metric is the same counter with the same labels; `ck_type` is the navigation's target type (for typed navigations the
base type of the association, for generic ones the `ckId` argument when it is a type of the tenant, otherwise `unknown`;
for `definitions` the type of the parent entity).

Counting the targets of a navigation: a navigation connection that selects `totalCount` and/or `pageInfo` and no
`items`, `edges`, `nodes`, `aggregation` or `fieldAggregations` (typed navigation fields, `associations(…)` of a typed
entity, `associations { targets }` of a generic entity, each also with `includeIndirect: true`) asks the engine for its
count-only form (`take: 0`,
`ResolveConnectionContextExtensions.GetAssociationTake`), which returns no target document to the asset repository -
with or without `first`, so `children { totalCount }`, `children(first: 0) { totalCount }` and
`children { totalCount pageInfo { hasNextPage } }` cost the same. Its `pageInfo` follows from the total and the paging
arguments, because the cursors are offsets: `hasNextPage`, `hasPreviousPage`, `startCursor` and `endCursor` are the
values the item selection reports for the same `first`, `after`, `last` and `before`
(`ConnectionUtils.ToCountOnlyOctoConnection`). Two exceptions, both kept on purpose: `after` without
`first` is answered here, while the item selection of a navigation refuses it (`PagingNeeded`, or `ASSET1007` in
`Enforce` because items without `first` are unbounded) - a selection that loads nothing has nothing to page. An
`after` cursor at or past an origin's total answers an empty page in both selections (see "How to page and
count"). For the direct navigations the
count runs on the server as described next; for an indirect navigation the engine still walks the association graph
and matches every target with its filters, but reduces each matched target to its `_id` inside the lookup
(`MultipleOriginIndirectAssociationsRtQuery`, `take: 0`), so no target document is grouped or returned.
On the server the count of a direct navigation differs by filter: without a security, id or
field filter on the targets, a
dense origin (more edges than the engine's threshold) is counted on the edge index alone; with such a filter (a
restricted data permission or a `fieldFilter`) every edge runs an `_id` probe of its target in the count pipeline, which
reads the target on the server and keeps only its `_id` (no dense shortcut), so a large filtered association costs one
target read per edge. With a geospatial filter the engine counts on its item path for one item. Such a selection is
bounded and never refused.

The same holds for the entry points `runtime.<CkType>` and `runtime.runtimeEntities`: `totalCount` and/or
`pageInfo` without items are answered by the server-side count (`CountRtEntitiesByTypeAsync`), which loads no document,
with the `pageInfo` of the item selection for the same paging arguments. A key lookup of an entry point (`rtId` /
`rtIds`, any number of keys) with such a selection - also `__typename` alone - asks the repository for its count-only
form (take 0): the matching keys are counted on the server and no document is loaded.

Behaviour per form (selection without items and without `first`):

| Form | `totalCount` / `pageInfo` | `aggregation` / `fieldAggregations` |
|---|---|---|
| indirect navigation of a typed entity (`associations(…, includeIndirect: true)`) | count-only, loads no target | not in the schema (generic connection) |
| indirect navigation of a generic entity (`associations { targets(…, includeIndirect: true) }`) | count-only, loads no target | not in the schema (generic connection) |
| top-level `runtime.<CkType>` (also with `rtId` / `rtIds`) | server-side count, loads no document | without a key lookup unbounded (`NoFirst`): warned in `Warn`, refused with `ASSET1007` in `Enforce`; a key lookup with at most `MaxPageSize` keys (also a single `rtId`) is bounded and never refused; with more keys `TooManyKeys` |
| top-level `runtime.runtimeEntities` (also with `rtId` / `rtIds`) | server-side count, loads no document | not in the schema (generic connection) |
| typed navigation field (`children(…)`, direct) | count-only | unbounded: warned in `Warn`, refused with `ASSET1007` in `Enforce` |

`aggregation` and `fieldAggregations` exist on the typed entity connections and on the `rows` connection of a simple
transient query (the generic `RtEntityGenericDtoConnection` has neither). On an entity connection they are computed in
the asset repository from the loaded entities (the engine's `CalculateAggregations`), so they cannot be answered without
loading them: without `first` they are classified like `items` - a **caller-visible contract change once `Enforce` is
on** (no behaviour change in `Warn`). The `rows` of a simple query follow the rule of the next paragraph; the
aggregation and grouping aggregation queries of persisted and transient queries are not affected (their rows are
aggregates) - the number of entities they aggregate and the number of groups they yield are bounded separately, see
[Aggregation bounds](#aggregation-bounds).

**The `rows` of a persisted or transient simple query** answer a selection of `totalCount`, `pageInfo` and/or
`__typename` without items from the server-side count (`CountRtEntitiesGraphByTypeAsync`), with and without `first`; no
row is loaded and `pageInfo` equals the one of the item selection for the same paging arguments - except for an `after`
cursor at or past the total, where the count-only path answers an empty page and the item path fails with an incomplete
slice. Every other `rows` selection runs the row query, so the guard classifies it like `items`: also `aggregation` or
`fieldAggregations` of a simple transient query alone without `first` is unbounded (`NoFirst`, warned in `Warn`,
refused with `ASSET1007` in `Enforce`). The aggregation and grouping aggregation queries stay `Aggregation` (bounded).

**`associations { definitions(…) }`** (association records of a generic entity) with `totalCount` and/or `pageInfo`
(or `__typename`) alone asks the engine for its count-only form (take 0): the records of every parent of the batch are
counted on the server, none is loaded. With items, the engine still loads every matching record of the batch's parents
and pages them in memory (also with `first`).

## Classification

A query is **bounded** when it selects no `items`, `edges` or `nodes` and - on an entity connection, top-level or
nested - no `aggregation` or `fieldAggregations` (aliases and fragments included; for example `totalCount` and/or
`pageInfo` only; on the `rows` of a persisted or transient simple query only a selection of nothing but `totalCount`,
`pageInfo` and/or `__typename` selects no items), when it is an aggregation or grouping aggregation query (persisted or
transient), when `first` is at most `MaxPageSize`, or when it is a key lookup (`rtId` / `rtIds`) with at most
`MaxPageSize` keys - a key lookup within the limit is bounded whatever `first` says, also with `first` above
`MaxPageSize` (no `FirstAboveLimit`, no metric).

Every other query is **unbounded** (`reason`):

- `NoFirst`: items (or an aggregation of an entity connection, or any `rows` selection of a simple query other than
  `totalCount`, `pageInfo` and `__typename`) selected, no `first`, no key lookup;
- `FirstAboveLimit`: `first` above `MaxPageSize`, no key lookup;
- `TooManyKeys`: a key lookup with more keys than `MaxPageSize` and no `first` within the limit.

Code: `RuntimeQueryGuard.Classify` (checks in this order: no items, aggregation, `first` within the limit, key lookup).

`first` counts with its absolute value (`RuntimeQueryGuard.EffectivePageSize`): GraphQL.NET's connection context hands the
resolvers the absolute value, so `first: -5000` loads 5000 items and is `FirstAboveLimit` (`requestedFirst` 5000);
`int.MinValue` counts as `int.MaxValue`. This holds for the entry points and the navigations.

## Configuration

Section `RuntimeQueryGuard` (`RuntimeQueryGuardOptions`), environment variables with the `OCTO_` prefix:

| Key | Values | Default |
|---|---|---|
| `Mode` (`OCTO_RUNTIMEQUERYGUARD__MODE`) | `Off`, `Warn`, `Enforce` | `Warn` |
| `MaxPageSize` (`OCTO_RUNTIMEQUERYGUARD__MAXPAGESIZE`) | positive integer; values below 1 fall back to the default | `1000` |
| `MaxGroups` (`OCTO_RUNTIMEQUERYGUARD__MAXGROUPS`) | positive integer; values below 1 fall back to the default ([Aggregation bounds](#aggregation-bounds)) | `1000` |
| `MaxAggregationEntityCount` (`OCTO_RUNTIMEQUERYGUARD__MAXAGGREGATIONENTITYCOUNT`) | positive integer; values below 1 fall back to the default ([Aggregation bounds](#aggregation-bounds)) | `10000` |

The options are read per query (`IOptionsMonitor`).

On a cluster the octo-mesh Helm chart (octo-helm-core `src/octo-mesh`) sets both keys from the values
`services.assetRepository.runtimeQueryGuard.mode` and `services.assetRepository.runtimeQueryGuard.maxPageSize` (defaults
`Warn` and `1000`, rendered on the asset repository only). The chart fails the render for a mode other than exactly
`Off`, `Warn` or `Enforce` and for a `maxPageSize` that is not a whole number from 1 to 2147483647; for a `maxPageSize`
below 1 that is stricter than the service, which falls back to 1000. A cluster is switched in
`octo-mesh-deployment/clusters/<cluster>/values-octo-mesh.yaml` and rolled out with the octo-mesh CD; the switch and its
rollback are described in the README of octo-helm-core, section "Unbounded runtime query guard".

| Mode | Unbounded query |
|---|---|
| `Off` | runs; no check, no log, no metric |
| `Warn` | runs as before; one warning per query and the metric |
| `Enforce` | refused with `ASSET1007` before the entities or rows are read (for `runtime.runtimeQuery` the stored query definition is loaded first); warning and metric as in `Warn`; never capped |

`Warn` is the default so that a deployment without configuration shows who sends unbounded queries without breaking them.
`Enforce` is switched on per cluster only after the caller inventory is closed.

## Log and metric

Warning (one per unbounded query, ids only, never a token, a user name or the subject `sub`; the client is the token's
`client_id`, `none` when missing):

```
Unbounded runtime-entity query (NoFirst) on CK type Basic.Energy/EdaMessage-1 in tenant demo: requested first (null),
keys (null), limit 1000, entry point TypedEntities, operation ListMessages, client octo-mcp, mode warn,
error id 3f2c…
```

Counter `octo.asset.runtime_query.unbounded` (Prometheus / Dash0 PromQL: `octo_asset_runtime_query_unbounded_total`) on the
meter `Meshmakers.Octo.AssetRepository`, labels `tenant`, `ck_type`, `client_id` (`unknown` without a client id) and `mode`
(`warn` / `enforce`). For `runtime.runtimeEntities` the `ck_type` label is the `ckId` argument only when it is a CK type of
the tenant, otherwise `unknown`, so a caller cannot create a series per input; the log line keeps the raw value.

## Error ASSET1007

```json
{
  "message": "The query on CK type 'Basic.Energy/EdaMessage-1' is unbounded and was refused: it selects items (or an aggregation over them) without 'first'. Request at most 1000 items per page with 'first' (and 'after' for the next page), or select only 'totalCount' to count. Error id 3f2c….",
  "extensions": {
    "code": "ASSET1007",
    "errorId": "3f2c…",
    "parameters": {
      "ckTypeId": "Basic.Energy/EdaMessage-1",
      "maxPageSize": 1000,
      "requestedFirst": null,
      "keyCount": null,
      "reason": "NoFirst"
    }
  }
}
```

`reason` is `NoFirst`, `FirstAboveLimit` or `TooManyKeys`. The error id is also in the warning log line. For a navigation
inside an entity the message starts with `The to-many navigation '<field path>' (CK type '…')` and `parameters` carries
`fieldPath` (field names joined by `.`, list indices left out); the error's own `path` points at the refused field of each
parent. ASSET1007 belongs to
the ASSET error family until a coded error contract exists; it moves there then.

## Aggregation bounds

An aggregation is computed in the asset repository from the entities the engine loads (`CalculateAggregations` of
engine-mongodb; MongoDB `$group` push-down is a follow-up). Two bounds keep that load and its result small, for every
runtime-entity aggregation of a GraphQL request:

- `MaxAggregationEntityCount`: the most entities one aggregation may load - scalar and grouping, the `rows` of a
  persisted or transient aggregation / grouping aggregation query, and `aggregation` / `fieldAggregations` of an entity
  connection, top-level and nested (per parent). Known gap: the generic nested connections
  (`associations(...)`, `associations { targets(...) }`) compute an aggregation under the bound but have no field in the
  schema that returns it (AB#11307); for `direction: ANY` the engine drops it when it merges both directions (AB#11301).
- `MaxGroups`: the most groups one grouping aggregation may yield - `fieldAggregations` (`groupBy`) of an entity
  connection and the rows of a grouping aggregation query. On the rows of a grouping aggregation query (persisted and
  transient) `first`/`after` page the groups and `totalCount` is the number of groups. On an entity connection
  `first`/`after` page the entities, and `aggregation` / `fieldAggregations` are computed from the entities of that
  page. In `Enforce` no path builds more than `MaxGroups` + 1 groups.

| Mode | Aggregation above a bound |
|---|---|
| `Off` | runs unchanged; no check, no log, no metric |
| `Warn` | runs unchanged; one warning and the metric `octo.asset.runtime_query.aggregation_above_limit` |
| `Enforce` | refused with `ASSET1009`; warning and metric as in `Warn`. The engine reads at most `MaxAggregationEntityCount` + 1 documents (`$limit`) and stops counting groups at `MaxGroups` + 1, so the refusal itself loads no unbounded set |

How it works: `TenantDocumentExecutor` sets the bounds of the request (`RuntimeQueryGuard.CreateAggregationLimits`) as an
engine scope (`RuntimeAggregationBound.Use`, an `AsyncLocal`) around the execution, so every resolver, data loader and
nested connection of that request uses them and no other request sees them. The engine captures the scope when it builds
the query and checks the loaded entities and the groups before it computes a value. Callers of the engine without a
scope - in-process calls of the asset repository, and other engine-direct callers such as the MCP tools - fall back to
the host's `RuntimeReadGuard` (`MaxResultTake`, `MaxGroups`; engine-mongodb `docs/runtime-read-guard.md`) and without
one are not bounded, as before (known gap: the MCP tools keep their interim pre-count until they use the engine
bound).

The default entity bound is 10000 rather than 100000: the aggregation load reads only the aggregated and group-by
attributes when every path is a root attribute; any other path and the aggregations of entity connections read
whole documents.

The aggregation of an entity connection is computed from its loaded page, so its load is capped by `first`, which the
same guard bounds by `MaxPageSize` (above it Enforce refuses with ASSET1007). Enforce refuses such an aggregation above
`MaxAggregationEntityCount` (ASSET1009) only after loading the page, up to `MaxPageSize` documents.

The Secret-attribute checks (`Query.AddFieldAggregation`) and data permissions run before the bound: a Secret
attribute is never aggregatable, also within the limits.

Warning (ids only, as for unbounded queries):

```
Runtime-entity aggregation above its groups limit 1000 (found at least 1001) on CK type Basic.Energy/EdaMessage in
tenant demo, client octo-mcp, mode enforce, refused True (...)
```

Counter `octo.asset.runtime_query.aggregation_above_limit` (Prometheus: `octo_asset_runtime_query_aggregation_above_limit_total`),
labels `tenant`, `ck_type`, `client_id`, `mode` and `limit_kind` (`entities` / `groups`).

### Error ASSET1009

```json
{
  "message": "The grouping aggregation on CK type 'Basic.Energy/EdaMessage' yields more than 1000 groups and was refused. Group by attributes with fewer distinct values or narrow the filter. Error id 811f….",
  "extensions": {
    "code": "ASSET1009",
    "errorId": "811f…",
    "parameters": {
      "ckTypeId": "Basic.Energy/EdaMessage",
      "limitKind": "Groups",
      "limit": 1000,
      "setting": "RuntimeQueryGuard:MaxGroups"
    }
  }
}
```

`limitKind` is `Entities` (setting `RuntimeQueryGuard:MaxAggregationEntityCount`, message "matches more than … entities")
or `Groups` (setting `RuntimeQueryGuard:MaxGroups`). `ckTypeId` is the runtime CK type id; for a nested association
connection the target CK types joined by `,`. Paging the rows or groups of an aggregation query does not help (the limits
count every matching entity and group before the page): narrow the filter or group by attributes with fewer
distinct values. The `aggregation` of an entity connection covers only its loaded page, so a smaller `first` keeps it
within the entity limit. Mapped in `ResolveConnectionContextExtensions` and the `UnhandledExceptionDelegate`
(`RuntimeAggregationLimitError`).

## How to page and count

- Page: `first: <n ≤ MaxPageSize>` and `after: <endCursor of the previous page>` until `pageInfo.hasNextPage` is false.
- A page past the end, two rules:
  - **Nested** association connections (navigations such as `children`, generic `associations`/`targets`, direct and
    indirect, and `definitions`): a list pages them with one `after` cursor shared by every parent, so a parent with
    fewer items than the cursor gets an **empty page**: `items` empty, its own `totalCount`, `hasNextPage` and
    `hasPreviousPage` false, `startCursor`/`endCursor` null - as a parent without items, and as the count-only form
    answers (`ConnectionUtils.ToNestedOctoConnection`). The other parents get the items after the cursor.
  - **Top-level** connections (`constructionKit` lists, `runtimeEntities` and the typed entity lists, the `rows` of
    persisted and transient queries, stream data `rows`): a page out of range fails with `INCOMPLETE_SLICE`
    (`extensions.codes`). It is the documented out-of-range signal: the list views of the frontend libraries return to
    page 1 on it.
  - A slice that misses items inside the total fails with `INCOMPLETE_SLICE` in both.
- Count: on an entity connection (top-level or nested) select only `totalCount` and/or `pageInfo` (no
  `items`/`edges`/`nodes`, no `aggregation`/`fieldAggregations`); the same on the `rows` of a persisted or transient
  query and on `definitions`.
- Aggregate: an `aggregation` or `fieldAggregations` of an entity connection covers the loaded page; page it with `first`
  like `items`.

## Tests

- Unit: `tests/AssetRepositoryServices.UnitTests/GraphQL/RuntimeQueryGuardTests.cs` (classification, shape, modes, metric,
  error, which fields are wrapped).
- Integration: `tests/AssetRepositoryServices.IntegrationTests/GraphQL/Queries/RuntimeQueryGuardTests.cs` (each mode on each
  entry point, `first` at and above the limit, key lookups, totalCount-only and aggregation in `Enforce`, an in-process engine
  call without `first` in `Enforce`).
- Navigations: unit `tests/AssetRepositoryServices.UnitTests/GraphQL/RuntimeQueryNestedNavigationGuardTests.cs`
  (one test per abuse case), integration
  `tests/AssetRepositoryServices.IntegrationTests/GraphQL/Queries/RuntimeQueryNestedNavigationGuardTests.cs`
  (`Car.children` to-many, `VehicleReading.parent` to-one, generic targets/definitions, and a test that every
  connection of entities inside an entity in the real schema is wrapped; indirect count-only forms,
  aggregations without `first`, `after` without `first` in the count and the item path, in `Warn` and `Enforce`).
- Aggregation bounds: integration
  `tests/AssetRepositoryServices.IntegrationTests/GraphQL/Queries/RuntimeAggregationBoundGraphQlTests.cs` (groups above
  `MaxGroups` per mode on transient, persisted and entity-connection groupings; results within the limits equal to `Off`;
  group rows paged with `first`/`after` on transient and persisted groupings;
  the entity bound with the MongoDB profiler's loaded-document count; the top-level entity connection;
  parallel requests with their own scope; Secret attributes still refused); engine-mongodb `RuntimeAggregationBoundTests`.
- Page past the end: unit `ConnectionPastTheEndTests`, integration `PagePastTheEndTests` (every nested form with a
  shared cursor; top-level forms still `INCOMPLETE_SLICE`).
- Count-only forms: `NestedAssociationTakeReachesRepositoryTests` (take 0 for direct and indirect
  navigations, `pageInfo` equal to the item selection), `TopLevelCountOnlyPageInfoTests` (top-level `pageInfo` counted on
  the server, equal to the item selection; key lookups with more keys than the limit take the count-only form); engine-mongodb `IndirectAssociationCountOnlyTests`.
