namespace Casazen.Core.Marketing;

// One content drives the preview, the e-mail sent and the post published, so what the host approves is what the guest receives.
public sealed record MarketingCreative(
    string Headline = "",
    string Preheader = "",
    string Body = "",
    IReadOnlyList<string>? Hashtags = null,
    string CallToAction = "",
    IReadOnlyList<string>? MediaUrls = null,
    string? Html = null,
    IReadOnlyList<string>? Credits = null)
{
    public IReadOnlyList<string> Tags => Hashtags ?? [];

    public IReadOnlyList<string> Media => MediaUrls ?? [];

    // The author and licence of the free photos the content uses, written by the server from the media library, never by the host or the AI:
    // their licences ask for the credit wherever the photo appears.
    public IReadOnlyList<string> CreditLines => Credits ?? [];
}

public static class MarketingChannels
{
    public const string Email = "email";
    public const string Newsletter = "newsletter";
    public const string Instagram = "instagram";
    public const string Facebook = "facebook";
    public const string LinkedIn = "linkedin";

    public static readonly string[] All = [Email, Newsletter, Instagram, Facebook, LinkedIn,
        "google-ads", "meta-ads", "linkedin-ads", "microsoft-ads", "chatgpt-ads"];

    public static readonly string[] Social = [Instagram, Facebook, LinkedIn];

    public static bool IsEmail(string channel) => channel is Email or Newsletter;

    public static bool IsSocial(string channel) => Social.Contains(channel);

    public static bool IsMeta(string channel) => channel is Instagram or Facebook;
}

public static class MarketingChannelRules
{
    public const int SubjectMax = 200;
    public const int HeadlineMax = 160;
    public const int PreheaderMax = 150;
    public const int CallToActionMax = 60;
    public const int EmailBodyMax = 20000;
    public const int EmailHtmlMax = 60000;
    public const int HashtagMax = 60;
    public const int InstructionMax = 1000;

    // Instagram (2,200 characters, 30 hashtags) and LinkedIn (3,000) refuse longer posts; Facebook accepts more, but its feed cuts a long one.
    public static int CaptionMax(string channel) => channel switch
    {
        MarketingChannels.Instagram => 2200,
        MarketingChannels.LinkedIn => 3000,
        MarketingChannels.Facebook => 5000,
        _ => EmailBodyMax,
    };

    public static int HashtagsMax(string channel) => channel switch
    {
        MarketingChannels.Instagram => 30,
        MarketingChannels.Facebook or MarketingChannels.LinkedIn => 10,
        _ => 0,
    };

    public static int MediaMax(string channel) => channel switch
    {
        MarketingChannels.Instagram or MarketingChannels.Facebook => 10,
        MarketingChannels.LinkedIn => 9,
        MarketingChannels.Email or MarketingChannels.Newsletter => 1,
        _ => 0,
    };

    public static string Caption(MarketingCreative creative)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(creative.Headline)) parts.Add(creative.Headline.Trim());
        if (!string.IsNullOrWhiteSpace(creative.Body)) parts.Add(creative.Body.Trim());
        if (!string.IsNullOrWhiteSpace(creative.CallToAction)) parts.Add(creative.CallToAction.Trim());
        if (creative.Tags.Count > 0) parts.Add(string.Join(' ', creative.Tags.Select(t => "#" + t)));
        if (creative.CreditLines.Count > 0) parts.Add(string.Join('\n', creative.CreditLines));
        return string.Join("\n\n", parts);
    }

    public static string NormalizeHashtag(string value)
    {
        var text = value.Trim().TrimStart('#');
        return new string(text.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
    }

    public static MarketingCreative Normalize(MarketingCreative creative) => creative with
    {
        Headline = (creative.Headline ?? "").Trim(),
        Preheader = (creative.Preheader ?? "").Trim(),
        Body = (creative.Body ?? "").Replace("\r\n", "\n").Trim(),
        CallToAction = (creative.CallToAction ?? "").Trim(),
        Hashtags = creative.Tags.Select(NormalizeHashtag).Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        MediaUrls = creative.Media.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).Distinct().ToList(),
        Html = string.IsNullOrWhiteSpace(creative.Html) ? null : creative.Html,
        Credits = creative.CreditLines.Count == 0 ? null : creative.CreditLines,
    };

    public static string? Validate(string channel, string subject, MarketingCreative creative, Func<string, bool> isPublicMedia)
    {
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > SubjectMax || subject.Contains('\n'))
            return "marketing_subject_invalid";
        if (creative.Headline.Length > HeadlineMax || creative.Headline.Contains('\n'))
            return "marketing_headline_invalid";
        if (creative.CallToAction.Length > CallToActionMax || creative.CallToAction.Contains('\n'))
            return "marketing_cta_invalid";
        if (creative.Media.Count > MediaMax(channel) || creative.Media.Any(u => !isPublicMedia(u)))
            return "marketing_media_invalid";

        if (MarketingChannels.IsEmail(channel))
        {
            if (creative.Preheader.Length > PreheaderMax || creative.Preheader.Contains('\n'))
                return "marketing_preheader_invalid";
            if (creative.Tags.Count > 0)
                return "marketing_hashtags_invalid";
            if (creative.Html is { } html ? html.Length > EmailHtmlMax : creative.Body.Length > EmailBodyMax)
                return "marketing_body_too_long";
            if (creative.Html is null && string.IsNullOrWhiteSpace(creative.Body))
                return "marketing_body_required";
            return null;
        }

        if (creative.Html is not null || creative.Preheader.Length > 0)
            return "marketing_email_fields_invalid";
        if (creative.Tags.Count > HashtagsMax(channel) || creative.Tags.Any(t => t.Length > HashtagMax))
            return "marketing_hashtags_invalid";
        if (string.IsNullOrWhiteSpace(creative.Body))
            return "marketing_body_required";
        if (Caption(creative).Length > CaptionMax(channel))
            return "marketing_body_too_long";
        return null;
    }
}
