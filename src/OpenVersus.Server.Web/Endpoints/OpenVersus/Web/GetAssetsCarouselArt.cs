using FastEndpoints;
using OpenVersus.Server.Core.FileStorage;
using OpenVersus.Server.Web.Site;

namespace OpenVersus.Server.Web.Endpoints.OpenVersus.Web;

/// <summary>
/// GET /assets/carousel/{file}: the home screen carousel's art (Static/{slug}.png for each of FileStorageResponses.CarouselSlugs,
/// the download URLs of their file records), cached 5 minutes as the update art is. Any other name answers 404.
/// </summary>
public sealed class GetAssetsCarouselArt : EndpointWithoutRequest
{
    private static readonly HashSet<string> s_files = FileStorageResponses.CarouselSlugs.Select(slug => $"{slug}.png").ToHashSet(StringComparer.Ordinal);

    public override void Configure()
    {
        Verbs(FastEndpoints.Http.GET);
        Routes("/assets/carousel/{file}");
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (Route<string>("file") is { } file && s_files.Contains(file))
        {
            await StaticFiles.SendAsync(HttpContext, file, "public, max-age=300");
            return;
        }

        HttpContext.Response.StatusCode = StatusCodes.Status404NotFound;
        // Started: FastEndpoints answers 204 for a response a handler never started.
        await HttpContext.Response.StartAsync(ct);
    }
}
