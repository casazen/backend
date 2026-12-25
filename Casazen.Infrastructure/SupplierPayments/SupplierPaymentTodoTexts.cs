using System.Globalization;
using System.Resources;
using Casazen.Core.SupplierPayments.Contracts;

namespace Casazen.Infrastructure.SupplierPayments;

/// <summary>The words of «Pronto da pagare»: SupplierPaymentTodoTexts.resx (Italian) and .en.resx (English), with the same keys. Numbers, the day and who did the work: nothing of what the supplier wrote.</summary>
public static class SupplierPaymentTodoTexts
{
    public const string ResourceName = "Casazen.Infrastructure.SupplierPayments.SupplierPaymentTodoTexts";

    private const int LongestName = 120;

    // Italian writes «dell'8» and «dell'11», «del» before every other day.
    private static readonly int[] DaysWithVowel = [8, 11];

    public static ResourceManager Resources { get; } = new(ResourceName, typeof(SupplierPaymentTodoTexts).Assembly);

    public static CultureInfo CultureOf(string? language) => CultureInfo.GetCultureInfo(string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "it");

    public static string Of(SupplierPaymentCase job, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(job);

        var who = job.SupplierName.Length > LongestName ? job.SupplierName[..LongestName] : job.SupplierName;
        return Fill(job.Proof.IsInOrder ? "Ready" : "ReadyToLook", culture, Amount(job, culture)!, who, Work(job, culture), Proof(job, culture));
    }

    public static string? Amount(SupplierPaymentCase job, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.Amount is { } amount ? $"{amount.ToString("N2", culture)} {(job.Currency == "EUR" ? "€" : job.Currency)}" : null;
    }

    /// <summary>All of it when the work is in order, else only what is not.</summary>
    public static string Proof(SupplierPaymentCase job, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(job);

        var proof = job.Proof;
        List<string> parts = [];
        if (proof.IsInOrder)
        {
            if (proof.NeededPhotos > 0)
                parts.Add(Fill(proof.Photos > proof.NeededPhotos ? "PhotosMore" : "Photos", culture, proof.Photos, proof.NeededPhotos));
            else
                parts.Add(proof.Photos > 0 ? Fill("PhotosFree", culture, proof.Photos) : Text("Report", culture));
            if (proof.Points > 0)
                parts.Add(Text("List", culture));
            if (proof.HasSchedule)
                parts.Add(Find($"OnTime_{job.Category}", culture) ?? Text("OnTime", culture));
            return string.Join(", ", parts);
        }

        if (proof.MissingPhotos > 0)
            parts.Add(Fill(proof.MissingPhotos == 1 ? "PhotoMissing" : "PhotosMissing", culture, proof.MissingPhotos));
        else if (proof.IsEmpty)
            parts.Add(Text("Nothing", culture));
        if (proof.DonePoints < proof.Points)
            parts.Add(Fill("ListOpen", culture, proof.DonePoints, proof.Points));
        if (proof.IsLate)
            parts.Add(proof.Late < TimeSpan.FromHours(2) ? Fill("LateMinutes", culture, (int)proof.Late.TotalMinutes) : Fill("LateHours", culture, (int)proof.Late.TotalHours));
        return string.Join(", ", parts);
    }

    private static string Work(SupplierPaymentCase job, CultureInfo culture)
    {
        var work = Find($"Work_{job.Category}", culture) ?? Text("Work", culture);
        return job.Day is { } day ? Fill(DaysWithVowel.Contains(day.Day) ? "WorkOnVowelDay" : "WorkOnDay", culture, work, day.ToString("d MMMM", culture)) : work;
    }

    private static string Fill(string key, CultureInfo culture, params object[] values) => string.Format(culture, Text(key, culture), values);

    private static string Text(string key, CultureInfo culture) => Find(key, culture) ?? throw new MissingManifestResourceException($"No text for '{key}' in {ResourceName}.");

    private static string? Find(string key, CultureInfo culture) => Resources.GetString(key, culture);
}
