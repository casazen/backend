namespace Casazen.Core.Platform.Contracts;

public interface IStaffConsoleSummaryService
{
    Task<StaffNavCounts> GetNavCountsAsync(bool includeAssistRequests, CancellationToken cancellationToken);

    Task<IReadOnlyList<StaffNewWorkspace>> GetNewWorkspacesAsync(int count, CancellationToken cancellationToken);

    Task<StaffPlatformInvoicing> GetPlatformInvoicingAsync(CancellationToken cancellationToken);
}

public sealed record StaffNavCounts(int InvoicesToCheck, int SupplierDisputes, int? AssistRequests, int WorkspacesAttention);

public sealed record StaffNewWorkspace(Guid OrgId, string Name, string ContactEmail, DateTime CreatedAt, int Properties, string ActivationState);

public sealed record StaffPlatformInvoicing(int ToCheck, int Rejected, DateTime? LastSentAt);

public static class WorkspaceActivationStates
{
    public const string NoProperty = "no_property";
    public const string ChannelsToConnect = "channels_to_connect";
    public const string ToComplete = "to_complete";
    public const string Active = "active";

    // Only the first missing step is reported, in the order the staff follows a new workspace up.
    public static string Of(int properties, bool channelConnected, bool allPropertiesActive) =>
        properties == 0 ? NoProperty
        : !channelConnected ? ChannelsToConnect
        : !allPropertiesActive ? ToComplete
        : Active;
}
