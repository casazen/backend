using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services.Improvement;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Integration.ServiceRequests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Improvement;

/// <summary>A flow that looks for who cleans, its finished cases and the nights that look at them.</summary>
public abstract class ImprovementTestBase(ImprovementWorld world) : AgentEngineTestBase(world)
{
    protected ImprovementWorld World { get; } = world;

    protected const string Manager = "PropertyOwner,PropertyManager";
    protected const string Improvements = "/api/agents/improvements";

    protected sealed record Case(Workspace Workspace, Guid Anna, Guid Marco, Guid FlowId);

    protected HttpClient Client(string userId) => Factory.CreateAuthenticatedClient(userId, Manager);

    protected DateTime NextThursday => Enumerable.Range(1, 7).Select(day => Now.Date.AddDays(day)).First(day => day.DayOfWeek == DayOfWeek.Thursday);

    protected static string TaskOf(Guid anna) => $"Trova chi pulisce la casa. Chiedi prima a Anna ({anna}).";

    protected async Task<Case> OpenAsync(string? task = null, Func<Guid, Guid, string>? words = null)
    {
        var workspace = await SeedAsync();
        var (anna, marco) = (await SupplierAsync(workspace, "Anna"), await SupplierAsync(workspace, "Marco"));
        var definition = $$"""
            {
              "schema": 2,
              "goal": { "text": "La casa è pulita", "checks": ["steps.completed"] },
              "triggers": [{ "kind": "event", "event": "checkoutOccurred" }],
              "steps": [{ "key": "lavoro", "kind": "agent", "agentName": "Pulizie", "message": "{{task ?? words?.Invoke(anna, marco) ?? TaskOf(anna)}}", "tools": ["test.look", "test.hire", "test.order"] }],
              "loop": { "kind": "delegated", "maxAiDecisions": 10, "maxRevisions": 1, "onTransientError": "retryOnce", "onFailure": "handOver" },
              "limits": { "maxSteps": 12, "maxTokens": 60000, "maxAmount": 60, "currency": "EUR" },
              "ask": ["amount.over_limit"]
            }
            """;
        return new Case(workspace, anna, marco, await ActiveFlowAsync(workspace, definition, name: "Pulizie"));
    }

    protected async Task<Guid> SupplierAsync(Workspace workspace, string name)
    {
        var (_, supplierId) = await SupplierCatalogTestData.SeedSupplierAsync(Factory);
        await Factory.WithDbAsync(async db =>
        {
            db.TrustedSuppliers.Add(ServiceRequestWorlds.Invited(workspace.OrgId, supplierId));
            (await db.SupplierProfiles.IgnoreQueryFilters().SingleAsync(profile => profile.OrgId == supplierId)).LegalName = name;
            await db.SaveChangesAsync();
        });
        return supplierId;
    }

    /// <summary>Stays that end on a Sunday, or on a Wednesday, one a week.</summary>
    protected async Task<IReadOnlyList<Booking>> StaysAsync(Case at, int count, bool sunday, int firstWeek = 1)
    {
        var stays = new List<Booking>();
        for (var week = firstWeek; week < firstWeek + count; week++)
        {
            var stay = await Factory.SeedBookingAsync(at.Workspace.Property, NextThursday.AddDays((7 * week) + (sunday ? 0 : 3)));
            Assert.Equal(sunday ? DayOfWeek.Sunday : DayOfWeek.Wednesday, stay.CheckOutDate.DayOfWeek);
            if (sunday)
                World.Obedient.IsSunday(stay.Id);
            stays.Add(stay);
        }

        return stays;
    }

    protected async Task<AgentRun> RunCaseAsync(Case at, Booking stay)
    {
        var workspace = at.Workspace with { Booking = stay };
        return await RunAsync(workspace, await StartAsync(workspace, at.FlowId));
    }

    protected Task NightAsync(Guid orgId) => JobAsync(job => job.ImproveAsync(orgId, CancellationToken.None));

    protected Task ObserveAsync(Guid orgId) => JobAsync(job => job.ObserveOrgAsync(orgId, CancellationToken.None));

    protected async Task JobAsync(Func<AgentImprovementJob, Task> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<AgentImprovementJob>());
    }

    protected async Task<List<T>> RowsAsync<T>(Func<AppDbContext, IQueryable<T>> of)
    {
        List<T> rows = [];
        await Factory.WithDbAsync(async db => rows = await of(db).ToListAsync());
        return rows;
    }

    protected Task<List<AgentCandidate>> CandidatesAsync(Guid orgId) => RowsAsync(db => db.AgentCandidates.IgnoreQueryFilters().AsNoTracking().Where(row => row.OrgId == orgId).OrderBy(row => row.CreatedAt));

    protected async Task<AgentFlow> FlowAsync(Case at) => (await RowsAsync(db => db.AgentFlows.IgnoreQueryFilters().AsNoTracking().Where(row => row.Id == at.FlowId)))[0];

    protected static async Task ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code) =>
        Assert.Equal(code, (await ReadAsync(response, status)).GetProperty("code").GetString());
}
