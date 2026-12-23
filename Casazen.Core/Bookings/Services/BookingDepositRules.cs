using Casazen.Core.Entities;
using Microsoft.Extensions.Configuration;

namespace Casazen.Core.Services;

public static class BookingDepositRules
{
    public const string PaymentDescription = "Direct checkout - deposit";

    public const string PercentSetting = "DirectBooking:DepositPercent";

    public const int DefaultPercent = 30;

    // Stripe refuses a charge under half a unit of the currency: neither part may get near it.
    private const decimal MinimumPart = 1m;

    public static int GetPercent(IConfiguration configuration) =>
        Math.Clamp(configuration.GetValue(PercentSetting, DefaultPercent), 1, 99);

    public static decimal AmountOf(decimal total, int percent) =>
        Math.Round(total * percent / 100m, 2, MidpointRounding.AwayFromZero);

    public static bool IsPayable(decimal total, int percent)
    {
        var deposit = AmountOf(total, percent);
        return deposit >= MinimumPart && total - deposit >= MinimumPart;
    }

    public static Payment? FindPayment(IEnumerable<Payment> payments) =>
        payments
            .Where(p => p.Description == PaymentDescription)
            .OrderByDescending(p => DeferredCharges.IsCollected(p.Status))
            .ThenByDescending(p => p.CreatedAt)
            .FirstOrDefault();
}
