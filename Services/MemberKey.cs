using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace NerdHub.Services;

// A pre-linked profile and its first actual login must use exactly the same key.
internal static class MemberKey
{
    internal static string Issuer(ClaimsPrincipal user, IConfiguration settings) =>
        user.FindFirstValue("iss") ?? settings["Auth:Authority"]
            ?? throw new InvalidOperationException("A member issuer is required.");

    internal static string For(ClaimsPrincipal user, IConfiguration settings) =>
        For(Issuer(user, settings), user.FindFirstValue("sub")
            ?? throw new InvalidOperationException("A member subject is required."));

    internal static string For(string issuer, string subject) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{issuer.Length}:{issuer}{subject}")));
}
