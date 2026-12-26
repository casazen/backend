using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Features;
using Casazen.Web.Agents.Controllers;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Casazen.Web.Agents.Mapping;

/// <summary>Reads the gates and the policy written on the controller, so that there is no second copy of them to forget.</summary>
public sealed class AgentRequestScreen(AgentRequestMapper mapper, IAuthorizationService authorization, IFeatureFlags features, IOptions<JsonOptions> json) : IAgentRequestScreen
{
    private static readonly Type Door = typeof(AgentRequestsController);

    public async Task<bool> OpensForAsync(string userId, CancellationToken ct)
    {
        if (!Door.GetCustomAttributes<FeatureGateAttribute>(inherit: true).All(gate => features.IsEnabled(gate.Flag)))
            return false;

        var person = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId)], nameof(AgentRequestScreen)));
        foreach (var policy in Door.GetCustomAttributes<AuthorizeAttribute>(inherit: true).Select(rule => rule.Policy).OfType<string>())
        {
            if (!(await authorization.AuthorizeAsync(person, resource: null, policy)).Succeeded)
                return false;
        }

        return true;
    }

    public JsonElement Show(AgentRequestView view) => JsonSerializer.SerializeToElement(mapper.State(view), json.Value.JsonSerializerOptions);
}
