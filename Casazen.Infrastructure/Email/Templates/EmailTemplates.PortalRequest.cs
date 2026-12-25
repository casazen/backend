using System.Globalization;

namespace Casazen.Infrastructure.Email.Templates;

/// <summary>The request of a user name to the office that runs a public site. It goes out in the name of the client and the answer goes to the client.</summary>
public static partial class EmailTemplates
{
    public static partial class Names
    {
        public const string PortalRequest = "portal-request";
    }

    public static EmailContent PortalRequest(CultureInfo culture, PortalRequestLetter letter)
    {
        ArgumentNullException.ThrowIfNull(letter);
        var builder = new EmailHtmlBuilder(culture).Paragraph("PortalRequest_Greeting").Paragraph("PortalRequest_Body", letter.Sender, letter.Houses.Count, letter.Portal);
        foreach (var (key, value) in letter.Lines)
            builder.Paragraph(key, value);
        return builder
            .Paragraph("PortalRequest_Houses")
            .ValueList(letter.Houses)
            .Muted("PortalRequest_Answer", letter.ReplyTo)
            .Build("PortalRequest_Subject", letter.Portal, letter.Sender) with
        { ReplyTo = letter.ReplyTo };
    }

    /// <summary>The same words of the e-mail, for who reads them before sending.</summary>
    public static (string Subject, string Body) PortalRequestText(CultureInfo culture, PortalRequestLetter letter)
    {
        ArgumentNullException.ThrowIfNull(letter);
        string Text(string key, params object?[] args) => string.Format(culture, EmailTexts.Get(key, culture), args);
        var lines = new List<string> { Text("PortalRequest_Greeting"), string.Empty, Text("PortalRequest_Body", letter.Sender, letter.Houses.Count, letter.Portal), string.Empty };
        lines.AddRange(letter.Lines.Select(line => Text(line.Key, line.Value)));
        lines.Add(string.Empty);
        lines.Add(Text("PortalRequest_Houses"));
        lines.AddRange(letter.Houses.Select(house => $"- {house}"));
        lines.Add(string.Empty);
        lines.Add(Text("PortalRequest_Answer", letter.ReplyTo));
        return (Text("PortalRequest_Subject", letter.Portal, letter.Sender), string.Join('\n', lines));
    }
}

public sealed record PortalRequestLetter(string Portal, string Sender, string ReplyTo, IReadOnlyList<(string Key, string Value)> Lines, IReadOnlyList<string> Houses);
