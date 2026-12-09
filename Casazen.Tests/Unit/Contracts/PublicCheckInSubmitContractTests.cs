using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Casazen.Core.Entities;
using Casazen.Web.DTOs.CheckIn;
using Xunit;

namespace Casazen.Tests.Unit.Contracts;

/// <summary>
/// Contract between the guest portal form (frontend <c>PublicCheckInSubmitRequest</c> / <c>StayGuestSubmit</c>) and the
/// API DTOs (A5-04: the API started requiring <c>gender</c> and the form never sent it; CO-12: one entry per guest of
/// the stay). The frontend mirror is <c>src/features/checkin/__tests__/checkin-contract.test.ts</c>: it checks that the
/// form produces exactly <c>Fixtures/public-checkin-submit.frontend.json</c> and sends every field listed here.
/// </summary>
public class PublicCheckInSubmitContractTests
{
    private static readonly string[] FrontendRequiredFields = ["guests"];

    private static readonly string[] FrontendRequiredGuestFields =
    [
        "citizenshipName",
        "dateOfBirth",
        "firstName",
        "lastName",
        "type",
    ];

    [Fact]
    public void RequiredProperties_Always_MatchFrontendContractList()
    {
        Assert.Equal(FrontendRequiredFields, RequiredJsonNames(typeof(PublicCheckInSubmitRequest)));
        Assert.Equal(FrontendRequiredGuestFields, RequiredJsonNames(typeof(StayGuestSubmitDto)));
    }

    [Fact]
    public void FrontendSamplePayload_Deserialized_PassesValidationWithEveryRequiredField()
    {
        var json = File.ReadAllText(Path.Combine(System.AppContext.BaseDirectory, "Fixtures", "public-checkin-submit.frontend.json"));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());

        var request = JsonSerializer.Deserialize<PublicCheckInSubmitRequest>(json, options);

        Assert.NotNull(request);
        AssertValid(request);
        Assert.False(request.MarketingConsent);
        Assert.Equal(2, request.Guests.Count);
        foreach (var guest in request.Guests)
            AssertValid(guest);
        Assert.Equal(("HeadOfFamily", Gender.Female), (request.Guests[0].Type, request.Guests[0].Gender));
        Assert.Equal(("FamilyMember", Gender.Male), (request.Guests[1].Type, request.Guests[1].Gender));

        using var document = JsonDocument.Parse(json);
        foreach (var field in FrontendRequiredFields)
            Assert.True(document.RootElement.TryGetProperty(field, out _), $"Frontend sample misses required field '{field}'.");
        foreach (var guest in document.RootElement.GetProperty("guests").EnumerateArray())
        {
            foreach (var field in FrontendRequiredGuestFields)
                Assert.True(guest.TryGetProperty(field, out _), $"Frontend sample guest misses required field '{field}'.");
        }
    }

    [Fact]
    public void MarketingConsentFields_Deserialized_BindFromCamelCaseNamesAndDefaultToNotGiven()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var perChannel = JsonSerializer.Deserialize<PublicCheckInSubmitRequest>(
            """{"guests":[],"marketingConsentEmail":true,"marketingConsentWhatsApp":false,"marketingEmail":"luigi@example.it"}""", options);
        var legacy = JsonSerializer.Deserialize<PublicCheckInSubmitRequest>("""{"guests":[],"marketingConsent":true}""", options);
        var none = JsonSerializer.Deserialize<PublicCheckInSubmitRequest>("""{"guests":[]}""", options);

        Assert.Equal(
            (false, true, false, "luigi@example.it"),
            (perChannel!.MarketingConsent, perChannel.MarketingConsentEmail, perChannel.MarketingConsentWhatsApp, perChannel.MarketingEmail));
        Assert.Equal(
            (true, false, false, (string?)null),
            (legacy!.MarketingConsent, legacy.MarketingConsentEmail, legacy.MarketingConsentWhatsApp, legacy.MarketingEmail));
        Assert.Equal(
            (false, false, false, (string?)null),
            (none!.MarketingConsent, none.MarketingConsentEmail, none.MarketingConsentWhatsApp, none.MarketingEmail));
    }

    /// <summary>
    /// The answers of the guest who booked to the soft opt-in notice bind from the names the form sends; a body without them (an older page)
    /// objects to nothing and types no address, so the guest stays on the soft opt-in the notice gave.
    /// </summary>
    [Fact]
    public void SoftOptInFields_Deserialized_BindFromCamelCaseNamesAndDefaultToNoObjection()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var objected = JsonSerializer.Deserialize<PublicCheckInSubmitRequest>(
            """{"guests":[],"marketingObjection":true,"softOptInEmail":"vera@example.it"}""", options);
        var none = JsonSerializer.Deserialize<PublicCheckInSubmitRequest>("""{"guests":[]}""", options);

        Assert.Equal((true, "vera@example.it"), (objected!.MarketingObjection, objected.SoftOptInEmail));
        Assert.Equal((false, (string?)null), (none!.MarketingObjection, none.SoftOptInEmail));
    }

    private static string[] RequiredJsonNames(Type type) =>
        type.GetProperties()
            .Where(property => property.GetCustomAttribute<RequiredAttribute>() is not null)
            .Select(property => JsonNamingPolicy.CamelCase.ConvertName(property.Name))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static void AssertValid(object instance)
    {
        var results = new List<ValidationResult>();
        var valid = Validator.TryValidateObject(instance, new ValidationContext(instance), results, validateAllProperties: true);
        Assert.True(valid, string.Join(", ", results.SelectMany(result => result.MemberNames)));
    }
}
