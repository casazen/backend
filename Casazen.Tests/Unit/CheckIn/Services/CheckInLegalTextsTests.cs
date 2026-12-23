using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public sealed class CheckInLegalTextsTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"checkin-legal-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void LegalTexts_ProductionServesOnlyApproved_Test()
    {
        WriteRegistry(
            ("biometric-consent", "consent-v1", "approved", Texts("Consenso approvato")),
            ("biometric-consent", "consent-v2", "draft", Texts("Consenso nuovo in bozza")),
            ("ticino-notice", "ticino-v1", "draft", Texts("Avviso in bozza")));

        var production = Registry("Production");
        var active = Assert.IsType<CheckInLegalVersion>(production.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent));
        Assert.Equal("consent-v1", active.Version);
        Assert.False(active.IsDraft);
        Assert.Null(production.GetActiveVersion(CheckInLegalTextKinds.TicinoNotice));
        Assert.Null(production.FindServedVersion(CheckInLegalTextKinds.BiometricConsent, "consent-v2"));
        Assert.Null(production.FindServedVersion(CheckInLegalTextKinds.TicinoNotice, "ticino-v1"));
        var forTicino = Assert.Single(production.GetForStay(documentNotArchived: true, "it"));
        Assert.Equal(("biometric-consent", "consent-v1", false), (forTicino.Kind, forTicino.Version, forTicino.IsDraft));
        Assert.Contains("Consenso approvato", forTicino.ContentHtml, StringComparison.Ordinal);

        var staging = Registry("Staging");
        Assert.Equal("consent-v2", staging.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent)!.Version);
        Assert.True(staging.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent)!.IsDraft);
        Assert.Equal(["biometric-consent", "ticino-notice"], staging.GetForStay(documentNotArchived: true, "it").Select(t => t.Kind));
        Assert.All(staging.GetForStay(documentNotArchived: true, "it"), text => Assert.True(text.IsDraft));

        var shipped = new Dictionary<string, string?> { ["Legal:ContentPath"] = LegalTextFixtures.ShippedRoot() };
        var shippedProduction = new CheckInLegalTexts(Config(shipped), Env("Production"), NullLogger<CheckInLegalTexts>.Instance);
        var published = shippedProduction.GetForStay(documentNotArchived: true, "it");
        Assert.Equal(["biometric-consent", "ticino-notice"], published.Select(t => t.Kind));
        Assert.All(published, text => Assert.False(text.IsDraft));
        Assert.True(shippedProduction.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent) is null or { IsDraft: false });
        Assert.True(shippedProduction.FindServedVersion(CheckInLegalTextKinds.BiometricConsent, "checkin-biometric-2026-12-review-photos") is null or { IsDraft: false });

        var shippedStaging = new CheckInLegalTexts(Config(shipped), Env("Staging"), NullLogger<CheckInLegalTexts>.Instance);
        var staged = shippedStaging.GetForStay(documentNotArchived: true, "it");
        Assert.Equal(["biometric-consent", "ticino-notice"], staged.Select(t => t.Kind));
        Assert.NotNull(shippedStaging.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent));
    }

    [Fact]
    public async Task Consent_UnknownVersionRefused_Test()
    {
        WriteRegistry(("biometric-consent", "consent-v2", "draft", Texts("Consenso 2")));
        var registry = Registry("Staging");
        var served = registry.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent)!;
        await using var rig = await FlowRig.CreateAsync();

        foreach (var free in new[] { "TEST-biometric-v1", "consent-v1", "CONSENT-V2", "x" })
        {
            var session = await rig.SessionAsync();
            var refused = await rig.Flow(registry).RecordConsentAsync(session, true, free, CancellationToken.None);

            Assert.Equal(BiometricConsentStatus.VersionUnknown, refused.Status);
            Assert.Null(session.BiometricConsentAt);
            Assert.Null(session.BiometricConsentVersion);
            Assert.Null(session.BiometricConsentTextHash);
        }

        var good = await rig.SessionAsync();
        var recorded = await rig.Flow(registry).RecordConsentAsync(good, true, " consent-v2 ", CancellationToken.None);
        Assert.Equal(BiometricConsentStatus.Recorded, recorded.Status);
        Assert.NotNull(good.BiometricConsentAt);
        Assert.Equal("consent-v2", good.BiometricConsentVersion);
        Assert.Equal(served.TextHash, good.BiometricConsentTextHash);
        Assert.Equal(64, good.BiometricConsentTextHash!.Length);

        var refusing = await rig.SessionAsync();
        Assert.Equal(BiometricConsentStatus.Refused, (await rig.Flow(registry).RecordConsentAsync(refusing, false, "anything", CancellationToken.None)).Status);
        Assert.Null(refusing.BiometricConsentTextHash);

        var production = Registry("Production");
        var closed = await rig.SessionAsync();
        var state = (await rig.Flow(production).GetStateAsync(closed, CancellationToken.None));
        Assert.False(state.BiometricOffered);
        Assert.Equal(IdentityVerificationSteps.Operator, state.Step);

        var handedOver = await rig.Flow(production).RecordConsentAsync(closed, true, "consent-v2", CancellationToken.None);
        Assert.Equal(BiometricConsentStatus.Operator, handedOver.Status);
        Assert.Null(closed.BiometricConsentAt);
        Assert.Null(closed.BiometricConsentTextHash);
        rig.Alerts.Verify(a => a.RaiseAsync(closed.Id, VerificationAlertReasons.LegalTextNotApproved, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal("legal_text_not_approved", VerificationAlertReasons.LegalTextNotApproved);
        Assert.Contains(VerificationAlertReasons.LegalTextNotApproved, VerificationAlertReasons.All);
    }

    [Fact]
    public void LegalTexts_HashMatchesFile_Test()
    {
        var folder = Path.Combine(LegalTextFixtures.ShippedRoot(), CheckInLegalTexts.FolderName);
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, CheckInLegalTexts.ManifestFileName)));
        var texts = manifest.RootElement.GetProperty("texts").EnumerateArray().ToList();

        Assert.Equal(["biometric-consent", "ticino-notice"], texts.Select(t => t.GetProperty("kind").GetString()));
        foreach (var text in texts)
        {
            var kind = text.GetProperty("kind").GetString()!;
            var version = text.GetProperty("version").GetString()!;
            Assert.InRange(version.Length, 1, BiometricConsentRules.VersionMaxLength);
            var approved = text.GetProperty("status").GetString() == "approved";
            Assert.True(approved || text.GetProperty("status").GetString() == "draft");
            Assert.Equal(approved ? JsonValueKind.String : JsonValueKind.Null, text.GetProperty("approvedBy").ValueKind);
            Assert.Equal(approved ? JsonValueKind.String : JsonValueKind.Null, text.GetProperty("approvedAt").ValueKind);

            var languages = text.GetProperty("languages").EnumerateObject().ToList();
            string[] expectedLanguages = kind == "biometric-consent" ? ["it", "en", "de", "fr", "es"] : ["it", "en"];
            Assert.Equal(expectedLanguages, languages.Select(l => l.Name));
            foreach (var language in languages)
            {
                var path = Path.Combine(folder, language.Value.GetProperty("file").GetString()!);
                var hash = CheckInLegalTexts.Sha256OfText(File.ReadAllBytes(path), out var content);
                Assert.Equal(language.Value.GetProperty("sha256").GetString(), hash);
                Assert.Equal(hash, hash.ToLowerInvariant());
                Assert.DoesNotContain('\r', content);

                if (kind == "ticino-notice")
                    Assert.Equal(!approved, content.Contains("BOZZA - da approvare dal legale", StringComparison.Ordinal));
            }
        }

        var sample = Encoding.UTF8.GetBytes("Riga uno\nRiga due\n");
        Assert.Equal(
            CheckInLegalTexts.Sha256OfText(sample, out _),
            CheckInLegalTexts.Sha256OfText(Encoding.UTF8.GetBytes("Riga uno\r\nRiga due\r\n"), out _));

        WriteRegistry(("biometric-consent", "consent-v1", "draft", Texts("Testo registrato")));
        File.WriteAllText(Path.Combine(_root, "checkin", "biometric-consent.consent-v1.it.md"), "Testo cambiato dopo la registrazione\n");
        var tampered = Registry("Staging");
        Assert.Null(tampered.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent));
        Assert.Empty(tampered.GetForStay(documentNotArchived: false, "it"));
    }

    /// <summary>
    /// With no approved consent in production the guest who asks for a person is on that path because of the registry, not by choice: the host reads <c>legal_text_not_approved</c>.
    /// With a consent served it is the request of the guest, as before.
    /// </summary>
    [Fact]
    public async Task LegalTexts_NoApprovedConsent_TheOperatorRequestCarriesTheReason()
    {
        WriteRegistry(("biometric-consent", "consent-v2", "draft", Texts("Consenso 2")));
        await using var rig = await FlowRig.CreateAsync();

        var withoutText = await rig.SessionAsync();
        var state = await rig.Flow(Registry("Production")).RequestOperatorAsync(withoutText, CancellationToken.None);
        Assert.True(state.OperatorRequested);
        rig.Alerts.Verify(a => a.RaiseAsync(withoutText.Id, VerificationAlertReasons.LegalTextNotApproved, It.IsAny<CancellationToken>()), Times.Once);

        var withText = await rig.SessionAsync();
        await rig.Flow(Registry("Staging")).RequestOperatorAsync(withText, CancellationToken.None);
        rig.Alerts.Verify(a => a.RaiseAsync(withText.Id, VerificationAlertReasons.GuestRequest, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void LegalTexts_ApprovedWithoutItsApproval_IsNotServed()
    {
        WriteRegistry(
            ("biometric-consent", "consent-v1", "approved", Texts("Consenso"), WithApproval: false),
            ("ticino-notice", "ticino-v1", "approved", Texts("Avviso"), WithApproval: true));

        var production = Registry("Production");

        Assert.Null(production.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent));
        Assert.Equal("ticino-v1", production.GetActiveVersion(CheckInLegalTextKinds.TicinoNotice)!.Version);
    }

    [Fact]
    public void LegalTexts_TheConsentDescribesTemporaryStorageAndPicksTheClosestLanguage()
    {
        var registry = new CheckInLegalTexts(
            Config(new Dictionary<string, string?> { ["Legal:ContentPath"] = LegalTextFixtures.ShippedRoot() }),
            Env("Staging"),
            NullLogger<CheckInLegalTexts>.Instance);

        var standard = Assert.Single(registry.GetForStay(documentNotArchived: false, "it"));
        var ticino = registry.GetForStay(documentNotArchived: true, "it").First(t => t.Kind == CheckInLegalTextKinds.BiometricConsent);

        Assert.Contains("mantenuta cifrata", standard.ContentHtml, StringComparison.Ordinal);
        Assert.Contains("mantenuta cifrata", ticino.ContentHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("<!--", standard.ContentHtml, StringComparison.Ordinal);
        Assert.StartsWith("<h3>", standard.ContentHtml, StringComparison.Ordinal);

        Assert.Equal("de", registry.GetForStay(documentNotArchived: false, "de").Single().Language);
        var notice = registry.GetForStay(documentNotArchived: true, "de").First(t => t.Kind == CheckInLegalTextKinds.TicinoNotice);
        Assert.Equal("en", notice.Language);
        Assert.False(notice.IsDraft);
        Assert.DoesNotContain("BOZZA", notice.ContentHtml, StringComparison.Ordinal);
        Assert.Equal("it", registry.GetForStay(documentNotArchived: false, null).Single().Language);
    }

    [Fact]
    public void LegalTexts_TheConsentTellsOfThePicturesForTheOperatorOnlyWhereTheyAreKept()
    {
        var registry = new CheckInLegalTexts(
            Config(new Dictionary<string, string?> { ["Legal:ContentPath"] = LegalTextFixtures.ShippedRoot() }),
            Env("Staging"),
            NullLogger<CheckInLegalTexts>.Instance);
        const string section = "Se il confronto automatico non riesce";

        var withPhotos = Assert.Single(registry.GetForStay(documentNotArchived: false, "it", reviewPhotos: true)).ContentHtml;
        var withoutPhotos = Assert.Single(registry.GetForStay(documentNotArchived: false, "it", reviewPhotos: false)).ContentHtml;
        var ticino = registry.GetForStay(documentNotArchived: true, "it", reviewPhotos: true).First(t => t.Kind == CheckInLegalTextKinds.BiometricConsent).ContentHtml;

        Assert.Contains(section, withPhotos, StringComparison.Ordinal);
        Assert.Contains("La scelta", withPhotos, StringComparison.Ordinal);
        Assert.Contains("scade. Le due regole hanno un", withPhotos, StringComparison.Ordinal);
        Assert.DoesNotContain(section, withoutPhotos, StringComparison.Ordinal);
        Assert.DoesNotContain("eccezione", withoutPhotos, StringComparison.Ordinal);
        Assert.DoesNotContain(section, ticino, StringComparison.Ordinal);
        Assert.DoesNotContain("<!--", withPhotos, StringComparison.Ordinal);
        foreach (var language in new[] { "en", "de", "fr", "es" })
        {
            var text = Assert.Single(registry.GetForStay(documentNotArchived: false, language, reviewPhotos: true));
            Assert.Equal(language, text.Language);
            Assert.Contains("48", text.ContentHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("48", Assert.Single(registry.GetForStay(documentNotArchived: false, language)).ContentHtml, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void LegalTexts_TheRetentionTheConsentPromisesIsTheOneShipped()
    {
        var shipped = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(Casazen.Tests.Unit.Identity.IdentityPolicyTestFiles.RepositoryRoot(), "Casazen.Web", "appsettings.json"), optional: false)
            .Build();

        // The consent promises the guest «entro 48 ore»: a longer retention needs a new version of the text first.
        Assert.Equal(48, shipped.GetValue<int>("IdentityVerification:Evidence:RetentionHours"));
        Assert.Equal(48, new Casazen.Core.Options.IdentityVerificationOptions().Evidence.RetentionHours);
        Assert.Equal(3, shipped.GetValue<int>("IdentityVerification:Evidence:MaxFrames"));
    }

    [Fact]
    public void LegalTexts_ATextNeverBringsATagOfItsOwn()
    {
        WriteRegistry(("biometric-consent", "consent-v1", "draft", Texts("# Titolo\n\nUn <script>alert(1)</script> **forte** paragrafo.\n\n- uno\n- due\n")));

        var html = Registry("Staging").GetForStay(documentNotArchived: false, "it").Single().ContentHtml;

        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<h3>Titolo</h3>", html, StringComparison.Ordinal);
        Assert.Contains("<strong>forte</strong>", html, StringComparison.Ordinal);
        Assert.Contains("<ul><li>uno</li><li>due</li></ul>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void LegalTexts_NoManifest_ServesNothing()
    {
        Directory.CreateDirectory(_root);

        var registry = Registry("Staging");

        Assert.Null(registry.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent));
        Assert.Empty(registry.GetForStay(documentNotArchived: true, "it"));
        Assert.Null(registry.GetActiveVersion("not-a-kind"));
    }

    [Fact]
    public void LegalTexts_AnErrorOfTheFileSystem_IsReadAgainAfterTheInterval_AndWhatTheFilesSayIsNot_Test()
    {
        WriteRegistry(("biometric-consent", "consent-v1", "approved", Texts("Consenso approvato")));
        var manifest = Path.Combine(_root, "checkin", "manifest.json");
        var italian = Path.Combine(_root, "checkin", "biometric-consent.consent-v1.it.md");
        var clock = new FakeTimeProvider(Now);

        var files = new FailingOnceFiles();
        files.FailOnce(manifest);
        var registry = Registry("Production", clock, files);

        Assert.Null(registry.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent));
        Assert.Null(registry.FindServedVersion(CheckInLegalTextKinds.BiometricConsent, "consent-v1"));
        Assert.Empty(registry.GetForStay(documentNotArchived: false, "it"));
        var reads = files.Reads;
        clock.Advance(CheckInLegalTexts.TransientRetryInterval - TimeSpan.FromSeconds(1));
        Assert.Null(registry.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent));
        Assert.Equal(reads, files.Reads);

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("consent-v1", registry.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent)!.Version);
        Assert.Single(registry.GetForStay(documentNotArchived: false, "it"));
        var readInFull = files.Reads;
        clock.Advance(TimeSpan.FromHours(3));
        Assert.NotNull(registry.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent));
        Assert.Equal(readInFull, files.Reads);

        var partial = new FailingOnceFiles();
        partial.FailOnce(italian);
        var second = Registry("Production", clock, partial);
        Assert.Null(second.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent));
        clock.Advance(CheckInLegalTexts.TransientRetryInterval + TimeSpan.FromSeconds(1));
        Assert.NotNull(second.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent));

        File.WriteAllText(italian, "Testo cambiato dopo la registrazione\n");
        var tamperedFiles = new FailingOnceFiles();
        var third = Registry("Production", clock, tamperedFiles);
        Assert.Null(third.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent));
        var tamperedReads = tamperedFiles.Reads;
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Null(third.GetActiveVersion(CheckInLegalTextKinds.BiometricConsent));
        Assert.Equal(tamperedReads, tamperedFiles.Reads);
    }

    private static Dictionary<string, string> Texts(string italian) => new() { ["it"] = italian + "\n", ["en"] = italian + " (en)\n" };

    private CheckInLegalTexts Registry(string environment) =>
        new(Config(new Dictionary<string, string?> { ["Legal:ContentPath"] = _root }), Env(environment), NullLogger<CheckInLegalTexts>.Instance);

    private CheckInLegalTexts Registry(string environment, TimeProvider clock, ILegalFileReader files) =>
        new(Config(new Dictionary<string, string?> { ["Legal:ContentPath"] = _root }), Env(environment), NullLogger<CheckInLegalTexts>.Instance, clock, files);

    private sealed class FailingOnceFiles : ILegalFileReader
    {
        private readonly HashSet<string> _failOnce = new(StringComparer.Ordinal);

        public int Reads { get; private set; }

        public void FailOnce(string path) => _failOnce.Add(path);

        public bool Exists(string path) => File.Exists(path);

        public string ReadAllText(string path)
        {
            Reads++;
            FailIfAsked(path);
            return File.ReadAllText(path, Encoding.UTF8);
        }

        public byte[] ReadAllBytes(string path)
        {
            Reads++;
            FailIfAsked(path);
            return File.ReadAllBytes(path);
        }

        private void FailIfAsked(string path)
        {
            if (_failOnce.Remove(path))
                throw new IOException("The file system said no, once.");
        }
    }

    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static IHostEnvironment Env(string name)
    {
        var environment = new Mock<IHostEnvironment>();
        environment.SetupGet(e => e.EnvironmentName).Returns(name);
        return environment.Object;
    }

    private void WriteRegistry(params (string Kind, string Version, string Status, Dictionary<string, string> Markdown, bool WithApproval)[] versions)
    {
        var folder = Path.Combine(_root, "checkin");
        Directory.CreateDirectory(folder);
        var texts = new List<object>();
        foreach (var (kind, version, status, markdown, withApproval) in versions)
        {
            var languages = new Dictionary<string, object>();
            foreach (var (language, content) in markdown)
            {
                var name = $"{kind}.{version}.{language}.md";
                File.WriteAllText(Path.Combine(folder, name), content);
                languages[language] = new { file = name, sha256 = CheckInLegalTexts.Sha256OfText(Encoding.UTF8.GetBytes(content), out _) };
            }

            texts.Add(new
            {
                kind,
                version,
                status,
                approvedBy = status == "approved" && withApproval ? "legale@example.test" : null,
                approvedAt = status == "approved" && withApproval ? "2026-12-01" : null,
                languages,
            });
        }

        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(new { schemaVersion = 1, texts }));
    }

    private void WriteRegistry(params (string Kind, string Version, string Status, Dictionary<string, string> Markdown)[] versions) =>
        WriteRegistry([.. versions.Select(v => (v.Kind, v.Version, v.Status, v.Markdown, WithApproval: true))]);

    private sealed class FlowRig : IAsyncDisposable
    {
        private readonly Guid _orgId = Guid.NewGuid();
        private readonly Guid _propertyId = Guid.NewGuid();
        private readonly DbContextOptions<AppDbContext> _options =
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"checkin-legal-{Guid.NewGuid()}").Options;

        private FlowRig()
        {
            Db = new AppDbContext(_options, null, TestDataProtection.Shared);
            Alerts.Setup(a => a.RaiseAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        }

        public AppDbContext Db { get; }

        public Mock<IVerificationOperatorAlerts> Alerts { get; } = new();

        public static async Task<FlowRig> CreateAsync()
        {
            var rig = new FlowRig();
            rig.Db.Orgs.Add(new OrgEntity
            {
                Id = rig._orgId,
                Name = "Agenzia consenso",
                Slug = $"consenso-{rig._orgId:N}"[..20],
                DisplayName = "Agenzia consenso",
                ContactEmail = "org@example.com",
                PlanTier = PlanTier.Agency,
            });
            rig.Db.Properties.Add(new Property
            {
                Id = rig._propertyId,
                OrgId = rig._orgId,
                OwnerId = "auth0|owner",
                Name = "Casa Test",
                Address = "Via Test 1",
                City = "Roma",
                PostalCode = "00100",
                Country = "IT",
                Bedrooms = 1,
                Bathrooms = 1,
                MaxGuests = 2,
                NightlyRate = 100m,
            });
            await rig.Db.SaveChangesAsync();
            return rig;
        }

        public async Task<GuestCheckInSession> SessionAsync()
        {
            var guest = new Guest
            {
                Id = Guid.NewGuid(),
                OrgId = _orgId,
                FirstName = "Anna",
                LastName = "Bianchi",
                Email = "anna@example.com",
                DateOfBirth = new DateTime(1990, 1, 1),
            };
            var booking = new Booking
            {
                Id = Guid.NewGuid(),
                OrgId = _orgId,
                PropertyId = _propertyId,
                GuestId = guest.Id,
                CheckInDate = new DateTime(2026, 11, 20),
                CheckOutDate = new DateTime(2026, 11, 22),
                Status = BookingStatus.Confirmed,
                Source = BookingSource.Direct,
                NumberOfGuests = 1,
                TotalPrice = 200m,
            };
            var session = new GuestCheckInSession
            {
                BookingId = booking.Id,
                OrgId = _orgId,
                TokenHash = Guid.NewGuid().ToString("N"),
                ExpiresAt = Now.UtcDateTime.AddDays(7),
                Status = GuestCheckInSessionStatus.InCompilazione,
            };
            Db.Guests.Add(guest);
            Db.Bookings.Add(booking);
            Db.GuestCheckInSessions.Add(session);
            await Db.SaveChangesAsync();

            return await Db.GuestCheckInSessions
                .Include(s => s.Booking).ThenInclude(b => b.Property)
                .Include(s => s.Booking).ThenInclude(b => b.Guest)
                .FirstAsync(s => s.Id == session.Id);
        }

        public IdentityVerificationFlowService Flow(ICheckInLegalTexts legalTexts) => new(
            Db,
            Mock.Of<IIdentityVerificationAgent>(),
            Alerts.Object,
            Mock.Of<IAccessCodeService>(),
            Mock.Of<IEmailQueue>(),
            Mock.Of<IMrzExtractionService>(),
            Mock.Of<IDocumentOcrService>(),
            new StayGuestService(Db, Mock.Of<IAlloggiatiCodeTableService>()),
            Mock.Of<IFileStorage>(),
            TestDataProtection.Shared,
            new FakeTimeProvider(Now),
            NullLogger<IdentityVerificationFlowService>.Instance, new TestCheckInAiAccess(),
            legalTexts: legalTexts);

        public async ValueTask DisposeAsync() => await Db.DisposeAsync();
    }
}
