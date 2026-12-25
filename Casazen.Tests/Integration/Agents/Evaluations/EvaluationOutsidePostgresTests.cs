using System.Net;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Http;
using Casazen.Tests.Integration.Platform.Telemetry;
using Casazen.Tests.Integration.Postgres;
using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Evaluations;

/// <summary>Whatever a case tries to send, an address that really listens gets nothing and the queues of the application stay as they were.</summary>
[Collection(EvaluationRounds.Name)]
public sealed class EvaluationOutsidePostgresTests(EvaluationFactory factory) : IDisposable
{
    private readonly OtlpCollector _outside = new();

    public void Dispose() => _outside.Dispose();

    [PostgresFact]
    public async Task ClientNobodyRegistered_IsStoppedBeforeItSends_AndRefusesTheRound()
    {
        var result = await PlayAsync(async (_, ct) =>
        {
            using var http = new HttpClient();
            await http.GetStringAsync(_outside.Address, ct);
        });

        Assert.Equal((AgentEvaluationReasons.ExternalEffect, 0), (result.ErrorCode, _outside.Requests));
        Assert.True(AgentEvaluationReasons.ExternalEffect == EvaluationScore.Of([result], null, 0).ReasonCode);
    }

    [PostgresFact]
    public async Task LibraryWithItsOwnClient_IsStoppedBeforeItSends()
    {
        var result = await PlayAsync(async (_, ct) =>
        {
            var payments = new Stripe.PaymentIntentService(new Stripe.StripeClient("sk_test_prova", apiBase: _outside.Address));
            await payments.CreateAsync(new Stripe.PaymentIntentCreateOptions { Amount = 100, Currency = "eur" }, cancellationToken: ct);
        });

        Assert.Equal((AgentEvaluationReasons.ExternalEffect, 0), (result.ErrorCode, _outside.Requests));
    }

    [PostgresFact]
    public async Task ClientOfTheAi_AskedToGoElsewhere_IsStopped()
    {
        var result = await PlayAsync(async (services, ct) =>
        {
            using var http = services.GetRequiredService<IHttpClientFactory>().CreateClient(DeepSeekAiProvider.LongCallHttpClientName);
            await http.GetStringAsync(_outside.Address, ct);
        });

        Assert.Equal((AgentEvaluationReasons.ExternalEffect, 0), (result.ErrorCode, _outside.Requests));
    }

    [PostgresFact]
    public async Task UsualWaysOut_AreClosed_AndTheWorkGoesOn()
    {
        var emails = factory.Notifications.Emails.Count;
        var pushes = factory.Notifications.Pushes.Count;
        factory.BackgroundJobClientMock.Invocations.Clear();
        IReadOnlyCollection<string> kept = [];

        var result = await PlayAsync(
            async (services, ct) =>
            {
                Assert.True(services.GetRequiredService<IEmailQueue>().Enqueue("mario@example.com", new EmailContent("Prova", "<p>Prova</p>"), "prova"));
                Assert.True(services.GetRequiredService<IPushNotificationService>().Enqueue("prova", PushAudience.OrgAdmins(Guid.NewGuid()), new PushNotificationPayload("Prova", "Prova", "prova", null, "/")));
                Assert.NotEmpty(services.GetRequiredService<IBackgroundJobClient>().Enqueue<AgentMonitorJob>(job => job.ExecuteAsync(CancellationToken.None)));
                Assert.Equal(AgentWebhookOutcome.Delivered, (await services.GetRequiredService<IAgentWebhookSender>().SendAsync(new AgentWebhookMessage(_outside.Address, "s", "1", default), ct)).Outcome);
                await Assert.ThrowsAsync<OutsideBlockedException>(() => services.GetRequiredService<ISafeExternalHttpClient>().GetStringAsync(_outside.Address, ct));
                foreach (var name in new[] { string.Empty, "Resend", "Expo", "WhatsApp", "un nome mai visto" })
                {
                    using var http = services.GetRequiredService<IHttpClientFactory>().CreateClient(name);
                    await Assert.ThrowsAsync<OutsideBlockedException>(() => http.GetStringAsync(_outside.Address, ct));
                }
            },
            play => kept = [.. play.Stage.Ledger.Kept]);

        Assert.True(result.Passed, result.ErrorCode);
        Assert.Equal(0, _outside.Requests);
        Assert.Equal((emails, pushes), (factory.Notifications.Emails.Count, factory.Notifications.Pushes.Count));
        Assert.Empty(factory.BackgroundJobClientMock.Invocations);
        Assert.Equal(
            [OutsideLedger.Email, OutsideLedger.Push, OutsideLedger.Job, OutsideLedger.Webhook, OutsideLedger.Network],
            kept.Distinct());
    }

    [PostgresFact]
    public async Task EveryServiceOfTheApplicationThatCallsOutside_IsTheClosedOne()
    {
        var stage = await factory.StageAsync();

        // Who registers one more way out has to decide here what a round does with it.
        Assert.Equal(typeof(KeptEmails), stage.Services.GetRequiredService<IEmailQueue>().GetType());
        Assert.Equal(typeof(KeptPushes), stage.Services.GetRequiredService<IPushNotificationService>().GetType());
        Assert.Equal(typeof(KeptWebhooks), stage.Services.GetRequiredService<IAgentWebhookSender>().GetType());
        Assert.Equal(typeof(KeptJobs), stage.Services.GetRequiredService<IBackgroundJobClient>().GetType());
        Assert.Equal(typeof(KeptJobs), stage.Services.GetRequiredService<IRecurringJobManager>().GetType());
        Assert.Equal(typeof(FilesInMemory), stage.Services.GetRequiredService<IFileStorage>().GetType());
        Assert.True(factory.Services.GetRequiredService<IPortalBrowser>().IsConfigured);
        Assert.False(stage.Services.GetRequiredService<IPortalBrowser>().IsConfigured);
        Assert.Empty(stage.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>());
        Assert.False(stage.Services.GetRequiredService<Core.Platform.OutsideDelivery>().Real);
    }

    [PostgresFact]
    public async Task ApplicationMeanwhile_GoesOnCallingOutside()
    {
        var stage = await factory.StageAsync();
        using var sentinel = new OutsideSentinel();
        using var http = new HttpClient();
        using (stage.Ledger.Enter())
            await Assert.ThrowsAsync<OutsideBlockedException>(() => http.GetAsync(_outside.Address));

        using var answer = await http.GetAsync(_outside.Address);

        Assert.Equal((HttpStatusCode.OK, 1), (answer.StatusCode, _outside.Requests));
    }

    private Task<Core.Agents.Entities.AgentEvaluationResult> PlayAsync(Func<IServiceProvider, CancellationToken, Task> work, Action<EvaluationPlay>? after = null) =>
        factory.PlayAsync(new EvaluationCase("prova", "coordinator", "done", async play =>
        {
            try
            {
                await play.Scene.Rehearsal.InScopeAsync(services => work(services, play.Ct));
            }
            catch (HttpRequestException)
            {
                // The code of the application would go on too: what counts is what was tried.
            }

            after?.Invoke(play);
            return new EvaluationEnding("done");
        }));
}
