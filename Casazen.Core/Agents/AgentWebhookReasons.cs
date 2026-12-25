namespace Casazen.Core.Agents;

public static class AgentWebhookReasons
{
    public const string Off = "webhook.off";
    public const string Sent = "webhook.sent";
    public const string Simulated = "webhook.simulated";
    public const string AskToSend = "webhook.send";
    public const string TargetMissing = "webhook.target_missing";
    public const string NotConfirmed = "webhook.not_confirmed";
    public const string AddressBlocked = "webhook.address_blocked";
    public const string Redirected = "webhook.redirected";
    public const string Refused = "webhook.refused";
    public const string Unreachable = "webhook.unreachable";
    public const string Retrying = "webhook.retrying";
    public const string TooLarge = "webhook.too_large";
}
