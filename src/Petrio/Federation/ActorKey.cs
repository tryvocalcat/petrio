using System.Security.Cryptography;
using Petrio.Data;

namespace Petrio.Federation;

/// <summary>
/// The RSA key pair shared by every local actor, persisted in the database.
/// </summary>
/// <remarks>
/// Losing or replacing this key breaks existing federation relationships, so it is created once
/// and stored alongside the data it signs for.
/// </remarks>
public sealed class ActorKey
{
    private readonly string _privateKeyPem;

    /// <summary>Loads the key, creating it on first start.</summary>
    /// <param name="database">The database holding the key.</param>
    public ActorKey(Database database)
    {
        _privateKeyPem = database.GetOrCreateSecret("actor-key", () =>
        {
            using var rsa = RSA.Create(2048);
            return rsa.ExportPkcs8PrivateKeyPem();
        });
        using var key = Create();
        PublicKeyPem = key.ExportSubjectPublicKeyInfoPem();
    }

    /// <summary>Gets the public key in PEM format.</summary>
    public string PublicKeyPem { get; }

    /// <summary>Creates an <see cref="RSA"/> instance holding the private key.</summary>
    /// <returns>A key the caller disposes.</returns>
    public RSA Create()
    {
        var rsa = RSA.Create();
        rsa.ImportFromPem(_privateKeyPem);
        return rsa;
    }
}
