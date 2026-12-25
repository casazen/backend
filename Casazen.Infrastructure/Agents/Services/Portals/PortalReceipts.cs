using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Storage;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>Keeps the files a site gives as proof. Their name is made here: the one of the site is somebody else's text.</summary>
public sealed partial class PortalReceipts(IFileStorage storage, TimeProvider clock)
{
    private const int HashLength = 12;

    internal async Task<string> KeepAsync(PortalConnection connection, PortalFile file, CancellationToken ct)
    {
        // The same file read twice in a day is one file.
        var name = string.Create(
            CultureInfo.InvariantCulture,
            $"{clock.GetUtcNow():yyyyMMdd}-{Convert.ToHexStringLower(SHA256.HashData(file.Content))[..HashLength]}{Path.GetExtension(file.Name).ToLowerInvariant()}");
        using var content = new MemoryStream(file.Content, writable: false);
        await storage.PutAsync(StorageBucket.Private, StorageKeys.PortalReceipt(connection.OrgId, connection.Id, name), content, StorageKeys.ContentTypeFor(name), ct);
        return name;
    }

    internal async Task<PortalReceiptFile?> OpenAsync(Guid orgId, Guid connectionId, string fileName, CancellationToken ct) =>
        Name().IsMatch(fileName) && await storage.OpenReadAsync(StorageBucket.Private, StorageKeys.PortalReceipt(orgId, connectionId, fileName), ct) is { } content
            ? new PortalReceiptFile(content, StorageKeys.ContentTypeFor(fileName), fileName)
            : null;

    [GeneratedRegex(@"^\d{8}-[0-9a-f]{12}\.(pdf|csv|xml|xlsx|txt|zip)\z", RegexOptions.CultureInvariant)]
    private static partial Regex Name();
}
