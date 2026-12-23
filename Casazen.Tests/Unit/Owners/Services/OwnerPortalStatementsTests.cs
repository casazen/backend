using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Documents;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Services;
using Casazen.Web.DTOs.OwnerPortal;
using Casazen.Web.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class OwnerPortalStatementsTests
{
    [Fact]
    public async Task PublishedVersionListsOnlyItsConfirmedNumberedSlipsAndProtectsTheOwnerCopy()
    {
        var world = await World.CreateAsync(settlement: true);
        var version = world.SecondVersion;
        var payout = new OwnerPayout
        {
            OrgId = version.OrgId,
            PropertyOwnerId = version.PropertyOwnerId,
            OwnerStatementVersionId = version.Id,
            Currency = "CHF",
            GrossAmount = 90m,
            NetAmount = 90m,
            SlipNumber = 31,
            PaidOn = new DateOnly(2026, 11, 12),
            IdempotencyKey = "confirmed-slip",
        };
        world.Db.OwnerPayouts.Add(payout);
        await world.Db.SaveChangesAsync();

        var summaries = await world.Portal.GetOwnerStatementsAsync(world.OwnerUserA);
        var slip = Assert.Single(summaries.Single(v => v.StatementId == version.Id).PayoutSlips);
        Assert.Equal((payout.Id, 31, 90m), (slip.PayoutId, slip.Number, slip.NetAmount));
        Assert.Empty((await world.Portal.GetOwnerStatementsAsync(world.OwnerUserB)).SelectMany(v => v.PayoutSlips));
        await Assert.ThrowsAsync<NotFoundException>(() => world.Portal.OpenPayoutSlipAsync(world.OwnerUserB, version.Id, payout.Id, "it"));
        await Assert.ThrowsAsync<NotFoundException>(() => world.Portal.OpenPayoutSlipAsync(world.OwnerUserA, world.DraftVersionId, payout.Id, "it"));
        await Assert.ThrowsAsync<NotFoundException>(() => world.Portal.OpenPayoutSlipAsync(world.OwnerUserA, world.FirstVersionId, payout.Id, "it"));

        await Assert.ThrowsAsync<DomainForbiddenException>(() => world.Portal.OpenPayoutSlipAsync(world.ContactWithoutAccounting, version.Id, payout.Id, "it"));

        var file = await world.Portal.OpenPayoutSlipAsync(world.ContactWithAccounting, version.Id, payout.Id, "it");
        await using var stream = file.Content;
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        var text = Documents.PdfTestReader.Text(buffer.ToArray());
        Assert.Contains("Distinta di pagamento n. 31", text);
        Assert.Contains("Addebiti al proprietario", text);
        Assert.DoesNotContain("Riservato", text);
        Assert.Contains("CHF100,00", text);
        Assert.Contains("CHF90,00", text);

        var invoice = await world.Portal.OpenOwnerInvoicePdfAsync(world.OwnerUserA, world.InvoiceId);
        await using var invoiceStream = invoice.Content;
        using var invoiceBuffer = new MemoryStream();
        await invoiceStream.CopyToAsync(invoiceBuffer);
        Assert.Contains("TOTALE DA PAGARE", Documents.PdfTestReader.Text(invoiceBuffer.ToArray()));

        payout.Status = OwnerPayoutStatus.Reversed;
        await world.Db.SaveChangesAsync();
        Assert.Empty((await world.Portal.GetOwnerStatementsAsync(world.OwnerUserA)).SelectMany(v => v.PayoutSlips));
        await Assert.ThrowsAsync<NotFoundException>(() => world.Portal.OpenPayoutSlipAsync(world.OwnerUserA, version.Id, payout.Id, "it"));
    }

    [Fact]
    public async Task OwnerPortal_StatementsOnlyOfTheClaimOwner_Test()
    {
        var world = await World.CreateAsync();

        var mine = await world.Portal.GetOwnerStatementsAsync(world.OwnerUserA);
        Assert.Equal([world.SecondVersionId, world.FirstVersionId], mine.Select(s => s.StatementId));
        var latest = mine[0];
        Assert.Equal((2026, 10, 2, "CHF", false, (Guid?)null), (latest.Year, latest.Month, latest.Version, latest.Currency, latest.Superseded, latest.SupersededByStatementId));
        Assert.Equal("TEST Agenzia", latest.AgencyName);
        var first = mine[1];
        Assert.Equal((true, (Guid?)world.SecondVersionId), (first.Superseded, first.SupersededByStatementId));

        foreach (var id in new[] { world.OtherOwnerVersionId, world.DraftVersionId, Guid.NewGuid() })
        {
            var detail = await Assert.ThrowsAsync<NotFoundException>(() => world.Portal.GetOwnerStatementAsync(world.OwnerUserA, id));
            var pdf = await Assert.ThrowsAsync<NotFoundException>(() => world.Portal.OpenOwnerStatementPdfAsync(world.OwnerUserA, id));
            Assert.Equal((OwnerAccountingErrors.VersionNotFound, OwnerAccountingErrors.VersionNotFound), (detail.Code, pdf.Code));
        }

        Assert.Empty(await world.Portal.GetOwnerStatementsAsync(Guid.NewGuid()));
        Assert.Empty(await world.Portal.GetOwnerInvoicesAsync(Guid.NewGuid()));

        Assert.Equal([world.OtherOwnerVersionId], (await world.Portal.GetOwnerStatementsAsync(world.OwnerUserB)).Select(s => s.StatementId));
        await Assert.ThrowsAsync<NotFoundException>(() => world.Portal.GetOwnerStatementAsync(world.OwnerUserB, world.SecondVersionId));

        var answer = JsonSerializer.Serialize(OwnerPortalStatementDetailDto.From(await world.Portal.GetOwnerStatementAsync(world.OwnerUserA, world.SecondVersionId)))
            + JsonSerializer.Serialize(mine.Select(OwnerPortalStatementDto.From));
        Assert.DoesNotContain("Ospite", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("Riservato", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("ospite.riservato@example.com", answer, StringComparison.Ordinal);

        var invoices = await world.Portal.GetOwnerInvoicesAsync(world.OwnerUserA);
        var invoice = Assert.Single(invoices);
        Assert.Equal((world.InvoiceId, "PM2026/1", new DateOnly(2026, 11, 12), 250m, "CHF", FiscalDocumentKind.Invoice), (invoice.InvoiceId, invoice.Number, invoice.IssueDate, invoice.Total, invoice.Currency, invoice.Kind));
        Assert.Equal(world.SecondVersionId, invoice.StatementId);
        Assert.Equal(world.OtherInvoiceId, Assert.Single(await world.Portal.GetOwnerInvoicesAsync(world.OwnerUserB)).InvoiceId);
        await Assert.ThrowsAsync<NotFoundException>(() => world.Portal.OpenOwnerInvoicePdfAsync(world.OwnerUserA, world.OtherInvoiceId));
        await Assert.ThrowsAsync<NotFoundException>(() => world.Portal.OpenOwnerInvoicePdfAsync(world.OwnerUserA, world.DraftInvoiceId));
        await Assert.ThrowsAsync<NotFoundException>(() => world.Portal.OpenOwnerInvoicePdfAsync(world.OwnerUserA, world.GuestDocumentId));
        var file = await world.Portal.OpenOwnerInvoicePdfAsync(world.OwnerUserA, world.InvoiceId);
        await using var invoiceStream = file.Content;
        using var copy = new MemoryStream();
        await invoiceStream.CopyToAsync(copy);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(copy.ToArray(), 0, 4));
        Assert.Equal("application/pdf", file.ContentType);
    }

    [Fact]
    public async Task StatementListNamesTheHomesOfItsLinesUpToItsCutoff()
    {
        var world = await World.CreateAsync();
        var home = await world.Db.Properties.SingleAsync(p => p.Name == "TEST Casa");
        var other = await world.Db.Properties.SingleAsync(p => p.Name == "TEST Villa");
        home.ShortCode = "TCA";
        var line = await world.Db.OwnerLedgerEntries.AsNoTracking().FirstAsync(e => e.PropertyId == home.Id);
        line.Id = Guid.NewGuid();
        line.IdempotencyKey = "test:after-cutoff";
        line.PropertyId = other.Id;
        line.PostedAt = world.SecondVersion.CutoffAt.AddMinutes(1);
        world.Db.OwnerLedgerEntries.Add(line);
        await world.Db.SaveChangesAsync();
        world.Db.ChangeTracker.Clear();

        var mine = await world.Portal.GetOwnerStatementsAsync(world.OwnerUserA);

        Assert.All(mine, statement => Assert.Equal([new OwnerPortalStatementProperty(home.Id, "TEST Casa", "TCA")], statement.Properties));
        Assert.Equal("TCA", Assert.Single(OwnerPortalStatementDto.From(mine[0]).Properties).ShortCode);
        Assert.Empty(Assert.Single(await world.Portal.GetOwnerStatementsAsync(world.OwnerUserB)).Properties);
    }

    [Fact]
    public async Task OwnerPortal_ContactWithoutAccountingRead403_Test()
    {
        var world = await World.CreateAsync();

        foreach (var ask in new Func<Task>[]
                 {
                     () => world.Portal.GetOwnerStatementsAsync(world.ContactWithoutAccounting),
                     () => world.Portal.GetOwnerStatementAsync(world.ContactWithoutAccounting, world.SecondVersionId),
                     () => world.Portal.OpenOwnerStatementPdfAsync(world.ContactWithoutAccounting, world.SecondVersionId),
                     () => world.Portal.GetOwnerInvoicesAsync(world.ContactWithoutAccounting),
                     () => world.Portal.OpenOwnerInvoicePdfAsync(world.ContactWithoutAccounting, world.InvoiceId),
                 })
        {
            var refusal = await Assert.ThrowsAsync<DomainForbiddenException>(ask);
            Assert.Equal(OwnerPortalErrors.PermissionMissing, refusal.Code);
        }

        Assert.Equal([world.SecondVersionId, world.FirstVersionId], (await world.Portal.GetOwnerStatementsAsync(world.ContactWithAccounting)).Select(s => s.StatementId));
        Assert.Equal(world.SecondVersionId, (await world.Portal.GetOwnerStatementAsync(world.ContactWithAccounting, world.SecondVersionId)).Statement.StatementId);
        Assert.Equal(world.InvoiceId, Assert.Single(await world.Portal.GetOwnerInvoicesAsync(world.ContactWithAccounting)).InvoiceId);

        await Assert.ThrowsAsync<NotFoundException>(() => world.Portal.GetOwnerStatementAsync(world.ContactWithAccounting, world.OtherOwnerVersionId));
        Assert.Empty(await world.Portal.GetOwnerStatementsAsync(world.RevokedContact));
        Assert.Empty(await world.Portal.GetOwnerInvoicesAsync(world.RevokedContact));
    }

    [Fact]
    public async Task OwnerPortal_FlagOffStaysEmpty_Test()
    {
        var world = await World.CreateAsync(agencyTier: false);

        Assert.Empty(await world.Portal.GetOwnerStatementsAsync(world.OwnerUserA));
        Assert.Empty(await world.Portal.GetOwnerInvoicesAsync(world.OwnerUserA));

        Assert.Empty(await world.Portal.GetOwnerStatementsAsync(world.ContactWithoutAccounting));
        Assert.Empty(await world.Portal.GetOwnerInvoicesAsync(world.ContactWithoutAccounting));
        await Assert.ThrowsAsync<NotFoundException>(() => world.Portal.GetOwnerStatementAsync(world.OwnerUserA, world.SecondVersionId));
        await Assert.ThrowsAsync<NotFoundException>(() => world.Portal.OpenOwnerStatementPdfAsync(world.OwnerUserA, world.SecondVersionId));
        await Assert.ThrowsAsync<NotFoundException>(() => world.Portal.OpenOwnerInvoicePdfAsync(world.OwnerUserA, world.InvoiceId));
    }

    [Fact]
    public async Task OwnerPortal_TotalsLinesAndPdfAreThoseOfTheVersion_Test()
    {
        var world = await World.CreateAsync();
        var summary = (await world.Portal.GetOwnerStatementsAsync(world.OwnerUserA)).Single(s => s.StatementId == world.SecondVersionId);

        Assert.Equal(OwnerStatementTotals.Of(world.SecondVersion), summary.Totals);
        Assert.Equal((100m, 0m, 0m, -10m, 0m, 0m, 90m, 0m, 0m, 90m), (summary.Totals.Gross, summary.Totals.ChannelFees, summary.Totals.Withholding, summary.Totals.Commission, summary.Totals.Recharges, summary.Totals.Corrections, summary.Totals.Period, summary.Totals.Payments, summary.Totals.OpeningBalance, summary.Totals.ClosingBalance));
        var dto = OwnerPortalStatementDto.From(summary);
        Assert.Equal((100m, -10m, 90m, 90m), (dto.Totals.Gross, dto.Totals.Commission, dto.Totals.Net, dto.Totals.ClosingBalance));
        Assert.True(summary.HasPdf);
        Assert.False((await world.Portal.GetOwnerStatementsAsync(world.OwnerUserA)).Single(s => s.StatementId == world.FirstVersionId).HasPdf);

        var detail = OwnerPortalStatementDetailDto.From(await world.Portal.GetOwnerStatementAsync(world.OwnerUserA, world.SecondVersionId));
        Assert.Equal(["stays", "channelFees", "withholding", "commission", "recharges", "corrections", "payments"], detail.Sections.Select(s => s.Section));
        var stays = detail.Sections.Single(s => s.Section == "stays");
        var line = Assert.Single(stays.Lines);
        Assert.Equal(("TEST Casa", "BookingCom", 100m), (line.Property, line.Channel, line.Amount));
        Assert.Equal(100m, stays.Total);
        Assert.Equal(-10m, detail.Sections.Single(s => s.Section == "commission").Total);

        var stored = await world.Db.OwnerDocumentVersions.AsNoTracking().SingleAsync(v => v.OwnerDocumentId == world.SecondVersionId);
        var bytes = await ReadAsync(world.Storage, stored.StorageKey);
        var download = await world.Portal.OpenOwnerStatementPdfAsync(world.OwnerUserA, world.SecondVersionId);
        await using (download.Content)
        {
            using var copy = new MemoryStream();
            await download.Content.CopyToAsync(copy);
            Assert.Equal(bytes, copy.ToArray());
            Assert.Equal("application/pdf", download.ContentType);
        }

        Assert.Equal(world.SecondVersionId, (await world.Db.OwnerDocumentDownloads.AsNoTracking().SingleAsync()).OwnerDocumentId);

        var missing = await Assert.ThrowsAsync<NotFoundException>(() => world.Portal.OpenOwnerStatementPdfAsync(world.OwnerUserA, world.FirstVersionId));
        Assert.Equal(OwnerStatementFileErrors.PdfNotAvailable, missing.Code);
    }

    [Fact]
    public async Task OwnerPortal_StatementIsSupersededOnlyOnceItsReplacementIsPublished_Test()
    {
        var world = await World.CreateAsync();

        await world.SupersedeAsync(world.SecondVersionId, world.DraftVersionId);
        var asked = (await world.Portal.GetOwnerStatementsAsync(world.OwnerUserA)).Single(s => s.StatementId == world.SecondVersionId);
        Assert.Equal((false, (Guid?)null), (asked.Superseded, asked.SupersededByStatementId));
        var detail = await world.Portal.GetOwnerStatementAsync(world.OwnerUserA, world.SecondVersionId);
        Assert.Equal((false, (Guid?)null), (detail.Statement.Superseded, detail.Statement.SupersededByStatementId));
        Assert.DoesNotContain(await world.Portal.GetOwnerStatementsAsync(world.OwnerUserA), s => s.StatementId == world.DraftVersionId);

        await world.PublishAsync(world.DraftVersionId);
        var replaced = (await world.Portal.GetOwnerStatementsAsync(world.OwnerUserA)).Single(s => s.StatementId == world.SecondVersionId);
        Assert.Equal((true, (Guid?)world.DraftVersionId), (replaced.Superseded, replaced.SupersededByStatementId));
    }

    [Fact]
    public async Task OwnerPortal_PublicationEmailHasNoAmountsAndGoesToWhoReadsTheStatements_Test()
    {
        var world = await World.CreateAsync();

        await world.Documents.TellOwnerPublishedAsync(world.SecondVersion);

        var recipients = world.Queue.Sent.Select(s => s.To).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["contatto.contabilita@example.com", "proprietario.a@example.com"], recipients);
        var (_, content, template) = world.Queue.Sent[0];
        Assert.Equal("owner-statement-published", template);
        Assert.Equal("Nuovo rendiconto da TEST Agenzia", content.Subject);
        Assert.Contains("https://app.example.com/portale-proprietari/contabilita", content.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("TEST Agenzia", content.HtmlBody, StringComparison.Ordinal);
        foreach (var secret in new[] { "100,00", "100.00", "90,00", "90.00", "10,00", "10.00", "10/2026" })
            Assert.DoesNotContain(secret, content.HtmlBody + content.Subject, StringComparison.Ordinal);

        var english = await World.CreateAsync(language: "en");
        await english.Documents.TellOwnerPublishedAsync(english.SecondVersion);
        Assert.All(english.Queue.Sent, sent => Assert.Equal("New statement from TEST Agenzia", sent.Content.Subject));

        var empty = await World.CreateAsync(withOwners: false);
        await empty.Documents.TellOwnerPublishedAsync(empty.SecondVersion);
        Assert.Empty(empty.Queue.Sent);

        var off = await World.CreateAsync(agencyTier: false);
        await off.Documents.TellOwnerPublishedAsync(off.SecondVersion);
        Assert.Empty(off.Queue.Sent);
        Assert.Empty(await off.Db.InternalActivities.AsNoTracking().ToListAsync());
    }

    private static async Task<byte[]> ReadAsync(InMemoryFileStorage storage, string key)
    {
        await using var stream = (await storage.OpenReadAsync(StorageBucket.Private, key))!;
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    private sealed class CapturingQueue : IEmailQueue
    {
        public List<(string? To, EmailContent Content, string Template)> Sent { get; } = [];

        public bool Enqueue(string? to, EmailContent content, string template)
        {
            Sent.Add((to, content, template));
            return true;
        }
    }

    private sealed class World
    {
        private static readonly DateTime Cutoff = new(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc);
        private readonly Guid _orgId = Guid.NewGuid();
        private readonly Guid _ownerA = Guid.NewGuid();
        private readonly Guid _ownerB = Guid.NewGuid();
        private readonly Guid _propertyA = Guid.NewGuid();

        private World(AppDbContext db, bool agencyTier, bool settlement)
        {
            Db = db;
            var clock = new FakeTimeProvider(new DateTimeOffset(Cutoff.AddDays(2)));
            Storage = new InMemoryFileStorage();
            Queue = new CapturingQueue();
            var flags = new TestFeatureFlags([.. (agencyTier ? new[] { FeatureFlags.AgencyTier } : []), .. (settlement ? new[] { FeatureFlags.OwnerSettlementRules } : [])]);
            Documents = new OwnerStatementDocuments(
                db,
                new MigraDocPdfDocumentRenderer(),
                new ResxDocumentTexts(),
                Storage,
                new OwnerFileContentScanner(),
                flags,
                Queue,
                new PublicSiteLinks(Options.Create(new PublicSiteOptions { PublicSiteBaseUrl = "https://app.example.com" })),
                new InternalActivityService(db, NullLogger<InternalActivityService>.Instance, clock),
                clock,
                NullLogger<OwnerStatementDocuments>.Instance);
            Portal = new OwnerPortalService(
                db,
                clock,
                null,
                flags,
                new OwnerPortalAccessResolver(db, clock),
                Documents, payoutSlips: new OwnerPayoutSlipService(db, new MigraDocPdfDocumentRenderer(), new ResxDocumentTexts(),
                    new DocumentLogoReader(Storage, NullLogger<DocumentLogoReader>.Instance)));
        }

        public AppDbContext Db { get; }

        public InMemoryFileStorage Storage { get; }

        public CapturingQueue Queue { get; }

        public OwnerStatementDocuments Documents { get; }

        public OwnerPortalService Portal { get; }

        public Guid OwnerUserA { get; } = Guid.NewGuid();

        public Guid OwnerUserB { get; } = Guid.NewGuid();

        public Guid ContactWithoutAccounting { get; } = Guid.NewGuid();

        public Guid ContactWithAccounting { get; } = Guid.NewGuid();

        public Guid RevokedContact { get; } = Guid.NewGuid();

        public Guid FirstVersionId { get; } = Guid.NewGuid();

        public Guid SecondVersionId { get; } = Guid.NewGuid();

        public Guid DraftVersionId { get; } = Guid.NewGuid();

        public Guid OtherOwnerVersionId { get; } = Guid.NewGuid();

        public Guid InvoiceId { get; } = Guid.NewGuid();

        public Guid OtherInvoiceId { get; } = Guid.NewGuid();

        public Guid DraftInvoiceId { get; } = Guid.NewGuid();

        public Guid GuestDocumentId { get; } = Guid.NewGuid();

        public OwnerStatementVersion SecondVersion => Db.OwnerStatementVersions.AsNoTracking().Single(v => v.Id == SecondVersionId);

        public static async Task<World> CreateAsync(bool agencyTier = true, string language = "it", bool withOwners = true, bool settlement = false)
        {
            var world = new World(
                new AppDbContext(
                    new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"OwnerPortalStatements_{Guid.NewGuid()}").Options,
                    new PortalTenant(),
                    TestDataProtection.Shared),
                agencyTier, settlement);
            await world.SeedAsync(language, withOwners);
            return world;
        }

        private async Task SeedAsync(string language, bool withOwners)
        {
            var propertyA = _propertyA;
            var propertyB = Guid.NewGuid();
            var booking = Guid.NewGuid();
            Db.Orgs.Add(new OrgEntity { Id = _orgId, Name = "TEST Agenzia", DisplayName = "TEST Agenzia", Slug = "test-agenzia", PlanTier = PlanTier.Agency, DefaultLanguage = language });
            Db.PropertyOwners.Add(new PropertyOwner { Id = _ownerA, OrgId = _orgId, FirstName = "TEST", LastName = "Proprietario A", Email = "proprietario.a@example.com" });
            Db.PropertyOwners.Add(new PropertyOwner { Id = _ownerB, OrgId = _orgId, FirstName = "TEST", LastName = "Proprietario B", Email = "proprietario.b@example.com" });
            Db.Properties.Add(new Property { Id = propertyA, OrgId = _orgId, OwnerId = "auth0|agency", Name = "TEST Casa", Address = "Via 1", City = "Lugano", Currency = "CHF" });
            Db.Properties.Add(new Property { Id = propertyB, OrgId = _orgId, OwnerId = "auth0|agency", Name = "TEST Villa", Address = "Via 2", City = "Lugano", Currency = "CHF" });

            if (withOwners)
            {
                Db.OwnerUsers.Add(new OwnerUser { Id = OwnerUserA, Auth0Sub = "auth0|a", Email = "proprietario.a@example.com", FirstName = "A", LastName = "A" });
                Db.OwnerUsers.Add(new OwnerUser { Id = OwnerUserB, Auth0Sub = "auth0|b", Email = "proprietario.b@example.com", FirstName = "B", LastName = "B" });
                Db.OwnerUsers.Add(new OwnerUser { Id = ContactWithoutAccounting, Auth0Sub = "auth0|c1", Email = "contatto.senza@example.com", FirstName = "C", LastName = "1" });
                Db.OwnerUsers.Add(new OwnerUser { Id = ContactWithAccounting, Auth0Sub = "auth0|c2", Email = "contatto.contabilita@example.com", FirstName = "C", LastName = "2" });
                Db.OwnerUsers.Add(new OwnerUser { Id = RevokedContact, Auth0Sub = "auth0|c3", Email = "contatto.revocato@example.com", FirstName = "C", LastName = "3" });
                Db.PropertyOwnerships.Add(Ownership(propertyA, _ownerA, OwnerUserA));
                Db.PropertyOwnerships.Add(Ownership(propertyB, _ownerB, OwnerUserB));
                Db.OwnerPortalContacts.Add(Contact(ContactWithoutAccounting, OwnerPortalPermission.DocumentsRead | OwnerPortalPermission.CalendarRead, OwnerPortalContactStatus.Active));
                Db.OwnerPortalContacts.Add(Contact(ContactWithAccounting, OwnerPortalPermission.AccountingRead, OwnerPortalContactStatus.Active));
                Db.OwnerPortalContacts.Add(Contact(RevokedContact, OwnerPortalPermission.AccountingRead, OwnerPortalContactStatus.Revoked));
            }

            var guest = new Guest { OrgId = _orgId, FirstName = "Ospite", LastName = "Riservato", Email = "ospite.riservato@example.com", PhoneNumber = "+41790000000" };
            Db.Guests.Add(guest);
            Db.Bookings.Add(new Booking
            {
                Id = booking,
                OrgId = _orgId,
                PropertyId = propertyA,
                GuestId = guest.Id,
                CheckInDate = new DateTime(2026, 10, 5, 14, 0, 0, DateTimeKind.Utc),
                CheckOutDate = new DateTime(2026, 10, 8, 10, 0, 0, DateTimeKind.Utc),
                Source = BookingSource.BookingCom,
                TotalPrice = 100m,
                Status = BookingStatus.Confirmed,
            });
            var lines = new List<OwnerLedgerEntry>
            {
                Line(OwnerLedgerEntryType.BookingRevenue, booking, 100m, 1),
                Line(OwnerLedgerEntryType.AgencyCommission, booking, -10m, 2),
            };
            Db.OwnerLedgerEntries.AddRange(lines);

            Db.OwnerStatementVersions.Add(Version(FirstVersionId, _ownerA, 1, OwnerStatementVersionStatus.Superseded, lines, publishedAt: Cutoff.AddHours(-30), supersededBy: SecondVersionId));
            Db.OwnerStatementVersions.Add(Version(SecondVersionId, _ownerA, 2, OwnerStatementVersionStatus.Published, lines, publishedAt: Cutoff.AddHours(1)));
            Db.OwnerStatementVersions.Add(Version(DraftVersionId, _ownerA, 3, OwnerStatementVersionStatus.Approved, lines, publishedAt: null));
            Db.OwnerStatementVersions.Add(Version(OtherOwnerVersionId, _ownerB, 1, OwnerStatementVersionStatus.Published, [], publishedAt: Cutoff.AddHours(2)));

            Db.FiscalDocuments.Add(Invoice(InvoiceId, _ownerA, "PM2026/1", FiscalDocumentStatus.Issued, FiscalDocumentPurpose.OwnerInvoice, SecondVersionId));
            Db.FiscalDocuments.Add(Invoice(OtherInvoiceId, _ownerB, "PM2026/2", FiscalDocumentStatus.Issued, FiscalDocumentPurpose.OwnerInvoice, null));
            Db.FiscalDocuments.Add(Invoice(DraftInvoiceId, _ownerA, null, FiscalDocumentStatus.Draft, FiscalDocumentPurpose.OwnerInvoice, null));
            Db.FiscalDocuments.Add(Invoice(GuestDocumentId, _ownerA, "2026/9", FiscalDocumentStatus.Issued, FiscalDocumentPurpose.GuestStay, null));
            await Db.SaveChangesAsync();

            await Documents.StorePublishedPdfAsync(SecondVersionForStore(), lines, "auth0|publisher");
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
        }

        private OwnerStatementVersion SecondVersionForStore() => Db.OwnerStatementVersions.AsNoTracking().Single(v => v.Id == SecondVersionId);

        public async Task SupersedeAsync(Guid versionId, Guid byVersionId)
        {
            var version = await Db.OwnerStatementVersions.SingleAsync(v => v.Id == versionId);
            version.Status = OwnerStatementVersionStatus.Superseded;
            version.SupersededByVersionId = byVersionId;
            version.SupersededAt = Cutoff.AddHours(3);
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
        }

        public async Task PublishAsync(Guid versionId)
        {
            var version = await Db.OwnerStatementVersions.SingleAsync(v => v.Id == versionId);
            version.Status = OwnerStatementVersionStatus.Published;
            version.PublishedAt = Cutoff.AddHours(4);
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
        }

        private PropertyOwnership Ownership(Guid property, Guid owner, Guid ownerUser) => new()
        {
            OrgId = _orgId,
            PropertyId = property,
            PropertyOwnerId = owner,
            OwnerUserId = ownerUser,
            SharePercent = 100m,
            OwnershipStart = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };

        private OwnerPortalContact Contact(Guid ownerUser, OwnerPortalPermission permissions, OwnerPortalContactStatus status) => new()
        {
            OrgId = _orgId,
            PropertyOwnerId = _ownerA,
            Email = $"{ownerUser:N}@example.com",
            FirstName = "TEST",
            LastName = "Contatto",
            EmailHash = new string('a', 64),
            TokenHash = new string('b', 64),
            Permissions = permissions,
            Status = status,
            OwnerUserId = ownerUser,
            InvitedByOwnerUserId = OwnerUserA,
            InvitationExpiresAt = Cutoff.AddDays(30),
            CreatedAt = Cutoff,
            UpdatedAt = Cutoff,
        };

        private OwnerLedgerEntry Line(OwnerLedgerEntryType type, Guid booking, decimal amount, int minute) => new()
        {
            OrgId = _orgId,
            PropertyOwnerId = _ownerA,
            PropertyId = _propertyA,
            EntryType = type,
            SourceType = OwnerLedgerSourceType.Booking,
            SourceId = booking,
            SourceReference = booking.ToString("N"),
            IdempotencyKey = $"test:{Guid.NewGuid():N}",
            ServiceDate = new DateOnly(2026, 10, 5),
            RecognitionDate = new DateOnly(2026, 10, 8),
            PeriodYear = 2026,
            PeriodMonth = 10,
            SharePercent = 100m,
            OriginalCurrency = "CHF",
            SourceAmount = amount,
            OriginalAmount = amount,
            StatementCurrency = "CHF",
            FxRate = 1m,
            Amount = amount,
            PostedAt = Cutoff.AddDays(-5).AddMinutes(minute),
        };

        private OwnerStatementVersion Version(
            Guid id,
            Guid owner,
            int number,
            OwnerStatementVersionStatus status,
            IReadOnlyList<OwnerLedgerEntry> lines,
            DateTime? publishedAt,
            Guid? supersededBy = null) => new()
            {
                Id = id,
                OrgId = _orgId,
                PropertyOwnerId = owner,
                PeriodYear = 2026,
                PeriodMonth = 10,
                VersionNumber = number,
                Status = status,
                Currency = "CHF",
                CutoffAt = Cutoff,
                Revenue = lines.Where(l => l.EntryType == OwnerLedgerEntryType.BookingRevenue).Sum(l => l.Amount),
                Commission = lines.Where(l => l.EntryType == OwnerLedgerEntryType.AgencyCommission).Sum(l => l.Amount),
                ClosingBalance = lines.Sum(l => l.Amount),
                EntryCount = lines.Count,
                EntriesSha256 = OwnerAccountingService.Hash(lines),
                CreatedAt = Cutoff,
                PublishedAt = publishedAt,
                SupersededByVersionId = supersededBy,
            };

        private FiscalDocument Invoice(Guid id, Guid owner, string? number, FiscalDocumentStatus status, FiscalDocumentPurpose purpose, Guid? statement) => new()
        {
            Id = id,
            OrgId = _orgId,
            Purpose = purpose,
            RecipientOwnerId = owner,
            OwnerStatementVersionId = statement,
            PeriodYear = 2026,
            PeriodMonth = 10,
            Kind = FiscalDocumentKind.Invoice,
            Status = status,
            Series = "PM2026",
            Number = number,
            IssueDate = status == FiscalDocumentStatus.Issued ? new DateOnly(2026, 11, 12) : null,
            Currency = "CHF",
            TaxableBase = 231.5m,
            VatAmount = 18.5m,
            Total = 250m,
            Lines =
            [
                new FiscalDocumentLine
                {
                    OrgId = _orgId,
                    DocumentId = id,
                    LineNumber = 1,
                    LineType = FiscalLineType.Commission,
                    Description = "Provvigione di gestione",
                    Quantity = 1m,
                    UnitPrice = 231.5m,
                    TotalPrice = 231.5m,
                    VatRatePercent = 8.1m,
                    VatAmount = 18.5m,
                },
            ],
        };
    }
}

file sealed class PortalTenant : ITenantContext
{
    public Guid? OrgId => null;

    public bool FilterEnabled => false;
}
