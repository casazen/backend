using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.External;
using Microsoft.Extensions.Options;
using Resend;

namespace Casazen.Web.Extensions;

public static class EmailServiceCollectionExtensions
{
    private const string MarketingHttpClient = "resend-marketing";

    /// <summary>
    /// The single email pipeline: typed <see cref="EmailOptions"/> (section <c>Email</c>), links from
    /// <c>App:PublicSiteBaseUrl</c>, the Resend sender and the Hangfire queue. Outside Development and Testing the
    /// configuration is validated at startup, so a missing sender, API key or public URL stops the deploy with a clear
    /// error instead of losing every email (context <c>docs/documentazione-tecnica.md#13-inbox-crm-e-marketing</c>).
    /// </summary>
    public static IServiceCollection AddCasazenEmail(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var emailOptions = services.AddOptions<EmailOptions>()
            .Bind(configuration.GetSection(EmailOptions.SectionName))
            .PostConfigure(options =>
            {
                if (string.IsNullOrWhiteSpace(options.ApiKey))
                    options.ApiKey = configuration[EmailOptions.LegacyResendApiKeyKey];
            });
        var publicSiteOptions = services.AddOptions<PublicSiteOptions>()
            .Bind(configuration.GetSection(PublicSiteOptions.SectionName))
            .PostConfigure(options => options.ApplySeoAlias(configuration));

        if (EmailConfigurationPolicy.RequiresCompleteConfiguration(environment))
        {
            services.AddSingleton<IValidateOptions<EmailOptions>, EmailOptionsValidator>();
            services.AddSingleton<IValidateOptions<PublicSiteOptions>, PublicSiteOptionsValidator>();
            emailOptions.ValidateOnStart();
            publicSiteOptions.ValidateOnStart();
        }

        services.AddOptions<ResendClientOptions>()
            .Configure<IOptions<EmailOptions>>((resend, email) =>
            {
                resend.ApiToken = email.Value.ApiKey?.Trim() ?? string.Empty;
                resend.ThrowExceptions = false;
                if (!string.IsNullOrWhiteSpace(email.Value.ApiUrl))
                    resend.ApiUrl = email.Value.ApiUrl.Trim().TrimEnd('/');
            });
        services.AddHttpClient<IResend, ResendClient>(client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddHttpClient(MarketingHttpClient, client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddKeyedScoped<IResend>(ResendEmailService.MarketingAccount, (provider, _) =>
        {
            var email = provider.GetRequiredService<IOptions<EmailOptions>>().Value;
            var options = new ResendClientOptions { ApiToken = email.MarketingApiKey?.Trim() ?? string.Empty, ThrowExceptions = false };
            if (!string.IsNullOrWhiteSpace(email.ApiUrl))
                options.ApiUrl = email.ApiUrl.Trim().TrimEnd('/');
            return new ResendClient(new FixedOptionsSnapshot<ResendClientOptions>(options),
                provider.GetRequiredService<IHttpClientFactory>().CreateClient(MarketingHttpClient));
        });

        services.AddScoped<IEmailService, ResendEmailService>();
        services.AddSingleton<PublicSiteLinks>();
        services.AddSingleton<MarketingUnsubscribeLinks>();
        services.AddSingleton<AccountantPackageLinks>();
        services.AddScoped<IEmailQueue, HangfireEmailQueue>();
        services.AddOptions<Auth0InvitationOptions>()
            .Bind(configuration.GetSection("Auth0:AccountInvitations"))
            .Validate(options => options.IsValid(), "Auth0 account invitations require an organization, a SPA client and a database connection.")
            .ValidateOnStart();
        services.AddScoped<Auth0InvitationLinks>();
        services.AddScoped<EmailDeliveryJob>();
        services.AddScoped<IGuestCheckInLinkEmailQueue, GuestCheckInLinkEmailQueue>();
        services.AddScoped<GuestCheckInLinkEmailJob>();
        services.AddScoped<BookingConfirmationEmailJob>();
        services.AddScoped<IGuestEmailBrandingProvider, GuestEmailBrandingProvider>();
        services.AddScoped<IGuestEmailLanguageProvider, GuestEmailLanguageProvider>();

        return services;
    }

    private sealed class FixedOptionsSnapshot<TOptions>(TOptions value) : IOptionsSnapshot<TOptions>
        where TOptions : class
    {
        public TOptions Value => value;

        public TOptions Get(string? name) => value;
    }
}
