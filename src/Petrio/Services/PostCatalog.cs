using Microsoft.Extensions.Options;
using Petrio.Data;
using Petrio.Network;

namespace Petrio.Services;

/// <summary>Keeps the allowlist of articles in sync with the blog's generated manifest.</summary>
public interface IPostCatalog
{
    /// <summary>Reads the manifest from its file or URL and stores its articles.</summary>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The number of articles in the manifest.</returns>
    Task<int> RefreshAsync(CancellationToken cancellationToken);
}

/// <inheritdoc cref="IPostCatalog"/>
public sealed class PostCatalog(
    Database database,
    IHttpClientFactory http,
    IHostEnvironment environment,
    IOptions<PetrioOptions> options) : IPostCatalog
{
    private readonly PetrioOptions _options = options.Value;

    /// <inheritdoc/>
    public async Task<int> RefreshAsync(CancellationToken cancellationToken)
    {
        string manifest;
        if (_options.PostManifest.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var url = PublicHttp.RequireHttps(_options.PostManifest);
            if (url.GetLeftPart(UriPartial.Authority) != _options.BlogOrigin)
            {
                throw new InvalidOperationException("Petrio:PostManifest must be served by the blog origin.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await http.CreateClient(PublicHttp.ClientName).SendPublicAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            manifest = System.Text.Encoding.UTF8.GetString(
                await PublicHttp.ReadBoundedAsync(response.Content, 8 * PublicHttp.MaxResponseBytes, cancellationToken));
        }
        else
        {
            manifest = await File.ReadAllTextAsync(Path.Combine(environment.ContentRootPath, _options.PostManifest), cancellationToken);
        }

        return DiscussionService.LoadPosts(database, _options.BlogOrigin, manifest);
    }
}
