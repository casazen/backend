using Casazen.Infrastructure.GuestPortal;
using Hangfire;
using Stripe;

namespace Casazen.Web.BackgroundJobs;

public sealed class GuestHostExtraPaymentDeadlineJob(GuestHostExtraService extras, ILogger<GuestHostExtraPaymentDeadlineJob> logger)
{
    public const string RecurringJobId = "guest-host-extra-payment-deadlines";
    public const string Cron = "*/15 * * * *";

    // Always scheduled: approved extras that already exist keep their deadline even if the flag is turned off afterwards.
    [DisableConcurrentExecution(600)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        foreach (var (orgId, orderId) in await extras.PaymentDeadlineDueAsync(200, ct))
        {
            try
            {
                await extras.EnforcePaymentDeadlineAsync(orgId, orderId, ct);
            }
            catch (StripeException ex)
            {
                logger.LogWarning("Payment deadline of extra order {OrderId} of org {OrgId} will retry, Stripe code {StripeCode}",
                    orderId, orgId, ex.StripeError?.Code);
            }
        }
        foreach (var (orgId, orderId) in await extras.RequestFollowUpDueAsync(200, ct))
        {
            try
            {
                await extras.FollowUpRequestAsync(orgId, orderId, ct);
            }
            catch (StripeException ex)
            {
                logger.LogWarning("Follow-up of extra request {OrderId} of org {OrgId} will retry, Stripe code {StripeCode}",
                    orderId, orgId, ex.StripeError?.Code);
            }
        }
    }
}
