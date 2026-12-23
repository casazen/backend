using System.Security.Claims;
using System.Text.Encodings.Web;
using Casazen.Web.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Tests.Integration;

public class TestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";
    public const string DefaultUserId = "auth0|pricing-test-owner";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.ContainsKey("Authorization"))
            return Task.FromResult(AuthenticateResult.NoResult());

        if (Request.Headers.Authorization.ToString()
            .StartsWith("Bearer " + Casazen.Core.SiteConnections.SiteConnectionTokens.CredentialPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var userId = Request.Headers["X-Test-User"].FirstOrDefault() ?? DefaultUserId;
        var rolesHeader = Request.Headers["X-Test-Roles"].FirstOrDefault();
        var email = Request.Headers["X-Test-Email"].FirstOrDefault();
        var emailVerified = Request.Headers["X-Test-Email-Verified"].FirstOrDefault();

        var claims = new List<Claim> { new("sub", userId) };
        if (Request.Headers["X-Test-Previous-Offer"] == "true")
            claims.Add(new Claim("https://casazen.app/previous_offer", "true", ClaimValueTypes.Boolean));

        if (!string.IsNullOrWhiteSpace(email))
        {
            claims.Add(new Claim("email", email));
            claims.Add(new Claim(ClaimTypes.Email, email));
        }

        if (!string.IsNullOrWhiteSpace(emailVerified))
            claims.Add(new Claim("https://casazen.app/email_verified", emailVerified, ClaimValueTypes.Boolean));

        if (!string.IsNullOrWhiteSpace(rolesHeader))
        {
            foreach (var role in rolesHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                claims.Add(new Claim(ClaimTypes.Role, role));
                claims.Add(new Claim("https://casazen.app/roles", role));
            }
        }

        if (Request.Headers["X-Test-Owner-Id"].FirstOrDefault() is { Length: > 0 } ownerUserId)
        {
            claims.Add(new Claim(OwnerPortalClaims.Context, "owner_portal"));
            claims.Add(new Claim(OwnerPortalClaims.OwnerId, ownerUserId));
        }

        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }
}
