using System.Security.Cryptography;
using System.Text;

namespace Petrio.Federation;

/// <summary>
/// Draft-cavage HTTP signatures (RSA-SHA256), as used by Mastodon and most of the Fediverse.
/// </summary>
public static class HttpSignatures
{
    /// <summary>The largest accepted clock difference for signed requests.</summary>
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromHours(1);

    /// <summary>Signs an outbound request, adding <c>Date</c>, <c>Digest</c> and <c>Signature</c> headers.</summary>
    /// <param name="request">The request to sign.</param>
    /// <param name="keyId">The public key ID, for example <c>https://host/ap/users/blog#main-key</c>.</param>
    /// <param name="key">The RSA private key.</param>
    /// <param name="body">The exact body bytes, or <see langword="null"/> for GET requests.</param>
    /// <param name="now">The signing time.</param>
    public static void Sign(HttpRequestMessage request, string keyId, RSA key, byte[]? body, DateTimeOffset now)
    {
        var uri = request.RequestUri ?? throw new ArgumentException("The request needs an absolute URI.", nameof(request));
        var date = now.ToString("r");
        var host = uri.IsDefaultPort ? uri.IdnHost : $"{uri.IdnHost}:{uri.Port}";
        request.Headers.Date = now;
        List<(string Name, string Value)> parts =
        [
            ("(request-target)", $"{request.Method.Method.ToLowerInvariant()} {uri.PathAndQuery}"),
            ("host", host),
            ("date", date),
        ];
        if (body is not null)
        {
            var digest = Digest(body);
            request.Headers.TryAddWithoutValidation("Digest", digest);
            parts.Add(("digest", digest));
        }

        var signingString = string.Join('\n', parts.Select(part => $"{part.Name}: {part.Value}"));
        var signature = Convert.ToBase64String(
            key.SignData(Encoding.UTF8.GetBytes(signingString), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        request.Headers.TryAddWithoutValidation(
            "Signature",
            $"keyId=\"{keyId}\",algorithm=\"rsa-sha256\",headers=\"{string.Join(' ', parts.Select(part => part.Name))}\",signature=\"{signature}\"");
    }

    /// <summary>Computes a <c>Digest</c> header value.</summary>
    /// <param name="body">The body bytes.</param>
    /// <returns>The value, for example <c>SHA-256=...</c>.</returns>
    public static string Digest(ReadOnlySpan<byte> body) => $"SHA-256={Convert.ToBase64String(SHA256.HashData(body))}";

    /// <summary>Parses a <c>Signature</c> header.</summary>
    /// <param name="header">The header value.</param>
    /// <returns>The parameters, or <see langword="null"/> when malformed.</returns>
    public static SignatureParameters? Parse(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return null;
        }

        Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
        var position = 0;
        while (position < header.Length)
        {
            var equals = header.IndexOf('=', position);
            if (equals < 0 || equals + 1 >= header.Length || header[equals + 1] != '"')
            {
                return null;
            }

            var close = header.IndexOf('"', equals + 2);
            if (close < 0)
            {
                return null;
            }

            values[header[position..equals].Trim()] = header[(equals + 2)..close];
            position = close + 1;
            while (position < header.Length && (header[position] == ',' || char.IsWhiteSpace(header[position])))
            {
                position++;
            }
        }

        if (!values.TryGetValue("keyId", out var keyId) || !values.TryGetValue("signature", out var signature))
        {
            return null;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(signature);
        }
        catch (FormatException)
        {
            return null;
        }

        var headers = values.TryGetValue("headers", out var list)
            ? list.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            : ["date"];
        return new SignatureParameters(keyId, values.GetValueOrDefault("algorithm", "rsa-sha256"), headers, bytes);
    }

    /// <summary>
    /// Checks the signed header set, body digest and clock skew of an inbound request.
    /// </summary>
    /// <param name="request">The inbound request.</param>
    /// <param name="signature">The parsed signature.</param>
    /// <param name="body">The body bytes.</param>
    /// <param name="now">The current time.</param>
    /// <returns>The signing string to verify, or <see langword="null"/> when requirements are not met.</returns>
    public static string? SigningString(HttpRequest request, SignatureParameters signature, ReadOnlySpan<byte> body, DateTimeOffset now)
    {
        if (signature.Algorithm is not ("rsa-sha256" or "hs2019") ||
            !signature.Headers.Contains("(request-target)") || !signature.Headers.Contains("host") ||
            !signature.Headers.Contains("date") || !signature.Headers.Contains("digest"))
        {
            return null;
        }

        if (!DateTimeOffset.TryParse(request.Headers.Date.ToString(), out var date) ||
            (now - date).Duration() > MaxClockSkew)
        {
            return null;
        }

        var digests = request.Headers["Digest"].ToString().Split(',', StringSplitOptions.TrimEntries);
        var expected = Digest(body);
        if (!digests.Any(value => value.Length > 8 &&
                value[..8].Equals("SHA-256=", StringComparison.OrdinalIgnoreCase) &&
                CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(value[8..]), Encoding.ASCII.GetBytes(expected[8..]))))
        {
            return null;
        }

        List<string> lines = [];
        foreach (var name in signature.Headers)
        {
            if (name == "(request-target)")
            {
                lines.Add($"(request-target): {request.Method.ToLowerInvariant()} {request.Path}{request.QueryString}");
                continue;
            }

            if (!request.Headers.TryGetValue(name, out var value))
            {
                return null;
            }

            lines.Add($"{name}: {string.Join(", ", value.Select(item => item?.Trim()))}");
        }

        return string.Join('\n', lines);
    }

    /// <summary>Verifies an RSA-SHA256 signature.</summary>
    /// <param name="publicKeyPem">The signer's public key in PEM format.</param>
    /// <param name="signingString">The reconstructed signing string.</param>
    /// <param name="signature">The signature bytes.</param>
    /// <returns><see langword="true"/> when the signature is valid.</returns>
    public static bool Verify(string publicKeyPem, string signingString, byte[] signature)
    {
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(publicKeyPem);
            return rsa.VerifyData(Encoding.UTF8.GetBytes(signingString), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException)
        {
            return false;
        }
    }
}

/// <summary>Parameters of a <c>Signature</c> header.</summary>
/// <param name="KeyId">The key ID.</param>
/// <param name="Algorithm">The declared algorithm.</param>
/// <param name="Headers">The signed header names, lowercase.</param>
/// <param name="Signature">The signature bytes.</param>
public sealed record SignatureParameters(string KeyId, string Algorithm, string[] Headers, byte[] Signature);
