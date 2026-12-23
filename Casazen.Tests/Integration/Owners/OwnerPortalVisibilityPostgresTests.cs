using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class OwnerPortalVisibilityPostgresTests(OrgSettingsPanelsFactory factory) : IClassFixture<OrgSettingsPanelsFactory>
{
    private const string Manager = "PropertyOwner,PropertyManager";

    private const string Settings = "/api/orgs/me/owner-portal";

    private static readonly string[] BookingReads = ["/api/owner-portal/bookings"];

    private static readonly string[] StatementReads =
    [
        "/api/owner-portal/statements",
        "/api/owner-portal/invoices",
        "/api/owner-portal/withholding",
        "/api/owner-portal/monthly-statements/2026-10",
    ];

    [PostgresFact]
    public async Task Settings_StartVisibleAndAreSavedForOneOrg()
    {
        var agency = await AgencyAsync("settings");
        var other = await AgencyAsync("settings-other");

        var initial = await agency.Client.GetFromJsonAsync<JsonElement>(Settings);
        AssertSwitches("1111", initial);
        Assert.Equal("it", initial.GetProperty("defaultLanguage").GetString());
        Assert.Equal(JsonValueKind.Null, initial.GetProperty("updatedAt").ValueKind);

        var saved = await SaveAsync(agency.Client, bookings: false, language: "en");
        AssertSwitches("0111", saved);
        Assert.Equal("en", saved.GetProperty("defaultLanguage").GetString());
        Assert.Equal("Test O.", saved.GetProperty("updatedBy").GetProperty("displayName").GetString());
        AssertSwitches("1111", await other.Client.GetFromJsonAsync<JsonElement>(Settings));
    }

    [PostgresFact]
    public async Task Settings_MissingSwitchUnknownLanguageOrMemberWithoutPermission_AreRefused()
    {
        var agency = await AgencyAsync("refused");
        using var accountant = factory.CreateAuthenticatedClient(
            await OrgTeamHttp.AddMemberAsync(factory, agency.Property.OrgId, OrgRole.Accountant, ["short-rent"]));

        var missing = await agency.Client.PutAsJsonAsync(Settings, new { showBookings = false, defaultLanguage = "it" });
        var language = await agency.Client.PutAsJsonAsync(Settings, Body(language: "de"));

        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, language.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await accountant.PutAsJsonAsync(Settings, Body())).StatusCode);
        AssertSwitches("1111", await agency.Client.GetFromJsonAsync<JsonElement>(Settings));
    }

    [PostgresFact]
    public async Task HiddenBookings_AreClosedOnEveryRead_AndTheOwnStaysStayOpen()
    {
        var agency = await AgencyAsync("bookings");
        await factory.SeedStayAsync(agency.Property, new DateTime(2026, 10, 5, 0, 0, 0, DateTimeKind.Utc));
        using var owner = Owner(agency.OwnerUserId);
        foreach (var url in BookingReads)
            Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(url)).StatusCode);

        await SaveAsync(agency.Client, bookings: false);

        foreach (var url in BookingReads)
            Assert.Equal(HttpStatusCode.Forbidden, (await owner.GetAsync(url)).StatusCode);
        var properties = await owner.GetFromJsonAsync<JsonElement>("/api/owner-portal/properties");
        Assert.Contains(agency.Property.Id.ToString(), properties.GetRawText(), StringComparison.OrdinalIgnoreCase);
        foreach (var url in new[] { $"/api/owner-portal/calendar?propertyId={agency.Property.Id}&from=2026-10-01&to=2026-10-31", "/api/owner-portal/stays", "/api/owner-portal/statements" })
            Assert.True((await owner.GetAsync(url)).StatusCode == HttpStatusCode.OK, $"{url} {(await owner.GetAsync(url)).StatusCode}");
    }

    [PostgresFact]
    public async Task HiddenStatements_AreClosedOnEveryRead()
    {
        var agency = await AgencyAsync("statements");
        using var owner = Owner(agency.OwnerUserId);
        foreach (var url in StatementReads)
            Assert.True((await owner.GetAsync(url)).StatusCode == HttpStatusCode.OK, $"{url} {(await owner.GetAsync(url)).StatusCode}");

        await SaveAsync(agency.Client, statements: false);

        foreach (var url in StatementReads)
            Assert.True((await owner.GetAsync(url)).StatusCode == HttpStatusCode.Forbidden, $"{url} {(await owner.GetAsync(url)).StatusCode}");
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync("/api/owner-portal/bookings")).StatusCode);
    }

    [PostgresFact]
    public async Task HiddenStatements_LeaveNoExternalDocumentInTheList()
    {
        const string url = "/api/owner-portal/external-documents";
        var agency = await AgencyAsync("external");
        var externalNumber = await SeedExternalDocumentAsync(agency);
        using var owner = Owner(agency.OwnerUserId);
        Assert.Contains(externalNumber, await owner.GetStringAsync(url), StringComparison.Ordinal);

        await SaveAsync(agency.Client, statements: false);

        Assert.DoesNotContain(externalNumber, await owner.GetStringAsync(url), StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task HiddenDocumentsAndMessages_AreClosedForTheOwnerAndTheContact()
    {
        var agency = await AgencyAsync("documents");
        var contactUserId = await SeedContactAsync(agency);
        await SaveAsync(agency.Client, documents: false, messages: false);

        foreach (var userId in new[] { agency.OwnerUserId, contactUserId })
        {
            using var caller = Owner(userId);
            Assert.NotEqual(HttpStatusCode.Created, (await WriteAsync(caller, agency)).StatusCode);
            var documents = await caller.GetAsync("/api/owner-portal/documents");
            if (documents.StatusCode == HttpStatusCode.OK)
                Assert.DoesNotContain("\"id\"", await documents.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            else
                Assert.Equal(HttpStatusCode.Forbidden, documents.StatusCode);
        }

        await SaveAsync(agency.Client);
        using var allowed = Owner(agency.OwnerUserId);
        var written = await WriteAsync(allowed, agency);
        Assert.True(written.IsSuccessStatusCode, await written.Content.ReadAsStringAsync());
    }

    [PostgresFact]
    public async Task OwnerOfTwoAgencies_LosesOnlyWhatTheOneAgencyHides()
    {
        var hiding = await AgencyAsync("two-hiding");
        var open = await AgencyAsync("two-open", hiding.OwnerUserId);
        await factory.SeedStayAsync(hiding.Property, new DateTime(2026, 10, 5, 0, 0, 0, DateTimeKind.Utc));
        await factory.SeedStayAsync(open.Property, new DateTime(2026, 10, 5, 0, 0, 0, DateTimeKind.Utc));
        await SaveAsync(hiding.Client, bookings: false);
        using var owner = Owner(hiding.OwnerUserId);

        var bookings = (await owner.GetFromJsonAsync<JsonElement>("/api/owner-portal/bookings?from=2026-10-01&to=2026-10-31")).GetRawText();

        Assert.Contains(open.Property.Id.ToString(), bookings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(hiding.Property.Id.ToString(), bookings, StringComparison.OrdinalIgnoreCase);
    }

    private static Task<HttpResponseMessage> WriteAsync(HttpClient caller, Agency agency) =>
        caller.PostAsJsonAsync("/api/owner-portal/conversations", new
        {
            ownerId = agency.PropertyOwnerId,
            agencyId = agency.Property.OrgId,
            propertyId = agency.Property.Id,
            topic = "Property",
            subject = "Domanda TEST",
            body = "Messaggio di prova",
        });

    private HttpClient Owner(Guid ownerUserId)
    {
        var client = factory.CreateAuthenticatedClient($"auth0|portal-{ownerUserId:N}");
        client.DefaultRequestHeaders.Add("X-Test-Owner-Id", ownerUserId.ToString());
        return client;
    }

    private static async Task<JsonElement> SaveAsync(
        HttpClient client, bool bookings = true, bool statements = true, bool documents = true, bool messages = true, string language = "it")
    {
        var response = await client.PutAsJsonAsync(Settings, Body(bookings, statements, documents, messages, language));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await OrgSettingsPanelsFactory.JsonAsync(response);
    }

    private static object Body(bool bookings = true, bool statements = true, bool documents = true, bool messages = true, string language = "it") =>
        new { showBookings = bookings, showStatements = statements, showDocuments = documents, allowMessages = messages, defaultLanguage = language };

    private static void AssertSwitches(string expected, JsonElement settings) => Assert.Equal(
        expected,
        string.Concat(new[] { "showBookings", "showStatements", "showDocuments", "allowMessages" }.Select(name => settings.GetProperty(name).GetBoolean() ? '1' : '0')));

    private async Task<Agency> AgencyAsync(string name, Guid? ownerUserId = null)
    {
        var hostId = $"auth0|portal-{name}-{Guid.NewGuid():N}";
        var property = await factory.SeedPropertyAsync(hostId, paidTier: PlanTier.Agency);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = NewOwnerUser();
        if (ownerUserId is null)
            db.OwnerUsers.Add(user);
        var owner = new PropertyOwner { OrgId = property.OrgId, FirstName = "Registro", LastName = "Test", Email = $"{Guid.NewGuid():N}@example.com" };
        db.PropertyOwners.Add(owner);
        db.PropertyOwnerships.Add(new PropertyOwnership
        {
            OrgId = property.OrgId,
            PropertyId = property.Id,
            PropertyOwnerId = owner.Id,
            OwnerUserId = ownerUserId ?? user.Id,
            SharePercent = 100m,
            OwnershipStart = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        });
        await db.SaveChangesAsync();
        return new Agency(factory.CreateAuthenticatedClient(hostId, Manager), property, owner.Id, ownerUserId ?? user.Id);
    }

    private async Task<string> SeedExternalDocumentAsync(Agency agency)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var publishedAt = new DateTime(2026, 10, 2, 8, 0, 0, DateTimeKind.Utc);
        var version = new OwnerStatementVersion
        {
            OrgId = agency.Property.OrgId,
            PropertyOwnerId = agency.PropertyOwnerId,
            PeriodYear = 2026,
            PeriodMonth = 9,
            VersionNumber = 1,
            Status = OwnerStatementVersionStatus.Published,
            Currency = "EUR",
            CutoffAt = publishedAt,
            EntriesSha256 = new string('a', OwnerStatementVersion.HashLength),
            PublishedAt = publishedAt,
            CreatedAt = publishedAt,
        };
        db.OwnerStatementVersions.Add(version);
        var reference = new OwnerExternalDocumentReference
        {
            OrgId = agency.Property.OrgId,
            OwnerStatementVersionId = version.Id,
            PropertyOwnerId = agency.PropertyOwnerId,
            Provider = "fatture",
            ExternalId = $"ext-{Guid.NewGuid():N}",
            ExternalNumber = $"TEST-{Guid.NewGuid():N}",
            ExternalDate = new DateOnly(2026, 10, 1),
            CreatedAt = publishedAt,
        };
        db.OwnerExternalDocumentReferences.Add(reference);
        await db.SaveChangesAsync();
        return reference.ExternalNumber;
    }

    private async Task<Guid> SeedContactAsync(Agency agency)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = NewOwnerUser();
        db.OwnerUsers.Add(user);
        db.OwnerPortalContacts.Add(new OwnerPortalContact
        {
            OrgId = agency.Property.OrgId,
            PropertyOwnerId = agency.PropertyOwnerId,
            OwnerUserId = user.Id,
            FirstName = "Delegata",
            LastName = "Test",
            Email = user.Email,
            Permissions = OwnerPortalPermission.DocumentsRead | OwnerPortalPermission.InboxUse,
            Status = OwnerPortalContactStatus.Active,
        });
        await db.SaveChangesAsync();
        return user.Id;
    }

    private static OwnerUser NewOwnerUser() => new()
    {
        Auth0Sub = $"auth0|{Guid.NewGuid():N}",
        Email = $"{Guid.NewGuid():N}@example.com",
        FirstName = "Alice",
        LastName = "Test",
        CreatedAt = DateTime.UtcNow,
    };

    private sealed record Agency(HttpClient Client, Property Property, Guid PropertyOwnerId, Guid OwnerUserId);
}
