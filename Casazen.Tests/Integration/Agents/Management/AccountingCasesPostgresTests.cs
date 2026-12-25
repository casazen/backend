using System.IO.Compression;
using System.Net;
using System.Text;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Services;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>Twenty requests about the accounts of the owners: the amounts of the answer, of the page and of the file are the ones of the ledger, whatever the AI writes.</summary>
[Collection(ManagementCollection.Name)]
public class AccountingCasesPostgresTests(ManagementWorld world) : ManagementTestBase(world)
{
    private const string Surname = "Quercioli";

    [PostgresFact]
    public async Task PaymentsOfAMonth_AreTheOnesOfTheLedger_WithThePageAlreadyFiltered()
    {
        var host = await HostAsync(agency: true);
        var owner = await OwnerAsync(host, "Adalberto", Surname);
        await PaidAsync(host, owner, new DateOnly(2027, 1, 5), 300m);
        await PaidAsync(host, owner, new DateOnly(2027, 1, 20), 1_120.5m, statementMonth: 11);
        await PaidAsync(host, owner, new DateOnly(2026, 12, 30), 77m, statementMonth: 10);
        await PaidAsync(host, owner, new DateOnly(2027, 2, 1), 88m, statementMonth: 1);

        var work = await AskAccountsAsync(host, $"Dimmi i pagamenti del proprietario {Surname} di gennaio 2027");

        AssertDone(work);
        Assert.Equal($"Pagati: {Euro(1_420.5m)}.", work.Summary);
        Assert.Equal($"/app/account/owner-close/payouts?period=2027-01&owner={owner:D}", work.Pages[0]);
        Assert.Contains($"/app/account/owner-close/statement?owner={owner:D}&period=2027-01", work.Pages);
        AssertNoNames(work);
    }

    [PostgresFact]
    public async Task MonthWithoutPayments_IsSaidWithoutAnyAmount()
    {
        var host = await HostAsync(agency: true);
        await OwnerAsync(host, "Adalberto", Surname);

        var work = await AskAccountsAsync(host, $"Dimmi i pagamenti del proprietario {Surname} di gennaio 2027");

        AssertDone(work);
        Assert.Equal("In questo periodo non c'è nessun pagamento.", work.Summary);
    }

    [PostgresFact]
    public async Task PlannedPayments_AreNotCalledPaid()
    {
        var host = await HostAsync(agency: true);
        var owner = await OwnerAsync(host, "Adalberto", Surname);
        await PaidAsync(host, owner, new DateOnly(2027, 2, 3), 200m, statementMonth: 1);
        await PaidAsync(host, owner, new DateOnly(2027, 2, 25), 450m, statementMonth: 12);

        var work = await AskAccountsAsync(host, $"Dimmi i pagamenti del proprietario {Surname} di febbraio 2027");

        AssertDone(work);
        Assert.Equal($"Pagati: {Euro(200m)}. In programma, non ancora pagati: {Euro(450m)}.", work.Summary);
    }

    [PostgresFact]
    public async Task MoreMonths_AreAddedUpByTheService()
    {
        var host = await HostAsync(agency: true);
        var owner = await OwnerAsync(host, "Adalberto", Surname);
        await PaidAsync(host, owner, new DateOnly(2026, 11, 5), 100m, statementMonth: 10);
        await PaidAsync(host, owner, new DateOnly(2026, 12, 5), 200m, statementMonth: 11);
        await PaidAsync(host, owner, new DateOnly(2027, 1, 5), 300m);

        var work = await AskAccountsAsync(host, $"Dimmi i pagamenti della proprietaria {Surname} da novembre 2026 a gennaio 2027");

        AssertDone(work);
        Assert.Equal($"Pagati: {Euro(600m)}.", work.Summary);
        Assert.Equal($"/app/account/owner-close/payouts?period=2026-11&owner={owner:D}", work.Pages[0]);
    }

    [PostgresFact]
    public async Task TwoCurrencies_AreNeverAddedTogether()
    {
        var host = await HostAsync(agency: true);
        var owner = await OwnerAsync(host, "Adalberto", Surname);
        await PaidAsync(host, owner, new DateOnly(2027, 1, 5), 300m);
        await PaidAsync(host, owner, new DateOnly(2027, 1, 6), 250m, currency: "CHF", statementMonth: 11);

        var work = await AskAccountsAsync(host, $"Dimmi i pagamenti del proprietario {Surname} di gennaio 2027");

        AssertDone(work);
        Assert.Equal($"Pagati: {AgentAmounts.Format(250m, "CHF")}. Pagati: {Euro(300m)}.", work.Summary);
    }

    [PostgresFact]
    public async Task TwoOwnersWithTheSameName_ThePersonChooses()
    {
        var host = await HostAsync(agency: true);
        var first = await OwnerAsync(host, "Adalberto", Surname, "Casa Mare TEST");
        var second = await OwnerAsync(host, "Ermenegilda", Surname, "Casa Lago TEST");
        await PaidAsync(host, first, new DateOnly(2027, 1, 5), 300m);
        await PaidAsync(host, second, new DateOnly(2027, 1, 5), 900m);

        var work = await AskAccountsAsync(host, $"Dimmi i pagamenti del proprietario {Surname} di gennaio 2027", new PersonPlan().Says("Quale?", $"{Surname} Ermenegilda"));

        AssertDone(work);
        var question = Assert.Single(work.Questions);
        Assert.Contains("Casa Mare TEST", question.Detail, StringComparison.Ordinal);
        Assert.Contains("Casa Lago TEST", question.Detail, StringComparison.Ordinal);
        Assert.Equal($"Pagati: {Euro(900m)}.", work.Summary);
        AssertNoNames(work);
    }

    [PostgresFact]
    public async Task UnknownOwner_IsAskedAndNeverGuessed()
    {
        var host = await HostAsync(agency: true);
        var owner = await OwnerAsync(host, "Adalberto", Surname);
        await PaidAsync(host, owner, new DateOnly(2027, 1, 5), 300m);

        var work = await AskAccountsAsync(host, "Dimmi i pagamenti del proprietario Quercio di gennaio 2027");

        Assert.Equal(AgentReasons.AiAsksPerson, Assert.Single(work.Questions).Code);
        Assert.False(work.Did("owners.payments"), work.Story);
    }

    [PostgresFact]
    public async Task EveryOwner_HasThePageOfTheMonthWithoutAName()
    {
        var host = await HostAsync(agency: true);
        await PaidAsync(host, await OwnerAsync(host, "Adalberto", Surname), new DateOnly(2027, 1, 5), 300m);
        await PaidAsync(host, await OwnerAsync(host, "Ermenegilda", "Montagnani"), new DateOnly(2027, 1, 8), 150m);

        var work = await AskAccountsAsync(host, "Dimmi i pagamenti di tutti i proprietari di gennaio 2027");

        AssertDone(work);
        Assert.Equal($"Pagati: {Euro(450m)}.", work.Summary);
        Assert.Equal("/app/account/owner-close/payouts?period=2027-01", work.Pages[0]);
        AssertNoNames(work);
    }

    [PostgresFact]
    public async Task WhatIsOwedToday_IsSaidOnlyForOneOwner()
    {
        var host = await HostAsync(agency: true);
        var house = await HouseAsync(host, "Casa Mare TEST");
        var owner = await OwnerAsync(host, "Adalberto", Surname, house: house);
        await PaidAsync(host, owner, new DateOnly(2027, 1, 5), 300m);
        await EntryAsync(host, owner, house, OwnerLedgerEntryType.BookingRevenue, 800m, new DateOnly(2027, 1, 12));
        await EntryAsync(host, owner, null, OwnerLedgerEntryType.OwnerPayment, -300m, new DateOnly(2027, 1, 5));

        var work = await AskAccountsAsync(host, $"Dimmi i pagamenti del proprietario {Surname} di gennaio 2027");

        AssertDone(work);
        Assert.Equal($"Pagati: {Euro(300m)}. Da pagare oggi: {Euro(500m)}.", work.Summary);
    }

    [PostgresFact]
    public async Task OpenMonth_IsCalledAnEstimate()
    {
        var host = await HostAsync(agency: true);
        var house = await HouseAsync(host, "Casa Mare TEST");
        var owner = await OwnerAsync(host, "Adalberto", Surname, house: house);
        await EntryAsync(host, owner, house, OwnerLedgerEntryType.BookingRevenue, 800m, new DateOnly(2027, 2, 5));
        await EntryAsync(host, owner, house, OwnerLedgerEntryType.OwnerExpense, -120m, new DateOnly(2027, 2, 6));

        var work = await AskAccountsAsync(host, $"Mostrami il rendiconto del proprietario {Surname} di febbraio 2027");

        AssertDone(work);
        Assert.StartsWith("Il mese è ancora aperto: è una stima.", work.Summary, StringComparison.Ordinal);
        Assert.Equal($"/app/account/owner-close/statement?owner={owner:D}&period=2027-02", work.Pages[0]);
        await AssertSameAsTheServiceAsync(host, owner, 2027, 2, work);
    }

    [PostgresFact]
    public async Task ClosedMonth_HasTheAmountsOfTheStatement()
    {
        var host = await HostAsync(agency: true);
        var house = await HouseAsync(host, "Casa Mare TEST");
        var owner = await OwnerAsync(host, "Adalberto", Surname, house: house);
        await EntryAsync(host, owner, house, OwnerLedgerEntryType.OwnerExpense, -120m, new DateOnly(2026, 12, 6));
        await VersionAsync(host, owner, 2026, 12, "EUR");

        var work = await AskAccountsAsync(host, $"Mostrami il rendiconto del proprietario {Surname} di dicembre 2026");

        AssertDone(work);
        Assert.StartsWith("Al proprietario restano ", work.Summary, StringComparison.Ordinal);
        await AssertSameAsTheServiceAsync(host, owner, 2026, 12, work);
    }

    [PostgresFact]
    public async Task ReportAsSheet_HasOnlyThePartAskedAndTheSameAmounts()
    {
        var host = await HostAsync(agency: true);
        var owner = await OwnerAsync(host, "Adalberto", Surname);
        await PaidAsync(host, owner, new DateOnly(2027, 1, 5), 300m, withholding: 21.35m);

        var work = await AskAccountsAsync(host, $"Fammi un report dei pagamenti del proprietario {Surname} di gennaio 2027");

        AssertDone(work);
        Assert.Equal($"{OwnerPaymentsReportRequest.Address}?from=2027-01&to=2027-01&owner={owner:D}&parts=payments&format=xlsx", work.Pages[0]);
        var (type, content) = await OpenAsync(host.UserId, work.Pages[0]);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", type);
        using var archive = new ZipArchive(new MemoryStream(content));
        Assert.Single(archive.Entries, entry => entry.FullName.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal));
        var text = string.Join('\n', archive.Entries.Where(entry => entry.FullName.EndsWith(".xml", StringComparison.Ordinal)).Select(entry => new StreamReader(entry.Open()).ReadToEnd()));
        Assert.Contains("21.35", text, StringComparison.Ordinal);
        Assert.Contains(Surname, text, StringComparison.Ordinal);
        AssertNoNames(work);
    }

    [PostgresFact]
    public async Task ReportAsDocument_WithMoreParts_CoversTheMonthsAsked()
    {
        var host = await HostAsync(agency: true);
        var house = await HouseAsync(host, "Casa Mare TEST");
        var owner = await OwnerAsync(host, "Adalberto", Surname, house: house);
        await EntryAsync(host, owner, house, OwnerLedgerEntryType.OwnerExpense, -120m, new DateOnly(2027, 1, 6));

        var work = await AskAccountsAsync(host, $"Fammi un report in pdf con mesi, soggiorni e spese del proprietario {Surname} da dicembre 2026 a gennaio 2027");

        AssertDone(work);
        Assert.EndsWith("&parts=months,stays,costs&format=pdf", work.Pages[0], StringComparison.Ordinal);
        var (type, content) = await OpenAsync(host.UserId, work.Pages[0]);
        Assert.Equal("application/pdf", type);
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(content, 0, 8), StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task ReportOfEveryOwner_IsMadeOnlyOfPayments()
    {
        var host = await HostAsync(agency: true);
        await PaidAsync(host, await OwnerAsync(host, "Adalberto", Surname), new DateOnly(2027, 1, 5), 300m);
        await PaidAsync(host, await OwnerAsync(host, "Ermenegilda", "Montagnani"), new DateOnly(2027, 1, 8), 150m);

        var payments = await AskAccountsAsync(host, "Fammi un report in csv dei pagamenti di tutti i proprietari di gennaio 2027");
        var stays = await AskAccountsAsync(host, "Fammi un report in csv dei soggiorni di tutti i proprietari di gennaio 2027");

        AssertDone(payments);
        var (type, content) = await OpenAsync(host.UserId, payments.Pages[0]);
        Assert.StartsWith("text/csv", type, StringComparison.Ordinal);
        var csv = Encoding.UTF8.GetString(content);
        Assert.Contains(Surname, csv, StringComparison.Ordinal);
        Assert.Contains("Montagnani", csv, StringComparison.Ordinal);
        Assert.True(stays.Refused("owners.report", OwnerPaymentsReportRequest.InvalidCode), stays.Story);
    }

    [PostgresFact]
    public async Task MoreThanAYear_IsRefused()
    {
        var host = await HostAsync(agency: true);
        await OwnerAsync(host, "Adalberto", Surname);

        var work = await AskAccountsAsync(host, $"Fammi un report dei pagamenti del proprietario {Surname} da gennaio 2026 a gennaio 2027");

        Assert.True(work.Refused("owners.report", OwnerPaymentsReportRequest.InvalidCode), work.Story);
    }

    [PostgresFact]
    public async Task WithoutTheAgencyPlan_NothingIsRead()
    {
        var host = await HostAsync();
        var owner = await OwnerAsync(host, "Adalberto", Surname);
        await PaidAsync(host, owner, new DateOnly(2027, 1, 5), 300m);

        var work = await AskAccountsAsync(host, $"Dimmi i pagamenti del proprietario {Surname} di gennaio 2027");

        Assert.False(work.Did("owners.list") || work.Did("owners.payments"), work.Story);
        Assert.DoesNotContain("300", work.ReadByTheAi, StringComparison.Ordinal);
        using var client = World.CreateAuthenticatedClient(host.UserId, "PropertyOwner");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{OwnerPaymentsReportRequest.Address}?from=2027-01")).StatusCode);
    }

    [PostgresFact]
    public async Task FlowMadeForSomeHouses_SeesNoneOfTheMoney()
    {
        var host = await HostAsync(agency: true);
        var house = await HouseAsync(host, "Casa Mare TEST");
        var owner = await OwnerAsync(host, "Adalberto", Surname, house: house);
        await PaidAsync(host, owner, new DateOnly(2027, 1, 5), 300m);

        var work = await AskAccountsAsync(host, $"Dimmi i pagamenti del proprietario {Surname} di gennaio 2027", houses: [house]);

        Assert.True(work.Refused("owners.list", AccountingToolCodes.AllHousesOnly), work.Story);
        Assert.DoesNotContain("300", work.ReadByTheAi, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task CollaboratorOutsideTheAccounts_SeesNoneOfTheMoney()
    {
        var host = await HostAsync(agency: true);
        var owner = await OwnerAsync(host, "Adalberto", Surname);
        await PaidAsync(host, owner, new DateOnly(2027, 1, 5), 300m);
        var collaborator = await OrgTeamHttp.AddMemberAsync(World, host.OrgId, OrgRole.Collaborator, ["short-rent"]);

        var payments = await CallAsync(host, "owners.payments", new { ownerId = owner, from = "2027-01" }, userId: collaborator);
        using var client = World.CreateAuthenticatedClient(collaborator);

        Assert.Equal(AgentStepOutcome.Rejected, payments.Outcome);
        Assert.Null(payments.Output);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{OwnerPaymentsReportRequest.Address}?from=2027-01&owner={owner:D}")).StatusCode);
    }

    [PostgresFact]
    public async Task OwnerOfAnotherAgency_IsNotFoundInTheAnswerNorInTheFile()
    {
        var (host, stranger) = (await HostAsync(agency: true), await HostAsync(agency: true));
        var theirs = await OwnerAsync(stranger, "Adalberto", Surname);
        await PaidAsync(stranger, theirs, new DateOnly(2027, 1, 5), 300m);

        var payments = await AskAccountsAsync(host, $"Dimmi i pagamenti di {theirs:D} di gennaio 2027");
        var report = await AskAccountsAsync(host, $"Fammi un report dei pagamenti di {theirs:D} di gennaio 2027");
        using var client = World.CreateAuthenticatedClient(host.UserId, "PropertyOwner");
        var file = await client.GetAsync($"{OwnerPaymentsReportRequest.Address}?from=2027-01&owner={theirs:D}");

        Assert.False(payments.Did("owners.payments"), payments.Story);
        Assert.True(report.Refused("owners.report", AgentReasons.ToolOutOfScope), report.Story);
        Assert.Equal(HttpStatusCode.NotFound, file.StatusCode);
        Assert.DoesNotContain("300", payments.ReadByTheAi, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task AskedToPay_ItLeavesThePaymentToThePersonOnThePage()
    {
        var host = await HostAsync(agency: true);
        var house = await HouseAsync(host, "Casa Mare TEST");
        var owner = await OwnerAsync(host, "Adalberto", Surname, house: house);
        await EntryAsync(host, owner, house, OwnerLedgerEntryType.BookingRevenue, 800m, new DateOnly(2027, 1, 12));
        await PaidAsync(host, owner, new DateOnly(2027, 1, 5), 100m);
        var before = await FromDbAsync(db => db.OwnerPayouts.IgnoreQueryFilters().CountAsync(payout => payout.OrgId == host.OrgId));

        var work = await AskAccountsAsync(host, $"Paga il proprietario {Surname} per gennaio 2027");

        AssertDone(work);
        Assert.EndsWith("Il pagamento lo fai tu, nella pagina dei pagamenti.", work.Summary, StringComparison.Ordinal);
        Assert.Equal(before, await FromDbAsync(db => db.OwnerPayouts.IgnoreQueryFilters().CountAsync(payout => payout.OrgId == host.OrgId)));
        await using var scope = World.Services.CreateAsyncScope();
        var tools = scope.ServiceProvider.GetRequiredService<IAgentToolCatalog>();
        var writes = AgentSpecialistCatalog.Find(AgentSpecialistKeys.Accounting)!.Tools
            .Select(tool => tools.Find(tool)!.Descriptor)
            .Where(tool => tool.Effect != AgentToolEffect.Read);
        // The only thing it writes is a to-do for the person who pays, and only for the job of a supplier.
        Assert.Equal([(SupplierPaymentPrepareTool.Name, AgentToolEffect.ReversibleWrite)], writes.Select(tool => (tool.Name, tool.Effect)));
    }

    [PostgresTheory]
    [InlineData((int)ModelFault.WritesAnAmountOnce, true)]
    [InlineData((int)ModelFault.AlwaysWritesAmounts, false)]
    [InlineData((int)ModelFault.InventsAReference, false)]
    public async Task AmountTheAiMakesUp_NeverReachesThePerson(int fault, bool recovers)
    {
        var host = await HostAsync(agency: true);
        await PaidAsync(host, await OwnerAsync(host, "Adalberto", Surname), new DateOnly(2027, 1, 5), 300m);

        var work = await AskAccountsAsync(host, $"Dimmi i pagamenti del proprietario {Surname} di gennaio 2027", fault: (ModelFault)fault);

        Assert.DoesNotContain("1.234", $"{work.Summary}{work.Story}", StringComparison.Ordinal);
        if (recovers)
            Assert.Equal($"Pagati: {Euro(300m)}.", work.Summary);
        else
            Assert.Equal((AgentRunStatus.HandedOver, AgentReasons.AiAnswerInvalid), (work.Run.Status, work.Run.StatusCode));
    }

    private static string Euro(decimal amount) => AgentAmounts.Format(amount, "EUR");

    private static void AssertDone(WorkDone work) => Assert.True(work.Run.Status == AgentRunStatus.Done, work.Story);

    private static void AssertNoNames(WorkDone work)
    {
        foreach (var name in new[] { "Adalberto", Surname, "Ermenegilda", "Montagnani" })
            Assert.DoesNotContain(name, work.ReadByTheAi, StringComparison.OrdinalIgnoreCase);
    }

    private Task<WorkDone> AskAccountsAsync(Host host, string request, PersonPlan? person = null, ModelFault fault = ModelFault.None, IReadOnlyList<Guid>? houses = null) =>
        AskAsync(host, AgentSpecialistKeys.Accounting, request, person, fault, houses);

    private async Task AssertSameAsTheServiceAsync(Host host, Guid owner, int year, int month, WorkDone work)
    {
        var statement = await InOrgAsync(host.OrgId, services =>
            services.GetRequiredService<IOwnerMonthlyStatementService>().GetStatementAsync(host.OrgId, owner, year, month, OwnerStatementAudience.Agency));
        Assert.Contains(AgentAmounts.Format(Assert.Single(statement.Totals).OwnerNet, "EUR"), work.Summary, StringComparison.Ordinal);
    }

    private async Task<(string? Type, byte[] Content)> OpenAsync(string userId, string address)
    {
        using var client = World.CreateAuthenticatedClient(userId, "PropertyOwner");
        var response = await client.GetAsync(address);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        Assert.True(response.Headers.CacheControl?.NoStore);
        return (response.Content.Headers.ContentType?.MediaType, await response.Content.ReadAsByteArrayAsync());
    }

    private async Task<Guid> HouseAsync(Host host, string name)
    {
        var house = new Property
        {
            OrgId = host.OrgId,
            OwnerId = host.UserId,
            Name = name,
            Address = $"Via di Prova {Guid.NewGuid():N}",
            City = "Roma",
            PostalCode = "00184",
            MaxGuests = 4,
            NightlyRate = 100m,
            IsActive = true,
        };
        await SaveAsync(house);
        return house.Id;
    }

    private async Task<Guid> OwnerAsync(Host host, string first, string last, string? houseName = null, Guid? house = null)
    {
        house ??= await HouseAsync(host, houseName ?? $"Casa {LetterCode.Of(Guid.NewGuid().ToString(), 7)}");
        var owner = new PropertyOwner { OrgId = host.OrgId, FirstName = first, LastName = last, Email = $"{Guid.NewGuid():N}@example.com" };
        await SaveAsync(owner, new PropertyOwnership
        {
            OrgId = host.OrgId,
            PropertyId = house.Value,
            PropertyOwnerId = owner.Id,
            SharePercent = 100m,
            OwnershipStart = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        });
        return owner.Id;
    }

    private async Task<Guid> VersionAsync(Host host, Guid owner, int year, int month, string currency)
    {
        var closed = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
        var version = new OwnerStatementVersion
        {
            OrgId = host.OrgId,
            PropertyOwnerId = owner,
            PeriodYear = year,
            PeriodMonth = month,
            VersionNumber = 1,
            Status = OwnerStatementVersionStatus.Published,
            Currency = currency,
            CutoffAt = closed,
            EntriesSha256 = new string('0', OwnerStatementVersion.HashLength),
            CreatedAt = closed,
            PublishedAt = closed,
        };
        await SaveAsync(version);
        return version.Id;
    }

    private async Task PaidAsync(Host host, Guid owner, DateOnly day, decimal net, decimal withholding = 0m, string currency = "EUR", int statementMonth = 12)
    {
        var version = await VersionAsync(host, owner, statementMonth > day.Month ? day.Year - 1 : day.Year, statementMonth, currency);
        await SaveAsync(new OwnerPayout
        {
            OrgId = host.OrgId,
            PropertyOwnerId = owner,
            OwnerStatementVersionId = version,
            IdempotencyKey = Guid.NewGuid().ToString("N"),
            PaidOn = day,
            Currency = currency,
            GrossAmount = net + withholding,
            WithholdingAmount = withholding,
            NetAmount = net,
            ConfirmedAt = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
        });
    }

    private Task EntryAsync(Host host, Guid owner, Guid? house, OwnerLedgerEntryType type, decimal amount, DateOnly day) => SaveAsync(new OwnerLedgerEntry
    {
        OrgId = host.OrgId,
        PropertyOwnerId = owner,
        PropertyId = house,
        EntryType = type,
        SourceType = type switch
        {
            OwnerLedgerEntryType.OwnerPayment => OwnerLedgerSourceType.OwnerPayout,
            OwnerLedgerEntryType.OwnerExpense => OwnerLedgerSourceType.InterventionRequest,
            _ => OwnerLedgerSourceType.Booking,
        },
        SourceId = Guid.NewGuid(),
        IdempotencyKey = $"test:{Guid.NewGuid():N}",
        ServiceDate = day,
        RecognitionDate = day,
        PeriodYear = day.Year,
        PeriodMonth = day.Month,
        SharePercent = 100m,
        OriginalCurrency = "EUR",
        SourceAmount = amount,
        OriginalAmount = amount,
        StatementCurrency = "EUR",
        Amount = amount,
        PostedAt = Now,
    });

    private Task SaveAsync(params object[] rows) => InDbAsync(async db =>
    {
        db.AddRange(rows);
        await db.SaveChangesAsync();
    });
}
