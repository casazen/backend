using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

public class AgentGuestErasurePostgresTests(AgentEngineFactory factory) : AgentEngineTestBase(factory)
{
    [PostgresFact]
    public async Task Erasure_EmptiesWhatTheRunsHeldAndStopsThem()
    {
        var workspace = await SeedAsync();
        var kept = await SeedAsync();
        var runId = await StartAsync(workspace, await ActiveFlowAsync(workspace, OneAgent));
        var keptRun = await StartAsync(kept, await ActiveFlowAsync(kept, OneConfirm));
        Factory.Model.WillCall(workspace.OrgId, "test.order", new { who = "Verdi", amount = 90 });
        await RunAsync(workspace, runId);
        await RunAsync(kept, keptRun);
        await Factory.WithDbAsync(async db =>
        {
            db.AgentMemories.Add(new AgentMemory
            {
                OrgId = workspace.OrgId,
                SubjectType = "booking",
                SubjectId = workspace.Booking.Id,
                Key = "arrivo",
                Value = "Arriva tardi",
                CreatedAt = Now,
                UpdatedAt = Now,
            });
            await db.SaveChangesAsync();
        });

        await EraseAsync(workspace);

        var run = await FindRunAsync(runId);
        Assert.Equal((AgentRunStatus.Cancelled, AgentReasons.SubjectGone, AgentRunState.Empty), (run.Status, run.StatusCode, run.StateJson));
        Assert.All(await StepsAsync(runId), step => Assert.True(step is { InputJson: null, OutputJson: null, DetailJson: null, EvidenceJson: null }));
        await Factory.WithDbAsync(async db =>
        {
            var wait = await db.AgentWaits.IgnoreQueryFilters().SingleAsync(w => w.RunId == runId);
            Assert.True(wait is { QuestionJson: null, ResolvedAt: not null });
            var item = await db.ApprovalQueueItems.IgnoreQueryFilters().SingleAsync(i => i.OrgId == workspace.OrgId);
            Assert.Equal((string.Empty, ApprovalStatus.Expired), (item.ContentText, item.Status));
            Assert.False(await db.AgentMemories.IgnoreQueryFilters().AnyAsync(m => m.OrgId == workspace.OrgId));
        });
        Assert.Equal(AgentRunStatus.WaitingPerson, (await FindRunAsync(keptRun)).Status);
    }

    // The booking was refused or never made: the request has no identifier of the guest, only what the person wrote.
    [PostgresTheory]
    [InlineData("Prenota per niccolo prova dal 4 al 6", false)]
    [InlineData("Prenota per Prova Niccolò, due notti", false)]
    [InlineData("Due notti per:\nNiccolò Prova", false)]
    [InlineData("Manda il codice a Niccolo.Prova@example.com", false)]
    [InlineData("Il numero è 333-000 1234", false)]
    [InlineData("Prenota per Niccolò Bianchi", true)]
    [InlineData("Manda il codice a niccolo.bianchi@example.com", true)]
    [InlineData("Il numero è 333 999 1234", true)]
    public async Task Erasure_TakesTheRequestsThatNameTheGuest(string text, bool stays)
    {
        var workspace = await SeedAsync();
        var other = await SeedAsync();
        await Factory.WithDbAsync(async db =>
        {
            foreach (var guest in await db.Guests.IgnoreQueryFilters().Where(g => g.Id == workspace.Booking.GuestId || g.Id == other.Booking.GuestId).ToListAsync())
                (guest.FirstName, guest.LastName, guest.Email, guest.PhoneNumber) = ("Niccolò", "Prova", "niccolo.prova@example.com", "+39 333 000 1234");
            foreach (var place in new[] { workspace, other })
            {
                db.AgentRequests.Add(new AgentRequest
                {
                    OrgId = place.OrgId,
                    UserId = place.OwnerId,
                    Text = "Aiutami",
                    StateJson = (AgentRequestState.StartingFrom("Aiutami").Said(AgentRequestMessage.You, text) with { Asked = 1 }).ToJson(),
                    Status = AgentRequestStatus.Done,
                    CreatedAt = Now,
                    UpdatedAt = Now,
                    ExpiresAt = Now.AddDays(7),
                });
            }

            await db.SaveChangesAsync();
        });

        await EraseAsync(workspace);

        await Factory.WithDbAsync(async db =>
        {
            Assert.Equal(stays, await db.AgentRequests.IgnoreQueryFilters().AnyAsync(request => request.OrgId == workspace.OrgId));
            Assert.True(await db.AgentRequests.IgnoreQueryFilters().AnyAsync(request => request.OrgId == other.OrgId));
        });
    }

    private Task<bool> EraseAsync(Workspace workspace) => InOrgAsync(workspace.OrgId, async services =>
    {
        var db = services.GetRequiredService<AppDbContext>();
        var guest = await db.Guests.SingleAsync(g => g.Id == workspace.Booking.GuestId);
        await ActivatorUtilities.CreateInstance<GuestDataEraser>(services).AnonymizeAsync(guest, Now, CancellationToken.None);
        await db.SaveChangesAsync();
        return true;
    });
}
