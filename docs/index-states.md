---
description: "Declared index states: GraphQL field, REST list and library status counts that show which index of a CK type exists, failed or is missing"
applies_to: ["**/CkIndexState*.cs", "**/CkDeclaredIndex*.cs", "**/DataTransferObjects/CkIndexStates/**"]
---

# Declared index states

A failed index build does not fail a CK model import, so a unique index can be missing without anyone noticing. Three
surfaces show it. All of them read `ITenantContext.GetIndexStatesAsync` of `octo-construction-kit-engine-mongodb`; the
meaning of the states and the matching rules are in its `docs/index-states.md`. Nothing is cached: a read right after an
import shows its result.

| Surface | Use |
|---|---|
| GraphQL `CkType.declaredIndexes` | The indexes one or more types declare. |
| `GET {tenantId}/v1/Models/IndexStates` | The whole tenant in one call, for `octo-cli`, the MCP server and scripts. |
| `GET {tenantId}/v1/Models/LibraryStatus` | Per installed model `failedIndexCount` and `missingIndexCount`. |

## GraphQL

```graphql
{ constructionKit { types(rtCkId: "Energy/MeteringPoint") { items {
  declaredIndexes { name indexType fields isUnique state errorText recordedAt collectionCount
    affectedCollections { collectionName indexName state errorText recordedAt } }
} } } }
```

- `state` is `APPLIED`, `FAILED`, `MISSING` or null (no collection stores the type, or the indexes of a collection could not
  be read). It is the worst state over the collections that need the index; `affectedCollections` names the ones where it is
  not applied.
- The field lists what the type declares **itself**. Indexes of a base type are listed at the base type.
- It is null for a type whose model is not `Available`, and empty for a type that declares no index.
- A data loader reads all types of one request level with one engine call (`CkDeclaredIndexDtoType.Load`). Do not add a
  resolver that reads the states of a single type.

## REST list

Query parameters, all optional and combinable: `modelName` (without version, case-sensitive), `ckTypeId` (without versions,
`<model>/<type>`), `state` (repeatable: `applied`, `failed`, `missing`). An unknown state or a malformed type id is a 400.

The response has `evaluatedTypeCount`, `failedCount`, `missingCount`, `unknownCount` and `items[]`. An item has `ckModelId`,
`ckTypeId`, `name`, `indexType` (`ascending`, `text`, `unique`, `uniqueNotDeleted`), `fields[]`, `isUnique`, `state`
(lower case), `errorText`, `recordedAt`, `collectionCount` and `affectedCollections[]`.

- **The counts cover the selection, not the `state` filter.** A script decides with `failedCount + missingCount`.
- **Only types of `Available` models are evaluated.** The types of any other model are in no count, also not in
  `unknownCount`; `LibraryStatus` shows the state of the model.
- **`evaluatedTypeCount` 0** means that no evaluated type matches `modelName` or `ckTypeId`: a misspelled name, or a model
  that is not `Available`. A client reports that as an error, or it looks like a healthy tenant.
- **`unknownCount`** above 0 means that the indexes of a collection could not be read.

## Library status

`failedIndexCount` and `missingIndexCount` are information. They change neither `modelState` nor `needsAction` or
`isBlocked`, so no update is blocked by them. They are null when they are not known: the model is not installed or not
`Available`, or the indexes could not be read within 15 seconds. The status is then answered without them, and the service
logs a warning. When the indexes of single collections cannot be read, a counter of the models with types in them is null
instead of 0; a counter with findings keeps them. So 0 always means that every index was checked.

The endpoint adds the counts (`ICkIndexStateService.AddIndexCountsAsync`); the observability sweep, which reads the library
status of every tenant in the background, does not.

Order of magnitude (local stack, 2060 types with 2430 declared indexes in 436 collections): 1.3 s for the whole tenant,
under 2 s for the library status and for GraphQL over all types.

## Repair a failed or missing index

Indexes are built when a **new version** of the model is imported, and today that is the only intended way to repair one:

1. For a failed unique index, clean the data first: `errorText` names the index, the full text with the duplicate value is
   in the log of the service that ran the import.
2. Raise the version of the CK model (no other change is needed) and import it.
3. Read the states again; the index is `applied`.

These do **not** build an index: importing the installed version again (it reports success and changes nothing, also with
`forceBreakingUpdate`), clearing the tenant cache, restarting a service, reinstalling the blueprint. A command that repairs
the indexes without a new version is planned (AB#11878).

## Access

REST needs `TenantAssetApiReadOnlyPolicy`, GraphQL the same access as the rest of `constructionKit`. The tenant gate answers
a token of another tenant with 403 before the tenant is read, as for every route of this service: service tokens by
default, user tokens with `UserTokenEnforcement=Enforce` (the code default is `LogOnly`, `docs/tenant-enforcement.md`). The
error texts hold no entity values, for every caller: the
engine cuts a duplicate key error at the key. Never return `CkType.IndexStates` directly, it holds the full text.

Tests: `CkDeclaredIndexesTests`, `CkIndexStateServiceTests`, `ModelsControllerIndexStatesTests`,
`TenantNotFoundGatePipelineTests`.
