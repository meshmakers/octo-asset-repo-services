---
description: Blueprint seed guard - a pipeline role grant for all adapters needs a UserManagement caller of the tenant.
applies_to: "**/Services/BlueprintPipelineRoleGrantSeedGuard.cs"
---

# Blueprint seed guard: pipeline role grants for all adapters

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
- A grant with `ListedAdapters` needs no extra role. The controller limits every grant to the blueprint's own roles and
  data and checks it against the installed blueprint's seed before it acts (`docs/blueprint-pipeline-role-grants.md`
  in octo-communication-controller-services).

A refusal fails the operation with engine message 57 (blueprint, CK type, entity key, reason, text); nothing is
written. The REST endpoints (`blueprints/apply`, `blueprints/updates/apply`) and the GraphQL mutations
(`blueprints.install`, `blueprints.applyUpdate`) report it like every other failed apply.

The bot's `ImportRt` job is no blueprint apply and is not judged here. A grant written by a plain RT import (or over
GraphQL) is not trusted by the controller unless it equals the installed blueprint's seed.

## Tests

`tests/AssetRepositoryServices.UnitTests/Services/BlueprintPipelineRoleGrantSeedGuardTests` - the caller of each entry
point (tenant caller with and without `UserManagement` for install, re-apply and update; tenant create with a parent
tenant token; no HTTP caller; unauthenticated), the scope values, versioned type and attribute ids, other types, and
duplicate grant attributes (refused with and without `UserManagement`).
