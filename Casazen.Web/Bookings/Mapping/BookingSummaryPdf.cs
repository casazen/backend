using System.Globalization;
using Casazen.Core.Bookings.Contracts;
using Casazen.Core.Documents;
using Casazen.Web.Resources;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Bookings.Mapping;

public static class BookingSummaryPdf
{
    // Never the guest's documents nor any access secret: the summary leaves the platform as a file.
    public static PdfDocumentContent Build(BookingSummaryFacts facts, bool withAmounts, IStringLocalizer<SharedResources> t, CultureInfo culture)
    {
        var nights = facts.Departure.DayNumber - facts.Arrival.DayNumber;
        var property = facts.PropertyShortCode is { } code ? $"{code} · {facts.PropertyName}" : facts.PropertyName;
        var channel = facts.ChannelLabel ?? facts.Source.ToString();
        var rows = new List<IReadOnlyList<string>>
        {
            new[] { t["BookingSummaryCode"].Value, facts.BookingCode },
            new[] { t["BookingSummaryProperty"].Value, property },
            new[] { t["BookingSummaryDates"].Value, string.Format(culture, t["BookingSummaryDatesValue"].Value, facts.Arrival.ToString("d", culture), facts.Departure.ToString("d", culture), nights) },
            new[] { t["BookingSummaryGuests"].Value, string.Format(culture, t["BookingSummaryGuestsValue"].Value, facts.Guests, facts.HolderName) },
            new[] { t["BookingSummaryChannel"].Value, facts.ExternalCode is { } external ? $"{channel} · {external}" : channel },
            new[] { t["BookingSummaryStatus"].Value, facts.Status.ToString() },
        };
        var blocks = new List<PdfBlock>
        {
            new PdfTable([new PdfTableColumn(string.Empty), new PdfTableColumn(string.Empty)], rows) { Style = PdfTableStyle.Lines },
        };

        if (withAmounts)
        {
            var money = facts.Money;
            string Amount(decimal value) => string.Create(culture, $"{value:N2} {money.Currency}");
            var lines = new List<PdfTotalLine>
            {
                new(t["BookingSummaryTotal"].Value, Amount(money.Total), Emphasis: true),
                new(t["BookingSummaryCollected"].Value, Amount(money.Collected)),
                new(t["BookingSummaryToCollect"].Value, Amount(money.ToCollect)),
            };
            if (money.ChannelCommission is { } commission)
                lines.Add(new(t["BookingSummaryCommission"].Value, Amount(commission)));
            blocks.Add(new PdfHeading(t["BookingSummaryAmounts"].Value));
            blocks.Add(new PdfTotals(lines));
        }

        if (facts.StaffNotes.Count > 0)
        {
            blocks.Add(new PdfHeading(t["BookingSummaryNotes"].Value));
            blocks.AddRange(facts.StaffNotes.Select(note => new PdfParagraph(note)));
        }

        return new PdfDocumentContent(string.Format(culture, t["BookingSummaryTitle"].Value, facts.BookingCode), blocks)
        {
            Language = culture.TwoLetterISOLanguageName == "en" ? "en-GB" : "it-IT",
        };
    }
}
