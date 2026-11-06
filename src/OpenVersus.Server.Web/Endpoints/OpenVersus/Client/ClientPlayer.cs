using Microsoft.Extensions.Options;
using OpenVersus.Server.Core.Access;
using OpenVersus.Server.Core.Identity;
using OpenVersus.Server.Http.Shared.Hosting;

namespace OpenVersus.Server.Web.Endpoints.OpenVersus.Client;

/// <summary>
/// The player an OpenVersus client request is from, found as /ovs/notifications finds it (<see cref="IAccountResolver"/>):
/// the identify token in x-hydra-access-token (the one /api/identify signed, unexpired; via=jwt), then its Steam, Epic or
/// install id, then the IP. Never by an x-steam-id, x-epic-id or x-install-id header alone. Null when nothing does.
/// </summary>
internal static class ClientPlayer
{
    public static Task<ResolvedAccount?> ResolveAsync(HttpContext context)
    {
        var claims = IdentifyTokens.Verify(context.Request.Headers[HydraToken.Header].ToString(),
            context.RequestServices.GetRequiredService<IOptionsMonitor<AccessSettings>>().CurrentValue.IdentifySecret, DateTimeOffset.UtcNow);
        return context.RequestServices.GetRequiredService<IAccountResolver>().ResolveAsync(AccountLookups.From(context, claims));
    }
}
