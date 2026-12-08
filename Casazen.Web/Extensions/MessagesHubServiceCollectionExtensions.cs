using Casazen.Core.Services;
using Casazen.Core.Options;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Services;

namespace Casazen.Web.Extensions;

/// <summary>
/// The hub of messages (epic E05, feature F02, ADR-032, NF-61, NF-64): the one list and the one thread model over the conversations of the channels
/// and the direct ones, and the proxy of the attachments. An extension class of its own, so this feature never collides with the shared
/// <c>ServiceCollectionExtensions</c>; <c>Program.cs</c> calls it once and the next tasks of the feature (reply, templates, notifications,
/// assistant) add their registrations here. Nothing here is conditional: the hub reads what the copy of the conversations (<c>AddMessageSync</c>)
/// holds, and answers an empty OTA part while the connector is off.
/// </summary>
public static class MessagesHubServiceCollectionExtensions
{
    public static IServiceCollection AddMessagesHub(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddScoped<IMessageHubService, MessageHubService>();
        services.AddScoped<StorefrontChatService>();
        services.AddOptions<WhatsAppHubOptions>().BindConfiguration("WhatsAppHub")
            .Validate(o => System.Text.RegularExpressions.Regex.IsMatch(o.ApiVersion, @"^v[0-9]+\.[0-9]+$"))
            .Validate(o => o.Numbers.Count == 0 || (o.Enabled
                && o.Numbers.All(n => n.Key.Length is > 0 and <= 32 && n.Key.All(char.IsAsciiDigit)
                    && n.Value.OrgId != Guid.Empty && !string.IsNullOrWhiteSpace(n.Value.DisplayNumber) && !string.IsNullOrWhiteSpace(n.Value.AccessToken))),
                "Configure the WhatsApp hub app and a display number, organization and access token for each business number.")
            .Validate<ICrmContactIndex>((o, index) => !o.Enabled || index.IsConfigured,
                "Set Crm:ContactIndexKey before enabling the WhatsApp hub.")
            .ValidateOnStart();
        services.AddScoped<WhatsAppNumberDirectory>();
        services.AddScoped<WhatsAppChatService>();
        services.AddScoped<WhatsAppContextService>();
        services.AddScoped<WhatsAppMediaService>();
        services.AddScoped<WhatsAppWebhookProcessor>();
        services.AddScoped<IWhatsAppWebhookQueue, WhatsAppWebhookQueue>();
        services.AddScoped<WhatsAppWebhookJob>();
        services.AddScoped<WhatsAppMediaJob>();
        services.AddHttpClient<WhatsAppMediaClient>(client =>
            {
                ConfigureGraph(client);
                client.Timeout = TimeSpan.FromMinutes(2);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).RemoveAllLoggers();
        services.AddHttpClient<WhatsAppManagementClient>(ConfigureGraph)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).RemoveAllLoggers();
        services.AddHttpClient<WhatsAppTextClient>(ConfigureGraph)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }).RemoveAllLoggers();

        static void ConfigureGraph(HttpClient client)
        {
            client.BaseAddress = new Uri("https://graph.facebook.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
        }

        services.AddScoped<IMessageReplyService, MessageReplyService>();

        services.AddScoped<IMessageTemplateService, MessageTemplateService>();
        services.AddScoped<IMessageTranslationService, MessageTranslationService>();

        services.AddHttpClient<IOtaAttachmentFetcher, OtaAttachmentFetcher>(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(OtaAttachmentFetcher.CreateHandler)
            .RemoveAllLoggers();

        return services;
    }
}
