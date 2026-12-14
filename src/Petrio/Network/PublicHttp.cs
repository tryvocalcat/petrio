using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace Petrio.Network;

/// <summary>
/// Outbound HTTP restricted to public HTTPS destinations, with bounded responses.
/// </summary>
/// <remarks>
/// URLs are checked before sending, and the socket connection re-checks every resolved address,
/// so a public hostname cannot resolve to a private network.
/// </remarks>
public static class PublicHttp
{
    /// <summary>The named <see cref="HttpClient"/> for outbound requests.</summary>
    public const string ClientName = "public";

    /// <summary>The largest response body read into memory.</summary>
    public const int MaxResponseBytes = 1024 * 1024;

    /// <summary>The user agent sent with every request.</summary>
    public const string UserAgent = "Petrio/1.0 (+https://maho.dev)";

    /// <summary>Validates that a URL is a public HTTPS address on the default port.</summary>
    /// <param name="value">The URL.</param>
    /// <returns>The parsed URL.</returns>
    /// <exception cref="ArgumentException">Thrown when the URL is not a public HTTPS address.</exception>
    public static Uri RequireHttps(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || !uri.IsDefaultPort ||
            uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var address) && !IsPublic(address)))
        {
            throw new ArgumentException("Use a public HTTPS address.", nameof(value));
        }

        return uri;
    }

    /// <summary>Returns whether an address is globally routable unicast.</summary>
    /// <param name="address">The address to check.</param>
    /// <returns><see langword="true"/> for public addresses.</returns>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] is 0 or 10 or 127 or >= 224 ||
                (b[0] == 100 && b[1] >= 64 && b[1] < 128) ||
                (b[0] == 169 && b[1] == 254) ||
                (b[0] == 172 && b[1] >= 16 && b[1] < 32) ||
                (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2) ||
                (b[0] == 192 && b[1] == 88 && b[2] == 99) ||
                (b[0] == 192 && b[1] == 168) ||
                (b[0] == 198 && b[1] is 18 or 19) ||
                (b[0] == 198 && b[1] == 51 && b[2] == 100) ||
                (b[0] == 203 && b[1] == 0 && b[2] == 113));
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        var v6 = address.GetAddressBytes();
        if ((v6[0] & 0xE0) != 0x20)
        {
            // Only 2000::/3 is global unicast.
            return false;
        }

        var documentation = v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x0d && v6[3] == 0xb8;
        var teredoOrBenchmark = v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x00;
        if (documentation || teredoOrBenchmark)
        {
            return false;
        }

        // 6to4 embeds an IPv4 address that must itself be public.
        return !(v6[0] == 0x20 && v6[1] == 0x02) || IsPublic(new IPAddress(v6.AsSpan(2, 4)));
    }

    /// <summary>Creates the socket handler that refuses private destinations.</summary>
    /// <returns>The handler.</returns>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = async (context, cancellationToken) =>
        {
            var host = context.DnsEndPoint.Host;
            IPAddress[] addresses = IPAddress.TryParse(host, out var literal)
                ? [literal]
                : await Dns.GetHostAddressesAsync(host, cancellationToken);
            if (addresses.Length == 0 || addresses.Any(address => !IsPublic(address)))
            {
                throw new HttpRequestException("Private network destinations are not allowed.");
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    /// <summary>Applies the common client settings.</summary>
    /// <param name="client">The client to configure.</param>
    public static void Configure(HttpClient client)
    {
        client.Timeout = TimeSpan.FromSeconds(15);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
    }

    /// <summary>Sends a request to a validated public HTTPS URL.</summary>
    /// <param name="client">The outbound client.</param>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The response, with headers read.</returns>
    public static Task<HttpResponseMessage> SendPublicAsync(
        this HttpClient client,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        RequireHttps(request.RequestUri?.AbsoluteUri);
        return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    /// <summary>Requests JSON from a public HTTPS URL.</summary>
    /// <param name="client">The outbound client.</param>
    /// <param name="url">The URL.</param>
    /// <param name="bearer">An optional bearer token.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The parsed JSON object.</returns>
    public static async Task<JsonObject> GetJsonAsync(
        this HttpClient client,
        string url,
        string? bearer,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/json");
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        using var response = await client.SendPublicAsync(request, cancellationToken);
        return await ReadJsonAsync(response, cancellationToken);
    }

    /// <summary>Reads a successful JSON object response of at most <see cref="MaxResponseBytes"/>.</summary>
    /// <param name="response">The response.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The parsed JSON object.</returns>
    /// <exception cref="HttpRequestException">Thrown for unsuccessful, oversized or non-object responses.</exception>
    public static async Task<JsonObject> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Remote service returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        }

        var bytes = await ReadBoundedAsync(response.Content, MaxResponseBytes, cancellationToken);
        return JsonNode.Parse(bytes) as JsonObject
            ?? throw new HttpRequestException("Remote service did not return a JSON object.");
    }

    /// <summary>Reads content up to a byte limit.</summary>
    /// <param name="content">The content.</param>
    /// <param name="limit">The maximum number of bytes.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The bytes.</returns>
    /// <exception cref="HttpRequestException">Thrown when the content exceeds the limit.</exception>
    public static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > limit)
        {
            throw new HttpRequestException("Remote response is too large.");
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                throw new HttpRequestException("Remote response is too large.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
