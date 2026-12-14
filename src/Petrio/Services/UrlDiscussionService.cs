using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AngleSharp.Html.Parser;
using Dapper;
using Microsoft.Extensions.Options;
using Petrio.Data;
using Petrio.Federation;
using Petrio.Network;

namespace Petrio.Services;

/// <summary>Discovers or creates a public conversation for a URL.</summary>
public interface IUrlDiscussionService
{
    /// <summary>Finds an existing conversation or creates one.</summary>
    /// <param name="url">The public HTTPS address.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The conversation and whether it was created.</returns>
    Task<(ThreadRow Thread, bool Created)> OpenAsync(string url, CancellationToken cancellationToken);
}

/// <inheritdoc cref="IUrlDiscussionService"/>
public sealed class UrlDiscussionService(
    Database database,
    IActivityPubDocuments documents,
    IHttpClientFactory http,
    IOptions<PetrioOptions> options,
    ILogger<UrlDiscussionService> logger) : IUrlDiscussionService
{
    private readonly PetrioOptions _options = options.Value;
    private static readonly HashSet<string> PublicAudience = [ApJson.Public, "as:Public", "Public"];

    /// <inheritdoc/>
    public async Task<(ThreadRow Thread, bool Created)> OpenAsync(string url, CancellationToken cancellationToken)
    {
        string requested;
        try
        {
            if (string.IsNullOrWhiteSpace(url) || url.Length > 2048)
            {
                throw new ArgumentException("Invalid address.");
            }
            requested = Normalize(url.Trim());
        }
        catch (ArgumentException)
        {
            throw new DiscussionException(StatusCodes.Status400BadRequest, "Enter a public HTTPS URL.");
        }

        using (var connection = database.Open())
        {
            var existing = Find(connection, requested);
            if (existing is not null)
            {
                return (existing, false);
            }
        }

        Discovery discovered;
        try
        {
            discovered = await DiscoverAsync(requested, cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or ArgumentException or JsonException or InvalidOperationException)
        {
            logger.LogWarning("Could not discover discussion URL: {Reason}", exception.Message);
            throw new DiscussionException(StatusCodes.Status502BadGateway,
                "Could not safely check that URL. Please check the address and try again.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Timed out while discovering a discussion URL");
            throw new DiscussionException(StatusCodes.Status502BadGateway,
                "Checking that URL timed out. Please try again.");
        }

        return database.Transaction((connection, transaction) =>
        {
            var aliases = new[] { requested, discovered.Url, discovered.ObjectId }
                .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            var matches = aliases.Select(alias => Find(connection, alias, transaction)).OfType<ThreadRow>()
                .DistinctBy(thread => thread.Id).ToArray();
            if (matches.Length > 1)
            {
                throw new DiscussionException(StatusCodes.Status409Conflict,
                    "This URL points to more than one existing conversation.");
            }
            if (matches.Length == 1)
            {
                foreach (var alias in aliases)
                {
                    connection.Execute("INSERT OR IGNORE INTO thread_aliases(url, thread) VALUES (@alias, @id)",
                        new { alias, id = matches[0].Id }, transaction);
                }
                return (matches[0], false);
            }

            var id = Guid.NewGuid().ToString("N");
            var global = discovered.ObjectId is null;
            var legacy = discovered.ObjectId ?? documents.RootUrl(id);
            var rootActor = discovered.Actor ?? documents.ActorUrl("global");
            connection.Execute("""
                INSERT INTO threads(id, url, title, published, legacy, kind, rootactor, roottext)
                VALUES (@id, @url, @title, @published, @legacy, @kind, @rootActor, @rootText)
                """, new
            {
                id,
                url = discovered.Url,
                title = discovered.Title,
                published = database.Time.GetUtcNow().ToString("O"),
                legacy,
                kind = global ? "global" : "remote",
                rootActor,
                rootText = discovered.RootText,
            }, transaction);
            foreach (var alias in aliases)
            {
                connection.Execute("INSERT INTO thread_aliases(url, thread) VALUES (@alias, @id)", new { alias, id }, transaction);
            }
            if (global)
            {
                Database.Queue(connection, transaction, "root", id);
            }
            return (connection.QuerySingle<ThreadRow>("SELECT * FROM threads WHERE id=@id", new { id }, transaction), true);
        });
    }

    private static ThreadRow? Find(System.Data.IDbConnection connection, string url, System.Data.IDbTransaction? transaction = null)
    {
        var matches = connection.Query<ThreadRow>("""
            SELECT * FROM threads WHERE url=@url OR legacy=@url OR id=(SELECT thread FROM thread_aliases WHERE url=@url)
            """, new { url }, transaction).ToArray();
        return matches.Length switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new DiscussionException(StatusCodes.Status409Conflict,
                "This URL points to more than one existing conversation."),
        };
    }

    private async Task<Discovery> DiscoverAsync(string requested, CancellationToken cancellationToken)
    {
        var (url, mediaType, text) = await FetchAsync(requested, cancellationToken);
        if (IsActivityMediaType(mediaType) || mediaType == "application/json")
        {
            var obj = ParseObject(text);
            return await ActivityAsync(url, obj, url, cancellationToken);
        }
        if (mediaType is not ("text/html" or "application/xhtml+xml"))
        {
            throw new HttpRequestException("The URL did not return an HTML page or an ActivityPub object.");
        }

        var document = await new HtmlParser().ParseDocumentAsync(text, cancellationToken);
        var title = CleanTitle(document.Title, url);
        var alternate = document.QuerySelectorAll("link[rel~=alternate][href]")
            .FirstOrDefault(link => IsActivityMediaType(link.GetAttribute("type")?.Split(';')[0].Trim().ToLowerInvariant()));
        if (alternate is null)
        {
            return new Discovery(url, title, null, null, null);
        }
        var alternateUrl = Normalize(new Uri(new Uri(url), alternate.GetAttribute("href")!).AbsoluteUri);
        var (resolved, alternateType, alternateText) = await FetchAsync(alternateUrl, cancellationToken);
        if (!IsActivityMediaType(alternateType) && alternateType != "application/json")
        {
            throw new HttpRequestException("The advertised ActivityPub object is unavailable.");
        }
        return await ActivityAsync(resolved, ParseObject(alternateText), url, cancellationToken, title);
    }

    private async Task<Discovery> ActivityAsync(
        string fetchedUrl, JsonObject obj, string pageUrl, CancellationToken cancellationToken, string? pageTitle = null)
    {
        var objectId = Normalize(ApJson.Id(obj["id"]) ?? throw new HttpRequestException("ActivityPub object has no ID."));
        if (!string.Equals(objectId, fetchedUrl, StringComparison.Ordinal))
        {
            var (canonicalUrl, mediaType, text) = await FetchAsync(objectId, cancellationToken);
            if (!IsActivityMediaType(mediaType) && mediaType != "application/json")
            {
                throw new HttpRequestException("The canonical ActivityPub object is unavailable.");
            }
            obj = ParseObject(text);
            if (Normalize(ApJson.Id(obj["id"]) ?? "") != objectId ||
                !ApJson.SameOrigin(canonicalUrl, objectId))
            {
                throw new HttpRequestException("The canonical ActivityPub object did not match.");
            }
        }
        if (!new[] { "Note", "Article", "Page", "Video", "Image", "Question", "Event" }.Any(type => ApJson.IsType(obj, type)) ||
            !ApJson.Ids(obj["to"]).Concat(ApJson.Ids(obj["cc"])).Any(PublicAudience.Contains))
        {
            throw new HttpRequestException("The ActivityPub object is not a public discussion.");
        }
        var actor = Normalize(ApJson.Ids(obj["attributedTo"]).FirstOrDefault()
            ?? throw new HttpRequestException("The ActivityPub object has no author."));
        if (ApJson.SameOrigin(actor, _options.Origin) || ApJson.SameOrigin(objectId, _options.Origin))
        {
            throw new HttpRequestException("Unknown local ActivityPub objects cannot be imported.");
        }
        var content = ApJson.String(obj["content"]);
        var rootText = content is null ? null : PlainText(content);
        return new Discovery(pageUrl, CleanTitle(ApJson.String(obj["name"]) ?? pageTitle, pageUrl), objectId, actor, rootText);
    }

    private async Task<(string Url, string? MediaType, string Text)> FetchAsync(string address, CancellationToken cancellationToken)
    {
        var url = Normalize(address);
        for (var redirects = 0; redirects <= 3; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/activity+json, application/ld+json, text/html;q=0.9");
            using var response = await http.CreateClient(PublicHttp.ClientName).SendPublicAsync(request, cancellationToken);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (redirects == 3 || response.Headers.Location is null)
                {
                    throw new HttpRequestException("The URL redirected too many times or has no destination.");
                }
                url = Normalize(new Uri(new Uri(url), response.Headers.Location).AbsoluteUri);
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Remote server returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
            }
            var bytes = await PublicHttp.ReadBoundedAsync(response.Content, PublicHttp.MaxResponseBytes, cancellationToken);
            return (url, response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant(), Encoding.UTF8.GetString(bytes));
        }
        throw new HttpRequestException("The URL could not be resolved.");
    }

    private static JsonObject ParseObject(string text) => JsonNode.Parse(text) as JsonObject
        ?? throw new HttpRequestException("The ActivityPub response is not an object.");

    private static bool IsActivityMediaType(string? type) => type is "application/activity+json" or "application/ld+json";

    private static string Normalize(string value)
    {
        var uri = PublicHttp.RequireHttps(value);
        return new UriBuilder(uri) { Fragment = "" }.Uri.AbsoluteUri;
    }

    private static string CleanTitle(string? title, string fallback)
    {
        var value = string.IsNullOrWhiteSpace(title) ? fallback : string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return value.Length > 200 ? value[..200] : value;
    }

    private static string PlainText(string html)
    {
        var document = new HtmlParser().ParseDocument(html);
        foreach (var node in document.QuerySelectorAll("script, style"))
        {
            node.Remove();
        }
        var text = document.Body?.TextContent.Trim() ?? "";
        return text.Length > 4000 ? text[..4000] + "…" : text;
    }

    private sealed record Discovery(string Url, string Title, string? ObjectId, string? Actor, string? RootText);
}
