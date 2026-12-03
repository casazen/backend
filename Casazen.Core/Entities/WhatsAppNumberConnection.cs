using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

public sealed class WhatsAppNumberConnection : ITenantOwned
{
    public string PhoneNumberId { get; set; } = string.Empty;
    public Guid OrgId { get; set; }
    public string BusinessAccountId { get; set; } = string.Empty;
    public string DisplayNumber { get; set; } = string.Empty;
    public string OpeningTemplate { get; set; } = string.Empty;
    public string OpeningText { get; set; } = string.Empty;
    public string LanguageCode { get; set; } = string.Empty;
    public string? ProtectedAccessToken { get; set; }
    public DateTime? VerifiedAt { get; set; }
    public Guid Revision { get; set; }
}
