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

        await InOrgAsync(workspace.OrgId, async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            var guest = await db.Guests.SingleAsync(g => g.Id == workspace.Booking.GuestId);
            await ActivatorUtilities.CreateInstance<GuestDataEraser>(services).AnonymizeAsync(guest, Now, CancellationToken.None);
            await db.SaveChangesAsync();
            return true;
        });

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
}
