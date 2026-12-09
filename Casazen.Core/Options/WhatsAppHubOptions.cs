namespace Casazen.Core.Options;

/// <summary>The Meta app used for the inbox and its business numbers, keyed by Meta phone_number_id.</summary>
public sealed class WhatsAppHubOptions
{
    public string AppId { get; set; } = string.Empty;
    public string AppSecret { get; set; } = string.Empty;
    public string VerifyToken { get; set; } = string.Empty;
    public string ApiVersion { get; set; } = "v22.0";
    public Dictionary<string, WhatsAppHubNumber> Numbers { get; set; } = [];
    public bool Enabled => !string.IsNullOrWhiteSpace(AppSecret) && !string.IsNullOrWhiteSpace(VerifyToken);
}

public sealed class WhatsAppHubNumber
{
    public Guid OrgId { get; set; }
    public string OpeningTemplate { get; set; } = string.Empty;
    public string OpeningText { get; set; } = string.Empty;
    public string LanguageCode { get; set; } = "it";
    public string DisplayNumber { get; set; } = string.Empty;
    public string AccessToken { get; set; } = string.Empty;
}
