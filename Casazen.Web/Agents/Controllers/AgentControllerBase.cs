using Casazen.Core.Exceptions;
using Casazen.Core.Multitenancy;
using Casazen.Web.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Agents.Controllers;

public abstract class AgentControllerBase(ITenantContext tenant) : ControllerBase
{
    protected Guid OrgId => tenant.OrgId is { } id && id != Guid.Empty ? id : throw new DomainForbiddenException("org_context_required", "OrgContextRequired");

    protected string UserId => User.GetUserId() ?? throw new DomainForbiddenException("org_context_required", "OrgContextRequired");
}
