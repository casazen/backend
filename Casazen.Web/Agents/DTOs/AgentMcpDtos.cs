using System.ComponentModel.DataAnnotations;

namespace Casazen.Web.Agents.DTOs;

/// <summary>
/// <c>Url</c> is what to give to the assistant, only when it is available; otherwise <c>ReasonCode</c> is <c>off</c>, <c>not_configured</c> or <c>org_off</c>. <c>Allowed</c> is the
/// choice of the organization and <c>CanManage</c> says whether who looks may change it. With <c>CanAct</c> the assistant may ask for actions too: each one still waits for a yes
/// inside CasaZen.
/// </summary>
public sealed record AgentMcpConnectionDto(bool Available, string? Url, bool CanAct, bool Allowed, bool CanManage, string? ReasonCode);

public sealed record SaveAgentMcpConnectionDto([Required] bool? Allowed);
