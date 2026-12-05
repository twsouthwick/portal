using System.Security.Claims;

namespace DigitalFortress.Web.Services;

/// <summary>
/// Shares successful profile writes between the profile models of one circuit so they keep the latest ETag.
/// </summary>
public sealed class BrowserProfileSnapshots
{
    public event Action<object, ClaimsPrincipal, UserProfileSnapshot>? Saved;

    // @spec UX-029
    public void Publish(object sender, ClaimsPrincipal user, UserProfileSnapshot snapshot) => Saved?.Invoke(sender, user, snapshot);

    internal static string? Account(ClaimsPrincipal user)
    {
        var authenticated = user.Identities.Where(identity => identity.IsAuthenticated).ToArray();
        var issuers = authenticated.SelectMany(identity => identity.FindAll("iss")).ToArray();
        var subjects = authenticated.SelectMany(identity => identity.FindAll("sub")).ToArray();
        return issuers.Length == 1 && subjects.Length == 1 ? $"{issuers[0].Value}\n{subjects[0].Value}" : null;
    }

    internal static bool SameAccount(ClaimsPrincipal? first, ClaimsPrincipal second) =>
        first is not null && Account(first) is { } account && account == Account(second);
}
