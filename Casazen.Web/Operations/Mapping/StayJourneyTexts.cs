using System.Globalization;
using Casazen.Core.Operations.Services;
using Casazen.Web.Resources;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Operations.Mapping;

public sealed class StayJourneyTexts(IStringLocalizer<SharedResources> t)
{
    public string Label(string key, bool inSwitzerland = false) =>
        t[inSwitzerland && key == StayStepKeys.Alloggiati ? "StayStep_alloggiati_ch" : $"StayStep_{key}"].Value;

    public string Text(StayStepText text) =>
        string.Format(CultureInfo.CurrentUICulture, t[$"StayJourney_{text.Code}"].Value, text.Args.Select(Format).ToArray());

    /// <summary>The same text for a chip of the journey; null when the step has no shorter form.</summary>
    public string? Short(StayStepText text)
    {
        var found = t[$"StayJourneyShort_{text.Code}"];
        return found.ResourceNotFound ? null : string.Format(CultureInfo.CurrentUICulture, found.Value, text.Args.Select(Format).ToArray());
    }

    public string? Blocked(string? reason) => reason is null ? null : t[$"StayJourneyBlocked_{reason}"].Value;

    private static object Format(object arg) => arg is decimal amount ? amount.ToString("N2", CultureInfo.CurrentUICulture) : arg;
}
