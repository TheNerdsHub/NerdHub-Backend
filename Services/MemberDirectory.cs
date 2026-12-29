using System.Security.Claims;
using MongoDB.Driver;
using NerdHub.Models;

namespace NerdHub.Services;

public sealed class MemberDirectory(IMongoClient mongo, IConfiguration settings, AuthentikDirectory authentik,
    ILogger<MemberDirectory> logger)
{
    private readonly IMongoCollection<MemberLogin> _logins =
        mongo.GetDatabase("NH-Games").GetCollection<MemberLogin>("memberLogins");

    private MemberLogin SignedIn(ClaimsPrincipal user) => new(MemberKey.For(user, settings),
        MemberKey.Issuer(user, settings), user.Identity?.Name ?? "Unnamed member", user.FindFirstValue("name"));

    // Called on a new sign-in only, never on polling, token renewal or public profile reads.
    internal async Task Remember(ClaimsPrincipal user, CancellationToken token)
    {
        if (authentik.Configured) return;
        var member = SignedIn(user);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await _logins.ReplaceOneAsync(row => row.Id == member.Id, member,
                new ReplaceOptions { IsUpsert = true }, timeout.Token);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is MongoException or TimeoutException or OperationCanceledException)
        {
            // Recording a name is optional. Do not prevent a member signing in during an outage.
            logger.LogWarning("Unable to record the member in the local sign-in list.");
        }
    }

    internal sealed record Roster(string Source, string? Warning, MemberLogin Self, MemberLogin[] Members);

    internal async Task<Roster> Read(ClaimsPrincipal user, CancellationToken token)
    {
        var self = SignedIn(user);
        if (!authentik.Configured)
        {
            var known = await _logins.Find(row => row.Issuer == self.Issuer).ToListAsync(token);
            return new("signins", null, self, [self, .. known.Where(row => row.Id != self.Id)]);
        }

        // Never silently substitute a historical list if live membership could not be checked.
        // The administrator can still manage their own links through the signed-in identity.
        try
        {
            var entries = await authentik.Read(token);
            var members = entries.Select(entry => new MemberLogin(MemberKey.For(self.Issuer, entry.Subject),
                self.Issuer, entry.Login, entry.Name)).ToArray();
            if (members.Any(member => member.Id != self.Id &&
                    string.Equals(member.Login, self.Login, StringComparison.OrdinalIgnoreCase)))
                return new("authentik", "Your sign-in does not match the Authentik directory. Check the provider’s subject mode.",
                    self, [self]);
            // Authentik can return HTTP 200 with only the accounts this token may view.
            const string check = "Check that members belong directly to the selected group and the API token’s owner has “Can view user” on each person.";
            var warning = members switch
            {
                [] => "No active members were visible in the configured Authentik group. " + check,
                [var only] when only.Id == self.Id => "Authentik returned only your account. " + check,
                _ => null
            };
            return new("authentik", warning, self, [self, .. members.Where(member => member.Id != self.Id)]);
        }
        catch (AuthentikDirectory.DirectoryException error)
        {
            return new("authentik", error.Message, self, [self]);
        }
    }
}
