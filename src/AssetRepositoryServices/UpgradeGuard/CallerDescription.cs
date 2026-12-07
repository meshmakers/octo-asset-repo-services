using System.Security.Claims;
using Duende.IdentityModel;
using Meshmakers.Octo.Runtime.Contracts;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.UpgradeGuard;

/// <summary>
///     The caller of a forced breaking CK update or a refused service-managed import as its warning line names it
///     (AB#10636): the token kind and the client id through the engine's shared rule (<see cref="RtLoggableCaller" />:
///     exactly the <c>client_id</c> claim, sanitized, <c>none</c> when missing). Never the <c>sub</c>, a user's name or a
///     token.
/// </summary>
internal static class CallerDescription
{
    public static string From(ClaimsPrincipal user)
    {
        var kind = user.HasClaim(c => c.Type == JwtClaimTypes.Subject || c.Type == ClaimTypes.NameIdentifier)
            ? "user"
            : "service";
        return $"{kind} token of client '{RtLoggableCaller.ClientName(RtLoggableCaller.ClientIdFrom(user))}'";
    }
}
