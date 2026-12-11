using System.Security.Cryptography;
using System.Text;

namespace Deckless.Obs;

/// <summary>Builds the authentication string that obs-websocket 5.x asks for in Identify.</summary>
public static class ObsAuth
{
    /// <summary>
    /// base64(sha256(base64(sha256(password + salt)) + challenge)), as described in the obs-websocket protocol.
    /// </summary>
    public static string BuildAuthString(string password, string salt, string challenge)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(salt);
        ArgumentNullException.ThrowIfNull(challenge);

        string secret = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(password + salt)));
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(secret + challenge)));
    }
}
