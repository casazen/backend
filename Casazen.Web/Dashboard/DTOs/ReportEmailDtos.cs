using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Casazen.Core.Dashboard.Contracts;
using Casazen.Core.Dashboard.Entities;

namespace Casazen.Web.Dashboard.DTOs;

public sealed record ReportEmailSettingsDto(
    bool Enabled,
    string RecipientUserId,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ReportEmailFrequency Frequency,
    bool Overview,
    bool Margins,
    bool Collections,
    DateOnly? NextSendOn,
    IReadOnlyList<ReportEmailRecipient> Recipients)
{
    public static ReportEmailSettingsDto Of(ReportEmailSettings settings) => new(
        settings.Enabled,
        settings.RecipientUserId,
        settings.Frequency,
        settings.Parts.HasFlag(ReportEmailParts.Overview),
        settings.Parts.HasFlag(ReportEmailParts.Margins),
        settings.Parts.HasFlag(ReportEmailParts.Collections),
        settings.NextSendOn,
        settings.Recipients);
}

public sealed record EnableReportEmailRequest
{
    [Required]
    public string RecipientUserId { get; init; } = string.Empty;

    [EnumDataType(typeof(ReportEmailFrequency))]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ReportEmailFrequency Frequency { get; init; }

    public bool Overview { get; init; }

    public bool Margins { get; init; }

    public bool Collections { get; init; }

    public ReportEmailParts Parts =>
        (Overview ? ReportEmailParts.Overview : ReportEmailParts.None)
        | (Margins ? ReportEmailParts.Margins : ReportEmailParts.None)
        | (Collections ? ReportEmailParts.Collections : ReportEmailParts.None);
}
