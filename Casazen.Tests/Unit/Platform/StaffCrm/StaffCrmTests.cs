using System.Reflection;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Migrations;
using Casazen.Web.Authorization;
using Casazen.Web.BackgroundJobs;
using Casazen.Web.Controllers;
using Casazen.Web.StaffCrm;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Npgsql;
using Xunit;

namespace Casazen.Tests.Unit.Platform.StaffCrm;

public class StaffCrmTests
{
    private static readonly Prospect Lead = new("A", "A & B", "IT", "Como", "a@example.org", "+390123456789",
        "+393301234567", EmailProof: "Requested demo", WhatsappProof: "Opt-in");

    [Fact]
    public void StaffOnly()
    {
        Assert.Equal(CasazenPolicies.AdminOnly, typeof(AdminStaffCrmController).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.True(Lead.Valid());
        Assert.False((Lead with { Phone = "javascript:alert(1)" }).Valid());
        Assert.Equal("A & B / Como", Lead.Render("{azienda} / {zona}"));
        Assert.False(Lead.Eligible("call"));
        Assert.False(Lead.Eligible("invite"));
        var supplier = Lead with { Supplier = true, Segment = "cleaning", ComuneCode = "013075" };
        Assert.True(supplier.Valid() && supplier.Eligible("invite"));
        Assert.False((supplier with { Blocked = true }).Eligible("invite"));
        Assert.False((supplier with { Country = "CH" }).Eligible("invite"));
        Assert.False((supplier with { Segment = "unknown" }).Valid());
        Assert.False((Lead with { Email = "new@example.org" }).ForUpdate(Lead).Eligible("email"));
        var blocked = (Lead with { Blocked = true }).ForUpdate(Lead);
        Assert.False(blocked.Eligible("whatsapp"));
        Assert.Empty(blocked.EmailProof);
    }

    [Fact]
    public async Task PostgresOutbox_ConsentIdempotencyAndOptOut()
    {
        var connection = Environment.GetEnvironmentVariable("TEST_POSTGRES_CONNECTION");
        if (string.IsNullOrEmpty(connection)) return;
        var schema = "crm_" + Guid.NewGuid().ToString("N");
        var builder = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema };
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(builder.ConnectionString).Options);
        var createSchema = "CREATE SCHEMA " + schema; // Generated GUID only, never provided by the caller.
        await db.Database.ExecuteSqlRawAsync(createSchema);
        try
        {
            var sql = new AddStaffProspects().UpOperations.OfType<SqlOperation>().Single().Sql;
            await db.Database.ExecuteSqlRawAsync(sql);
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["StaffCrm:ApiRoot"] = "https://example.org",
                ["StaffCrm:Enabled"] = "true",
                ["StaffCrm:Template"] = "demo",
                ["StaffCrm:TemplateText"] = "{azienda} {zona}"
            }).Build();
            using var services = new ServiceCollection().AddSingleton(Mock.Of<IBackgroundJobClient>()).BuildServiceProvider();
            var store = new StaffCrmStore(db, cfg,
                Options.Create(new EmailOptions { ApiKey = "test", FromAddress = "demo@example.org" }),
                Options.Create(new WhatsAppOptions { Enabled = true, PhoneNumberId = "fake", AccessToken = "test" }), services);
            var controller = new AdminStaffCrmController(db, store) { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
            var email = new Mock<IEmailService>(MockBehavior.Strict);
            email.Setup(x => x.SendEmailWithHeadersAsync(Lead.Email, "Demo Como", It.Is<string>(s => s.Contains("A &amp; B") && s.Contains("Unsubscribe")), It.IsAny<IReadOnlyDictionary<string, string>>())).ReturnsAsync(EmailSendResult.Sent());
            var wa = new Mock<IWhatsAppSender>(MockBehavior.Strict);
            wa.Setup(x => x.SendTemplateAsync(Lead.Whatsapp, "demo", "it", It.IsAny<IReadOnlyList<WhatsAppTemplateParameter>>(), default)).ReturnsAsync(new WhatsAppSendResult(true));
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE "SupplierInviteRecords" ("Id" uuid, "IsUsed" boolean, "RevokedAt" timestamptz,
                    "ExpiresAt" timestamptz, "InvitedByOrgId" uuid, "Email" text)
                """);
            var suppliers = new Mock<ISupplierService>(MockBehavior.Strict);
            var job = new StaffOutreachJob(db, store, email.Object, wa.Object, NullLogger<StaffOutreachJob>.Instance, suppliers.Object);
            var other = Lead with { Id = "B", Email = "b@example.org", Whatsapp = "" };
            Assert.Equal(2, await store.ImportAsync([Lead, other], default));
            Assert.Equal(0, await store.ImportAsync([Lead], default));
            var campaign = new Campaign(Guid.NewGuid(), "email", "Demo {zona}", "Ciao {azienda}", new() { ["A"] = 2, ["B"] = 2 });
            Assert.IsType<OkObjectResult>(await controller.Save(Lead with { Revision = 1 }, default));
            Assert.IsType<ConflictResult>(await controller.Send(campaign, default));
            Assert.IsType<OkObjectResult>(await controller.Save(other with { Revision = 1 }, default));
            Assert.IsType<OkObjectResult>(await controller.Send(campaign, default));
            await controller.Send(campaign, default);
            await controller.Send(new Campaign(Guid.NewGuid(), "whatsapp", "", "{azienda} {zona}", new() { ["A"] = 2 }), default);
            var cancelled = campaign with { Batch = Guid.NewGuid() };
            Assert.IsType<OkObjectResult>(await controller.Send(cancelled, default));
            await controller.Cancel(cancelled.Batch, default);
            var token = (await db.Database.SqlQueryRaw<Guid>("SELECT unsubscribe FROM staff_prospects WHERE id='B'").ToListAsync()).Single();
            await new StaffOptOutController(db).Stop(token, default);
            await job.ExecuteAsync(default);
            await job.ExecuteAsync(default);
            var states = await db.Database.SqlQueryRaw<string>("SELECT state FROM staff_outreach WHERE channel <> 'crm' ORDER BY state").ToListAsync();
            Assert.Equal(new[] { "accepted", "accepted", "cancelled", "cancelled", "excluded" }, states);
            Assert.Single(email.Invocations);
            Assert.Single(wa.Invocations);
            Assert.IsType<OkObjectResult>(await controller.List(default));

            var supplier = other with { Id = "S", Email = "s@example.org", Supplier = true, Segment = "cleaning", ComuneCode = "013075" };
            await store.ImportAsync([supplier], default);
            var invitation = new Campaign(Guid.NewGuid(), "invite", "", "Ciao {azienda}", new() { ["S"] = 1 });
            Assert.IsType<ConflictResult>(await controller.Send(invitation, default));
            await controller.Save(supplier with { Revision = 1 }, default);
            invitation.Recipients["S"] = 2;
            var inviteId = Guid.NewGuid();
            suppliers.Setup(x => x.CreateInviteAsync(supplier.Email, supplier.ComuneCode,
                It.Is<IEnumerable<string>>(v => v.Single() == "cleaning"), "Ciao A & B", default))
                .ReturnsAsync(new SupplierInvite(inviteId, DateTime.UtcNow.AddDays(1)));
            Assert.IsType<OkObjectResult>(await controller.Send(invitation, default));
            Assert.IsType<ConflictResult>(await controller.Send(invitation with { Batch = Guid.NewGuid() }, default));
            await job.ExecuteAsync(default);
            Assert.Single(suppliers.Invocations);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "SupplierInviteRecords" VALUES ({inviteId}, true, null, now(), null, {supplier.Email})
                """);
            var snapshot = Assert.IsType<OkObjectResult>(await controller.List(default));
            Assert.Contains("joined", System.Text.Json.JsonSerializer.Serialize(snapshot.Value));

            var bulk = Enumerable.Range(1, 500).Select(i => other with
            {
                Id = $"bulk-{i}",
                Email = $"bulk-{i}@example.org"
            }).ToArray();
            Assert.Equal(500, await store.ImportAsync(bulk, default));
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE staff_prospects SET profile=jsonb_set(profile, ARRAY['emailProof'], '"test"')
                WHERE id LIKE 'bulk-%'
                """);
            var batch = campaign with { Batch = Guid.NewGuid(), Recipients = bulk.ToDictionary(x => x.Id, _ => 1) };
            Assert.IsType<OkObjectResult>(await controller.Send(batch, default));
            Assert.IsType<OkObjectResult>(await controller.Send(batch, default));
            Assert.Equal(500, (await db.Database.SqlQueryRaw<int>(
                "SELECT count(*)::int FROM staff_outreach WHERE state='queued'").ToListAsync()).Single());
            await controller.Cancel(batch.Batch, default);
            batch.Recipients.Add("A", 2);
            Assert.IsType<BadRequestResult>(await controller.Send(batch, default));
        }
        finally
        {
            var dropSchema = "DROP SCHEMA " + schema + " CASCADE";
            await db.Database.ExecuteSqlRawAsync(dropSchema);
        }
    }
}
