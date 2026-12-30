using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Microsoft.AspNetCore.Mvc;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.Services.BlueprintBackup;

/// <summary>
///     Error contract of a blueprint operation that stopped because of its backup: HTTP <c>409</c> with RFC 9457 problem
///     details whose <c>code</c> is one of <see cref="BlueprintSnapshotErrorCodes" />; GraphQL uses the same code.
/// </summary>
internal static class BlueprintSnapshotError
{
    private static readonly string[] Codes =
    [
        BlueprintSnapshotErrorCodes.Running, BlueprintSnapshotErrorCodes.Failed, BlueprintSnapshotErrorCodes.TooLarge
    ];

    /// <summary>
    ///     The code of a failed install, or null. The engine names it at the start of the message text; the result of an
    ///     install has no field for it.
    /// </summary>
    public static string? CodeOf(BlueprintApplicationResult result) => Codes.FirstOrDefault(code =>
        result.OperationResult.Messages.Any(m => m.MessageLevel == MessageLevel.Error && Names(m.MessageText, code)));

    private static bool Names(string text, string code) =>
        text.StartsWith($"{code}:", StringComparison.Ordinal) ||
        // An install that stops after its CK import wraps the message of the engine.
        text.StartsWith($"Failed to apply blueprint: {code}:", StringComparison.Ordinal);

    /// <summary>The 409 answer.</summary>
    public static ObjectResult CreateResult(string code, string blueprintId, string detail)
    {
        var problem = new ProblemDetails
        {
            Type = $"https://schemas.meshmakers.cloud/errors/{code.ToLowerInvariant().Replace('_', '-')}",
            Title = code == BlueprintSnapshotErrorCodes.Running
                ? "Another update of the blueprint is running"
                : "The overwritten values could not be saved",
            Status = StatusCodes.Status409Conflict,
            Detail = detail
        };
        problem.Extensions["code"] = code;
        problem.Extensions["blueprintId"] = blueprintId;
        return new ObjectResult(problem)
        {
            StatusCode = StatusCodes.Status409Conflict,
            ContentTypes = { "application/problem+json" }
        };
    }
}
