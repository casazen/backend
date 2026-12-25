using System.Text;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Properties.Services;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Tools;

public static class NewHouseToolCodes
{
    public const string NextMissing = "properties.next_missing";
    public const string NothingMissing = "properties.nothing_missing";
    public const string Unfinished = "properties.unfinished";
    public const string Created = "properties.created";
    public const string Saved = "properties.saved";
    public const string AlreadySaved = "properties.already_saved";
    public const string CinSaved = "properties.cin_saved";
    public const string CinInvalid = CinFormat.InvalidFormatCode;
    public const string CinTaken = "duplicate_cin";
    public const string CinNotForThisCountry = "properties.cin_not_needed";
    public const string DocumentRead = "properties.document_read";
    public const string DocumentNotFound = "properties.document_not_found";
    public const string DocumentUnreadable = "properties.document_unreadable";
    public const string LongRentHouse = "properties.long_rent_house";
    public const string NotActive = "properties.not_active";
    public const string Publishing = "properties.publishing";
    public const string AlreadyPublishing = "properties.already_publishing";
    public const string PlanLimit = "plan_limit_reached";
}

public sealed record HouseSetup(Property House, IReadOnlyList<HouseSetupStep> Steps)
{
    public bool IsActive => House.ComplianceStatus == PropertyComplianceStatus.Active;

    public HouseSetupStep? Next(IReadOnlyCollection<string>? later = null) => Steps.FirstOrDefault(step => later?.Contains(step.Code) != true);
}

/// <summary>A house being prepared. Nothing is kept aside: what is missing is read every time from the house, so the work goes on from there whoever left it.</summary>
public sealed class NewHouseDesk(AppDbContext db, IPropertyCompletenessService completeness, IPropertyDocumentService documents, IContractTextReader texts, IFeatureFlags features)
{
    public async Task<HouseSetup> OpenAsync(Guid orgId, Guid propertyId, CancellationToken ct)
    {
        var house = await db.Properties.AsNoTracking().FirstOrDefaultAsync(property => property.Id == propertyId && property.OrgId == orgId, ct);
        if (house is null || await completeness.GetAsync(orgId, propertyId, ct) is not { } report)
            throw new NotFoundException($"House {propertyId} is not in the organization") { Code = "property_not_found", MessageKey = "PropertyNotFound" };
        if (!PropertyRentalModeRules.IsShort(house))
            throw new DomainRuleException(NewHouseToolCodes.LongRentHouse, "Forbidden");

        return new HouseSetup(house, HouseSetupRules.Of(report, house.ComplianceStatus == PropertyComplianceStatus.Active, features.IsEnabled(FeatureFlags.OctorateConnector)));
    }

    public async Task<HouseSetup> AgainAsync(Guid orgId, Guid propertyId, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        return await OpenAsync(orgId, propertyId, ct);
    }

    public async Task<List<PropertyDocument>> DocumentsAsync(Guid propertyId) =>
        [.. (await documents.GetByPropertyIdAsync(propertyId)).OrderBy(document => document.DocumentType == DocumentType.CinCertificate ? 0 : 1).ThenByDescending(document => document.UploadedAt)];

    /// <param name="alsoScanned">Reading a scan takes long: only when the person asked to read the document.</param>
    /// <returns><c>null</c> when the document has no words that can be read.</returns>
    public async Task<string?> TextOfAsync(PropertyDocument document, bool alsoScanned, CancellationToken ct)
    {
        await using var content = await documents.OpenContentAsync(document);
        if (content is null)
            return null;

        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, ct);
        try
        {
            var bytes = copy.ToArray();
            var text = alsoScanned ? await texts.ReadAsync(bytes, ct) : await texts.ReadDigitalAsync(bytes, ct);
            return string.IsNullOrWhiteSpace(text?.Text) ? null : text.Text;
        }
        catch (Exception ex) when (ex is InvalidDataException or ContractTextUnavailableException)
        {
            return null;
        }
    }

    /// <summary>A code nobody can point at on the paper was not read there: it was made up.</summary>
    public static bool IsWritten(string cin, string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var letters = new StringBuilder(text.Length);
        foreach (var letter in text.Where(char.IsLetterOrDigit))
            letters.Append(char.ToUpperInvariant(letter));
        return CinFormat.Normalize(cin) is { } code && letters.ToString().Contains(code, StringComparison.Ordinal);
    }

    public static object? OutputOf(HouseSetupStep? step) => step is null ? null : new { missing = step.Code, how = step.Way, page = step.Page };

    /// <summary>The house first: its page is where the photos and the documents are added.</summary>
    public static IReadOnlyList<AgentEvidence> Evidence(Guid propertyId, HouseSetupStep? next = null)
    {
        var house = new AgentEvidence("property", HouseSetupRules.PageOf(propertyId));
        return next is { Way: HouseSetupWay.Page } && next.Page != house.Reference ? [house, new AgentEvidence("property", next.Page)] : [house];
    }
}
