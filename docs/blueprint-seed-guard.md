---
description: Blueprint seed guard - a pipeline role grant names only its blueprint's own roles, never a platform role, and a grant for all adapters needs a UserManagement caller of the tenant.
applies_to: "**/Services/BlueprintPipelineRoleGrantSeedGuard.cs"
---

# Blueprint seed guard: pipeline role grants

A blueprint can declare, in its seed, which of its own roles the pipeline service accounts of adapters need
(`System.Communication/PipelineRoleGrant`, System.Communication 4.27.0). The communication controller materialises the
roles; this service decides at install time who may install a grant that reaches **every** adapter of the tenant.

## Rule

`Services/BlueprintPipelineRoleGrantSeedGuard` implements the engine's `IBlueprintSeedGuard` and is registered in
`RuntimeEngineBuilderExtensions` (with `AddHttpContextAccessor`). The engine's `BlueprintService` asks it for the seed of
every blueprint an operation imports - the root and every transitive dependency of an install, the target of an update -
before anything is written.

- A grant with `GrantScope` `AllAdapters` is allowed only when the HTTP caller is authenticated, its token's `tenant_id`
  is the target tenant, and it holds `UserManagement` (`TenantRoleAuthorizationHandler.HasTenantRole`).
- No HTTP caller (a background apply), or a token of another tenant (the tenant create of a parent administrator,
  `CreateTimeBlueprintApplier`), is refused with reason `NoTenantCaller`; a tenant caller without the role with
  `UserManagementRequired`.
- Fail closed on the scope: any value that is not plainly `ListedAdapters` (absent - the CK default -, `0`,
  `"ListedAdapters"`) counts as `AllAdapters`.
- Type and attribute ids are recognised by the engine's `BlueprintSeedElementIds` (versions ignored, attributes
  qualified or unqualified) - the same definition the communication controller uses when it compares a tenant grant
  with the installed seed, so both read the same values.
- A grant entity that sets one of its attributes more than once (two `GrantScope` ids, qualified and unqualified or
  under two versions; the same for every other attribute of the grant) is refused for **every** caller with reason
  `DuplicateGrantAttribute`: which value the import keeps is not defined, so the guard cannot judge it.
- **Own roles only, for every caller and scope.** Each name in `GrantedRoleNames` must resolve to exactly one
  `System.Identity/Role` entity of the **same seed** (its `System/Name` or `System.Identity/NormalizedName`, case
  ignored). Refused with an error naming the role: a platform role (`PlatformRole`: the engine's shared
  `BlueprintPlatformRoleNames`, by the name the grant uses or by the name, normalized name or well-known name of the seed
  role, so a look-alike such as a role with normalized name `USERMANAGEMENT` is refused too), a role the seed does not
  declare (`ForeignRole`: another blueprint's role, a role of the tenant), a name the seed declares twice
  (`AmbiguousRole`) and a grant without roles (`EmptyRoleName`). The communication controller judges every grant again
  with the same platform list on every pass (`docs/blueprint-pipeline-role-grants.md` in
  octo-communication-controller-services). A role the seed declares but identity does not know yet (seed order) is not
  refused: the controller retries it on its next pass.
- A grant with `ListedAdapters` needs no extra role. The controller limits every grant to the blueprint's own roles and
  data and checks it against the installed blueprint's seed before it acts.
- **Unmatched adapter references are reported.** When the seed passes, every entry of a `ListedAdapters` grant's
  `AdapterReferences` that matches no adapter of the tenant now (rtId or well-known name, read by
  `Services/BlueprintGrantAdapterLookup`) becomes a warning of the operation (`UnmatchedAdapterReference`, engine
  message 58): the install result's `Warnings` and the update result's `Warnings`. The install goes on; the controller
  grants the role once such an adapter exists. Adapters that cannot be read give the warning `AdaptersUnreadable`.

A refusal fails the operation with engine message 57 (blueprint, CK type, entity key, reason, text); nothing is
written. The REST endpoints (`blueprints/apply`, `blueprints/updates/apply`) and the GraphQL mutations
(`blueprints.install`, `blueprints.applyUpdate`) report it like every other failed apply.

The bot's `ImportRt` job is no blueprint apply and is not judged here. A grant written by a plain RT import (or over
GraphQL) is not trusted by the controller unless it equals the installed blueprint's seed.

## Tests

`tests/AssetRepositoryServices.UnitTests/Services/BlueprintPipelineRoleGrantSeedGuardTests` - the caller of each entry
point (tenant caller with and without `UserManagement` for install, re-apply and update; tenant create with a parent
tenant token; no HTTP caller; unauthenticated), the scope values, versioned type and attribute ids, other types,
duplicate grant attributes (refused with and without `UserManagement`), platform roles (by name, seeded by the blueprint,
look-alike normalized name), roles the seed does not declare, ambiguous and empty role lists, and the adapter-reference
warnings (unmatched, all matched, adapters unreadable, not checked for a refused seed).
