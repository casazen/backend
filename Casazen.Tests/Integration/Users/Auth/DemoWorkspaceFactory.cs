using System.Net.Http.Headers;
using System.Security.Cryptography;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Casazen.Tests.Integration.Users.Auth;

internal sealed class DemoWorkspaceFactory(bool enabled = true) : CasazenWebApplicationFactory
{
    internal const string Subject = "auth0|owner";
    internal readonly Guid Primary = Guid.NewGuid();
    internal readonly Guid Demo = Guid.NewGuid();
    internal readonly Guid Foreign = Guid.NewGuid();
    internal string Profile => $"demo:{Subject}:{Demo:D}";
    private readonly SymmetricSecurityKey _key = new(RandomNumberGenerator.GetBytes(32));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Features:DemoWorkspaces"] = enabled.ToString() }));
        builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<AuthenticationOptions>(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            });
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(new());
                options.TokenValidationParameters.IssuerSigningKey = _key;
            });
            services.Configure<MvcOptions>(options => options.Filters.Add(new ObserveTenant()));
        });
    }

    internal string Token(string sub = Subject, bool wrongKey = false, string audience = "https://test-api.casazen.app",
        string issuer = "https://test.auth0.com/", bool expired = false) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            NotBefore = DateTime.UtcNow.AddHours(-1),
            Expires = DateTime.UtcNow.AddMinutes(expired ? -15 : 5),
            SigningCredentials = new SigningCredentials(
                wrongKey ? new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)) : _key, SecurityAlgorithms.HmacSha256),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = sub,
                ["email"] = "owner@example.com",
                ["permissions"] = "staff",
                [ClaimsPrincipalExtensions.Auth0RolesClaim] = new[] { "Admin", "Supplier" }
            }
        });

    internal HttpClient Client(string token, Guid? workspace = null)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (workspace.HasValue)
            client.DefaultRequestHeaders.Add("X-Demo-Workspace", workspace.Value.ToString("D"));
        return client;
    }

    internal Task SeedAsync() => ChangeAsync(db =>
    {
        Assert.True(UsesPostgreSql && db.Database.IsNpgsql());
        AddOwner(Primary, "Primary", Subject);
        AddOwner(Demo, "Demo", Profile);
        AddOwner(Foreign, "Other", $"demo:{Subject}2:{Foreign:D}");

        void AddOwner(Guid org, string name, string user)
        {
            db.Orgs.Add(new OrgEntity { Id = org, Name = name, DisplayName = name, Slug = name.ToLowerInvariant() });
            db.Users.Add(new User { Id = user, OrgId = org, Role = UserRole.PropertyOwner, Email = $"{name}@example.com" });
            db.OrgMembers.Add(new OrgMember { UserId = user, OrgId = org, Role = OrgRole.Owner });
        }

        return Task.CompletedTask;
    });

    internal async Task ChangeAsync(Func<AppDbContext, Task> change)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await change(db);
        await db.SaveChangesAsync();
    }

    // Observe the same scoped context after the action's cross-tenant query, without adding a test endpoint.
    private sealed class ObserveTenant : IAsyncActionFilter
    {
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            await next();
            var http = context.HttpContext;
            var headers = http.Response.Headers;
            var db = http.RequestServices.GetRequiredService<AppDbContext>();
            headers["X-Test-Subject"] = http.User.GetUserId();
            headers["X-Test-Tenant"] = http.RequestServices.GetRequiredService<IRequestTenantContext>().OrgId?.ToString();
            headers["X-Test-Visible"] = string.Join(",", await db.OrgMembers.Select(m => m.UserId).ToListAsync());
            headers["X-Test-Roles"] = string.Join(",", http.User.GetRoles().Order());
            headers["X-Test-Claims"] = string.Join(",", http.User.Claims.Select(c => c.Type).Order());
        }
    }
}
