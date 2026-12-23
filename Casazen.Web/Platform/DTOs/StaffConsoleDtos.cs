using System.Text.Json.Serialization;

namespace Casazen.Web.Platform.DTOs;

public sealed record StaffNavCountsDto(
    int InvoicesToCheck,
    int SupplierDisputes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? AssistRequests,
    int FailedJobs,
    int WorkspacesAttention);

public sealed record StaffNewWorkspaceDto(
    Guid OrgId, string Name, string ContactEmail, DateTime CreatedAt, string OrgType, int Properties, string ActivationState);

public sealed record StaffPlatformInvoicingDto(
    bool Sandbox,
    bool ChannelReady,
    bool SendingEnabled,
    int ToCheck,
    int Rejected,
    DateTime? LastSentAt);

public sealed record StaffDashboardDto(
    IReadOnlyList<StaffNewWorkspaceDto> NewWorkspaces,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StaffPlatformInvoicingDto? PlatformInvoicing);
