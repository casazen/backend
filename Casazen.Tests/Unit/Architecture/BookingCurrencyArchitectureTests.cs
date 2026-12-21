using System.Text.RegularExpressions;
using Xunit;

namespace Casazen.Tests.Unit.Infrastructure;

/// <summary>
/// CHF-MONEY (2026-10-30): a stay is priced, charged, refunded and shown in the currency of its property
/// (<c>StayCurrency</c>, <c>Property.Currency</c>: CHF for a house in Switzerland, EUR for any other). A house in francs used to be
/// shown in francs by the search and quoted, charged and refunded in euros, because the services of the booking path wrote <c>"EUR"</c>
/// (or <c>"eur"</c>) by hand. None of the files below may do it again: the code comes from the property, through
/// <c>StayCurrency</c>, and travels on the object (quote, booking view, cancellation preview, payment).
/// </summary>
public class BookingCurrencyArchitectureTests
{
    private static readonly string[] MoneyPathFiles =
    [
        "Casazen.Infrastructure/Bookings/Services/BookingService.cs",
        "Casazen.Infrastructure/Bookings/Services/BookingCancellationService.cs",
        "Casazen.Infrastructure/Bookings/Services/GuestBookingCancellationService.cs",
        "Casazen.Infrastructure/Bookings/Services/GuestBookingLookupService.cs",
        "Casazen.Infrastructure/Bookings/Services/CheckoutOutcomeService.cs",
        "Casazen.Infrastructure/Bookings/Services/CheckoutPaymentSettlementService.cs",
        "Casazen.Infrastructure/Payments/Services/DeferredChargeService.cs",
        "Casazen.Infrastructure/Payments/Services/PaymentRefundService.cs",
        "Casazen.Infrastructure/Payments/Services/PaymentListService.cs",
        "Casazen.Infrastructure/Calendar/Services/PublicCalendarService.cs",
        "Casazen.Infrastructure/Bookings/Services/BookingNotifier.cs",
        "Casazen.Infrastructure/Bookings/Services/OnSiteBookingRequestService.cs",
        "Casazen.Infrastructure/Payments/External/StripeService.cs",
        "Casazen.Infrastructure/Payments/External/StripeWebhookHandler.cs",
        "Casazen.Web/Bookings/Controllers/BookingController.cs",
        "Casazen.Web/Bookings/Controllers/PublicBookingsController.cs",
        "Casazen.Web/Bookings/Support/BookingMapper.cs",
        "Casazen.Web/Seo/PublicSeoService.cs",
        "Casazen.Web/ServiceRequests/DTOs/OnSiteRequestDtos.cs",
    ];

    private static readonly Regex EuroLiteral = new("\"[eE][uU][rR]\"", RegexOptions.Compiled);

    [Fact]
    public void TheBookingMoneyPath_NeverWritesTheEuroByHand()
    {
        var root = FindRepositoryRoot();
        var offenders = new List<string>();

        foreach (var relative in MoneyPathFiles)
        {
            var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(path), $"{relative} no longer exists: update the list of this test.");

            if (EuroLiteral.IsMatch(StripComments(File.ReadAllText(path))))
                offenders.Add(relative);
        }

        Assert.True(
            offenders.Count == 0,
            "A currency written as \"EUR\" in the booking money path charges, refunds or shows a house in francs in euros. Take it from the " +
            "property: StayCurrency.ForProperty / ForStripe. Offending files: " + string.Join(", ", offenders));
    }

    [Fact]
    public void TheDetector_SeesAStringOfTheEuro_AndIgnoresCommentsAndOtherWords()
    {
        Assert.Matches(EuroLiteral, StripComments("var currency = \"EUR\";"));
        Assert.Matches(EuroLiteral, StripComments("Currency = \"eur\","));
        Assert.DoesNotMatch(EuroLiteral, StripComments("// the price was \"EUR\" before CHF-MONEY"));
        Assert.DoesNotMatch(EuroLiteral, StripComments("/// <c>\"EUR\"</c> or <c>\"CHF\"</c>"));
        Assert.DoesNotMatch(EuroLiteral, StripComments("var currency = StayCurrency.ForProperty(property);"));
        Assert.DoesNotMatch(EuroLiteral, StripComments("var europe = \"Europe/Rome\";"));
    }

    private static string StripComments(string source)
    {
        var withoutBlocks = Regex.Replace(source, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        return Regex.Replace(withoutBlocks, @"//[^\r\n]*", string.Empty);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Casazen.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Casazen.sln not found above the test output folder.");
    }
}
