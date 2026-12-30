using GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Blueprints;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Blueprints;

/// <summary>GraphQL projection of <see cref="BlueprintReversibilityDto"/>.</summary>
// ReSharper disable once ClassNeverInstantiated.Global
internal sealed class BlueprintReversibilityDtoType : ObjectGraphType<BlueprintReversibilityDto>
{
    public BlueprintReversibilityDtoType()
    {
        Name = "BlueprintReversibility";
        Description = "Whether a blueprint update can be undone.";

        Field<NonNullGraphType<BooleanGraphType>>("isReversible")
            .Description("True when nothing speaks against undoing the update.")
            .Resolve(ctx => ctx.Source!.IsReversible);

        Field<NonNullGraphType<ListGraphType<NonNullGraphType<BlueprintIrreversibleReasonDtoType>>>>("reasons")
            .Description("The causes why it cannot be undone; empty when it can.")
            .Resolve(ctx => ctx.Source!.Reasons);
    }
}

/// <summary>GraphQL projection of <see cref="BlueprintIrreversibleReasonDto"/>.</summary>
// ReSharper disable once ClassNeverInstantiated.Global
internal sealed class BlueprintIrreversibleReasonDtoType : ObjectGraphType<BlueprintIrreversibleReasonDto>
{
    public BlueprintIrreversibleReasonDtoType()
    {
        Name = "BlueprintIrreversibleReason";
        Description = "One cause why a blueprint update cannot be undone.";

        Field<NonNullGraphType<StringGraphType>>("cause")
            .Description("CkMigration, MigrationMode, ArchiveChange, PreviousVersionRejectsCkModel, PreviousVersionUnavailable, SnapshotTooLarge or NoSnapshot. Tolerate unknown values.")
            .Resolve(ctx => ctx.Source!.Cause);

        Field<NonNullGraphType<StringGraphType>>("subject")
            .Description("What it concerns (CK model, archive, blueprint); never a value of the tenant.")
            .Resolve(ctx => ctx.Source!.Subject);

        Field<NonNullGraphType<StringGraphType>>("message")
            .Description("English explanation for the operator.")
            .Resolve(ctx => ctx.Source!.Message);
    }
}

/// <summary>GraphQL projection of <see cref="BlueprintNotRestorableAttributeDto"/>. Identity only, never the value.</summary>
// ReSharper disable once ClassNeverInstantiated.Global
internal sealed class BlueprintNotRestorableAttributeDtoType : ObjectGraphType<BlueprintNotRestorableAttributeDto>
{
    public BlueprintNotRestorableAttributeDtoType()
    {
        Name = "BlueprintNotRestorableAttribute";
        Description = "An attribute whose old value is not restorable. Identity only, never the value.";

        Field<NonNullGraphType<StringGraphType>>("entityId")
            .Description("Runtime id of the entity.")
            .Resolve(ctx => ctx.Source!.EntityId);

        Field<NonNullGraphType<StringGraphType>>("ckTypeId")
            .Description("Construction-kit type of the entity.")
            .Resolve(ctx => ctx.Source!.CkTypeId);

        Field<StringGraphType>("entityWellKnownName")
            .Description("Well-known name of the entity, when it has one.")
            .Resolve(ctx => ctx.Source!.EntityWellKnownName);

        Field<NonNullGraphType<StringGraphType>>("attributeName")
            .Description("Name of the attribute.")
            .Resolve(ctx => ctx.Source!.AttributeName);
    }
}

/// <summary>GraphQL projection of <see cref="BlueprintSnapshotReferenceDto"/>.</summary>
// ReSharper disable once ClassNeverInstantiated.Global
internal sealed class BlueprintSnapshotReferenceDtoType : ObjectGraphType<BlueprintSnapshotReferenceDto>
{
    public BlueprintSnapshotReferenceDtoType()
    {
        Name = "BlueprintSnapshotReference";
        Description = "The snapshot of one installed blueprint an install changed.";

        Field<StringGraphType>("snapshotId")
            .Description("Id of the snapshot; null when none was saved.")
            .Resolve(ctx => ctx.Source!.SnapshotId);

        Field<NonNullGraphType<StringGraphType>>("blueprintName")
            .Description("Name of the blueprint (without version).")
            .Resolve(ctx => ctx.Source!.BlueprintName);

        Field<NonNullGraphType<BlueprintReversibilityDtoType>>("reversibility")
            .Description("Whether the change of this blueprint can be undone.")
            .Resolve(ctx => ctx.Source!.Reversibility);
    }
}
