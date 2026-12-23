using System.Security.Claims;
using Microsoft.Extensions.Options;
using IVA.HotelManagement.Core.Entities;

namespace IVA.HotelManagement.Web.Platform;

// Decides whether the current principal is a configured platform owner. Claims-based (no DB hit):
// matches the deployment owner list against the user's email, user name or id claims.
public sealed class PlatformAuthorization(IOptions<PlatformOptions> options)
{
    public bool IsOwner(ClaimsPrincipal? principal)
        => IsConfiguredOwner(principal) && principal!.HasClaim(PlatformMfa.MfaClaim, PlatformMfa.MfaValue);

    public bool IsConfiguredOwner(ApplicationUser user) => Matches([user.Id, user.Email, user.UserName]);

    public bool IsConfiguredOwner(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true) return false;
        var owners = options.Value.Owners;
        if (owners is null || owners.Count == 0) return false;

        var candidates = new[]
        {
            principal.FindFirstValue(ClaimTypes.Email),
            principal.FindFirstValue(ClaimTypes.Name),
            principal.FindFirstValue(ClaimTypes.NameIdentifier)
        };

        return Matches(candidates);
    }

    private bool Matches(IEnumerable<string?> candidates) => (options.Value.Owners ?? []).Any(owner => !string.IsNullOrWhiteSpace(owner)
            && candidates.Any(candidate => candidate is not null
                && string.Equals(owner.Trim(), candidate, StringComparison.OrdinalIgnoreCase)));
}
