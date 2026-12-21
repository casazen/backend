namespace Casazen.Core.Services;

// A tenant's authorization is asynchronous and scoped to one workspace. A configured
// historical channel must never enable new submissions on behalf of an organization.
public interface IWorkspaceSdiProvider : ISdiEInvoiceProvider
{
    Task<bool> ReadyAsync(Guid orgId, CancellationToken ct);
    ISdiEInvoiceProvider Legacy { get; }
}

public static class WorkspaceSdiChannel
{
    public static Task<bool> WorkspaceReadyAsync(this ISdiEInvoiceProvider provider, Guid orgId, CancellationToken ct) =>
        provider is IWorkspaceSdiProvider workspace ? workspace.ReadyAsync(orgId, ct) : Task.FromResult(provider.IsConfigured);

    public static bool CanPollWorkspace(this ISdiEInvoiceProvider provider) =>
        provider is IWorkspaceSdiProvider || provider.IsConfigured;

    public static string WorkspaceName(this ISdiEInvoiceProvider provider) =>
        provider is IWorkspaceSdiProvider ? "openapi" : provider.Name;

    public static ISdiEInvoiceProvider PlatformChannel(this ISdiEInvoiceProvider provider) =>
        provider is IWorkspaceSdiProvider workspace ? workspace.Legacy : provider;
}
