using System.Globalization;

namespace Casazen.Infrastructure.Email.Templates;

public static partial class EmailTemplates
{
    public static partial class Names
    {
        public const string MarketingConfirmation = "marketing-confirmation";
    }

    /// <summary>
    /// The e-mail that asks a person to confirm that an address is theirs and that they want the offers and news of an org (the double opt-in
    /// of the marketing consent). It says what the person signed up to and with whom, carries the signed link to the
    /// page that records the confirmation, says how long the link works and that, if it was not the person, ignoring the message is enough and
    /// nothing will be sent. It holds no tracking pixel and names nobody: the address that receives it is the only personal datum, and it is
    /// not in the body. Every dynamic value is HTML-encoded by the builder.
    /// </summary>
    /// <param name="orgName">The org the person subscribed to (its public name).</param>
    /// <param name="confirmUrl">The page of the link, with the signed values in its fragment (<see cref="PublicSiteLinks.MarketingConfirm"/>).</param>
    /// <param name="expiresAtUtc">End of validity of the link (shown in Italian time).</param>
    /// <param name="wording">
    /// <see cref="MarketingConfirmationWording.Request"/> when the person asked (a form, the checkout, the guest page);
    /// <see cref="MarketingConfirmationWording.Invitation"/> when the host asks for a person who never did: the message must not claim a request
    /// nobody made, because it is itself the request for the consent.
    /// </param>
    public static EmailContent MarketingConfirmation(
        CultureInfo culture,
        string orgName,
        string confirmUrl,
        DateTime expiresAtUtc,
        MarketingConfirmationWording wording = MarketingConfirmationWording.Request)
    {
        var invitation = wording == MarketingConfirmationWording.Invitation;
        var builder = new EmailHtmlBuilder(culture);
        return builder
            .Paragraph("MarketingConfirmation_Greeting")
            .Paragraph(invitation ? "MarketingConfirmationInvitation_Body" : "MarketingConfirmation_Body", orgName)
            .Button("MarketingConfirmation_Cta", confirmUrl)
            .LinkFallback("MarketingConfirmation_LinkFallback", confirmUrl)
            .Muted("MarketingConfirmation_Validity", builder.FormatInstant(expiresAtUtc))
            .Muted(invitation ? "MarketingConfirmationInvitation_Ignore" : "MarketingConfirmation_Ignore")
            .Build(invitation ? "MarketingConfirmationInvitation_Subject" : "MarketingConfirmation_Subject", orgName);
    }
}

public enum MarketingConfirmationWording
{
    Request = 0,

    Invitation = 1,
}
