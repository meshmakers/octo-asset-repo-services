---
description: Counter of deprecated GraphQL fields and mutations (octo.graphql.deprecated.calls): what counts, labels, what labels never carry, the hook, export, Dash0 queries and how to deprecate a field so it is counted.
applies_to: **/DeprecatedField*.cs, **/GraphQlDeprecation*.cs
---

# Deprecated GraphQL fields: usage counter

Before a deprecated GraphQL field or mutation is removed, the platform owner needs to see per cluster whether anybody
still calls it, and which client. The asset repository counts every executed selection of a deprecated field in
`octo.graphql.deprecated.calls`. It is the GraphQL counterpart of `octo.rest.deprecated.calls` for deprecated REST
operations (octo-common-services, `docs/rest-deprecation.md`).

## Metric

| Meter | Instrument | Type | Labels |
|-------|-----------|------|--------|
| `Meshmakers.Octo.GraphQlDeprecation` | `octo.graphql.deprecated.calls` | counter | `field`, `operation_type`, `client_id`, `outcome` |

In Prometheus/Dash0 the counter appears as `octo_graphql_deprecated_calls_total`.

- `field`: `<parent type name>.<field name>` as in the schema, for example `StreamDataMutations.activateArchive` for the
  `activateArchive` field of the `streamData` mutation type. Never an alias, argument value or variable. The values are
  bounded: tenant schemas are generated from CK models, so after 1000 distinct values per process further ones are
  `other`.
- `operation_type`: `query`, `mutation` or `subscription`.
- `client_id`: the same rules as `octo.rest.deprecated.calls`, from the same code (`DeprecatedCallClientId` in
  octo-common-services, `Meshmakers.Octo.Services.RestDeprecation`): the `client_id` claim of the validated token;
  `anonymous` without an authenticated principal or without the claim; every `octo-pipeline-sa-*` id is
  `octo-pipeline-sa`; ids longer than 200 characters and new ids after 1000 distinct ids per process are `other`.
- `outcome`: `ok`, or `error` when an error of the result has the selection's path or a path below it (list indices
  ignored). GraphQL answers HTTP 200 for field errors, so a status class would tell nothing; `outcome` is the GraphQL
  equivalent of the REST counter's `status_class`.

**Never** a tenant id, user name, `sub`, argument value or token. A test checks every label value with a `MeterListener`
(`GraphQlDeprecationCounterTests.Counter_NeverCarriesTenantUserSubjectOrArgument`).

## What counts

- A field whose `FieldType.DeprecationReason` is set in the executed (tenant) schema, i.e. `@deprecated` in SDL and
  introspection, when a request selects it and the field is executed.
- **One increment per executed selection and request.** A selection inside a list is resolved once per item but counts
  once; two aliased selections of the same field (`a: oldField b: oldField`) count twice; selections GraphQL merges into
  one execution (`oldField oldField`, or the same field again in a fragment at the same place) count once.
- Fields deprecated in `StreamDataMutation`, through the `deprecationReason` parameter of the field helpers in
  `GraphQL/Helpers.cs` and on CK-generated types count the same way.

Never counted:

- Fields without a deprecation reason.
- Introspection (`__schema`, `__type`, `fields(includeDeprecated: true)`): it reads the schema, it does not execute the
  deprecated field.
- A request that fails validation (unknown field, bad variables): no resolver runs.
- A selection skipped with `@skip`/`@include`, or below a parent that resolved to `null`: it is not executed.

## Hook

Two parts, registered in `RuntimeEngineBuilderExtensions.AddGraphQL`:

1. `DeprecatedFieldSchemaVisitor` (`AddSchemaVisitor`) wraps the resolver (or the source stream resolver of a
   subscription field) of every deprecated field of a schema when the schema is built. It applies to every schema
   built from the container, so also to the per-tenant schemas of `TenantDocumentExecutor`, for HTTP and WebSocket
   requests alike. A field without its own resolver keeps reading its source property behind the wrapper.
2. `DeprecatedFieldUsageListener` (`AddDocumentListener`) counts once per request in `AfterExecutionAsync`, when the
   errors of the result are known. It is registered after `OctoSessionListener`, so the session commit or abort has
   run when it counts. Known gap: a request whose session commit or abort throws in `AfterExecutionAsync` is not
   counted; registering the listener before the session listener would count such a request as `outcome=ok`, which is
   worse than not counting it.

`DeprecatedFieldUsageTracker` connects them: the wrapper records the selection (response path without list indices
→ field label) in a `ConditionalWeakTable` keyed by the execution context; the listener takes it out and counts.

**Why not a field middleware or a document walk:** a field middleware runs for every resolver of every request; a walk
over the document in the listener would repeat the type resolution of the executor and miss what was actually
executed. The visitor wraps only the deprecated fields, so a request without deprecated fields runs exactly the
resolvers it ran before and allocates nothing for this counter: the listener finds no entry in the table and returns.

## Export

The meter is exported from one place, `Program.cs` of the asset repository
(`ConfigureOpenTelemetryMeterProvider(... AddMeter(GraphQlDeprecationMetrics.MeterName))`), next to
`Meshmakers.Octo.AssetRepository`. It belongs to this service only, so it is not part of `AddObservability()` in
octo-common-services. OTLP brings it to Dash0 in every cluster where the asset repository runs.

## Dash0 queries (PromQL)

Callers of the last 7 days that still need a nudge, per service, field and client (successful calls only):

```promql
sum by (service_name, field, client_id) (
  increase(octo_graphql_deprecated_calls_total{outcome="ok"}[7d])
) > 0
```

All clients of one field, including failed calls:

```promql
sum by (client_id, outcome) (
  increase(octo_graphql_deprecated_calls_total{field="StreamDataMutations.activateArchive"}[7d])
)
```

A field can be removed when the query shows no first-party client any more and only callers that were told.

## How to deprecate a field so it is counted

Set the deprecation reason on the field definition; nothing else is needed:

```csharp
Field<NonNullGraphType<ArchiveTransitionResultDtoType>>("activateArchive")
    .DeprecationReason(ArchiveMethodHost.DeprecationReasonOf("activateArchive")) // "Use <method id>"
    .Argument<NonNullGraphType<OctoObjectIdType>>(Statics.RtIdArg, "Runtime id of the CkArchive to activate.")
    .ResolveAsync(...);
```

or pass `deprecationReason:` to the field helpers in `GraphQL/Helpers.cs`. The reason shows up as `@deprecated` in SDL
and introspection, and the visitor wraps the field when the schema is built. Deprecated arguments and enum values are
not counted.

## Tests

- `tests/AssetRepositoryServices.UnitTests/GraphQL/GraphQlDeprecationCounterTests` — a small schema with the same
  registration: deprecated query field and mutation with all four labels, `outcome` `ok` and `error` (also an error in
  one list item, and an error of another field that must not count), aliased, repeated and list selections, a field
  without its own resolver, not-deprecated fields, introspection with `includeDeprecated: true`, validation failures,
  `@skip`, the `client_id` rules, the never-list and the `field` cap. The `client_id` cap is tested in octo-common-services
  (`LabelTests.ClientId_AfterTheCap_NewIdsAreOther_KnownIdsStay`).
- `tests/AssetRepositoryServices.IntegrationTests/StreamData/ArchiveMethodFacadeTests.DeprecatedStreamDataMutation_IsCounted_TheMethodAndIntrospectionAreNot`
  — the real tenant schema: `streamData { activateArchive }` counts with `ok` and, for a missing archive, `error`; the
  replacing method call and introspection do not count.
