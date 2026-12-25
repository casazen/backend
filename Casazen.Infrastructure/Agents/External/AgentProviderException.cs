using System.ClientModel;
using System.Text.Json;
using Anthropic.Exceptions;
using Casazen.Core.Agents.Contracts;

namespace Casazen.Infrastructure.Agents.External;

/// <summary>
/// The provider gave no answer. It says only the reason, the status and the type of the first error, because the messages of the provider libraries quote the body of
/// the response and its address, and the tracing copies the message of an exception into the span.
/// </summary>
public sealed class AgentProviderException(string reason, int? status, string cause) : Exception(reason)
{
    public string Reason => Message;

    public int? Status { get; } = status;

    public string Cause { get; } = cause;

    internal static AgentProviderException From(Exception error)
    {
        var (reason, status) = error switch
        {
            OperationCanceledException => (AgentModelReasons.ProviderTimeout, null),
            ClientResultException refused => (AgentModelReasons.ProviderError, refused.Status == 0 ? null : refused.Status),
            AnthropicApiException refused => (AgentModelReasons.ProviderError, (int)refused.StatusCode),
            AnthropicIOException or HttpRequestException or IOException or UriFormatException => (AgentModelReasons.ProviderError, null),
            // An end of the answer the library does not know, for example «insufficient_system_resource» of DeepSeek: the provider stopped half way.
            ArgumentOutOfRangeException { ActualValue: string } => (AgentModelReasons.ProviderError, null),
            _ => (AgentModelReasons.MalformedResponse, (int?)null),
        };
        return new AgentProviderException(reason, status, error.GetType().Name);
    }
}
