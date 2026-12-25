using System.Net.Http.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Tests.Integration.Platform.Telemetry;
using Casazen.Tests.Integration.Postgres;
using Casazen.Web.Platform.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Portals;

/// <summary>What is told outside of the work on a site: which site, which part of the work, how it ended and why. Read from the wire, with the browser and the site at work.</summary>
public class PortalTracesPostgresTests(PortalWorld world) : PortalTestBase(world)
{
    private const string WorkSpan = "agent.portal.work";
    private const string AccessSpan = "agent.portal.access";
    private const string CodeSpan = "agent.portal.code";
    private const string CheckSpan = "agent.portal.check";
    private const string AssistedSpan = "agent.portal.assisted";

    [PostgresFact]
    public async Task Filing_IsTracedFromTheStepToTheSite()
    {
        var workspace = await SeedHouseAsync();
        var id = await ConnectAsync(workspace);

        var runId = await StartFilingAsync(workspace);
        Assert.Equal(AgentRunStatus.WaitingPerson, (await RunAsync(workspace, runId)).Status);
        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve);
        var run = await RunAsync(workspace, runId);
        Assert.True(run.Status == AgentRunStatus.Done, $"{run.Status} {run.StatusCode}");

        var spans = Sent();
        var work = Assert.Single(spans, span => span.Name == WorkSpan && span[AgentTelemetryNames.Run] == runId.ToString());
        Assert.Equal(
            (FakePortalCards.Key, FakePortalCards.Submit, "ok", PortalReasons.Submitted),
            (work[AgentTelemetryNames.Portal], work[AgentTelemetryNames.PortalOperation], work[AgentTelemetryNames.Outcome], work[AgentTelemetryNames.Reason]));
        Assert.True(int.Parse(work[AgentTelemetryNames.Calls]!, System.Globalization.CultureInfo.InvariantCulture) > 1);
        var tool = Assert.Single(spans, span => span.SpanId == work.ParentId);
        Assert.Equal((AgentTelemetry.Tool, "portal.submit"), (tool.Name, tool[AgentTelemetryNames.Tool]));
        Assert.Equal(AgentTelemetry.Step, Assert.Single(spans, span => span.SpanId == tool.ParentId).Name);
        var access = Assert.Single(spans, span => span.Name == AccessSpan && span.ParentId == work.SpanId);
        Assert.Equal(("ok", PortalReasons.SessionReused), (access[AgentTelemetryNames.Outcome], access[AgentTelemetryNames.Reason]));
        Assert.Contains((await StepsAsync(runId)).Where(step => step.Kind == AgentStepKind.Browser), step => step.TraceId == work.TraceId);

        // The check of the connection has no flow and no person behind it: it is a trace of its own.
        var check = Assert.Single(spans, span => span.Name == CheckSpan && span[AgentTelemetryNames.Org] == workspace.OrgId.ToString());
        Assert.Equal((string.Empty, "ok", PortalReasons.ReadDone), (check.ParentId, check[AgentTelemetryNames.Outcome], check[AgentTelemetryNames.Reason]));

        AssertMeasured("work", "ok", PortalReasons.Submitted);
        AssertMeasured("access", "ok", PortalReasons.SignedIn);
        NothingOfTheSiteLeft(workspace.Property.Name, workspace.OwnerId, Portal.OpenSessions.Single());
        await AssertNothingLeakedAsync(workspace, id, FakePortal.User, FakePortal.Password);
    }

    [PostgresFact]
    public async Task Filing_ApprovedByAPerson_IsNotAnActionOutOfTheLimits()
    {
        var workspace = await SeedHouseAsync();
        await ConnectAsync(workspace);
        var runId = await StartFilingAsync(workspace);
        await RunAsync(workspace, runId);
        Factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await AnswerAsync(workspace, runId, AgentAnswerOptions.Approve);
        Factory.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(AgentRunStatus.Done, (await RunAsync(workspace, runId)).Status);

        await using (var scope = Factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentWriteAudit>().RunAsync(CancellationToken.None, TimeSpan.Zero);

        await Factory.WithDbAsync(async db =>
        {
            var filed = await db.AgentToolExecutions.IgnoreQueryFilters().AsNoTracking().SingleAsync(row => row.RunId == runId && row.Tool == "portal.submit");
            Assert.Equal((true, null), (filed.AuditedAt is not null, filed.Violation));
        });
    }

    [PostgresFact]
    public async Task Refusal_IsToldWithItsReasonAndWithoutThePassword()
    {
        const string Wrong = "una-password-sbagliata";
        var workspace = await SeedHouseAsync();
        var id = await CreateAsync(workspace, Password(Wrong));
        await World.RunJobsAsync();

        var access = Assert.Single(Sent(), span => span.Name == AccessSpan && span[AgentTelemetryNames.Org] == workspace.OrgId.ToString());

        Assert.Equal(("rejected", PortalReasons.PasswordRejected), (access[AgentTelemetryNames.Outcome], access[AgentTelemetryNames.Reason]));
        AssertMeasured("access", "rejected", PortalReasons.PasswordRejected);
        AssertMeasured("check", "rejected", PortalReasons.PasswordRejected);
        NothingOfTheSiteLeft(workspace.Property.Name, workspace.OwnerId);
        await AssertNothingLeakedAsync(workspace, id, FakePortal.User, Wrong);
    }

    [PostgresFact]
    public async Task Code_IsToldAsTypedAndNeverAsWritten()
    {
        var workspace = await SeedHouseAsync();
        World.HasMailbox = false;
        Portal.Code = "739164";
        var id = await CreateAsync(workspace, WithCode("otpEmail"));
        await World.RunJobsAsync();
        await ReadAsync(await Client(workspace.OwnerId).PostAsJsonAsync($"{Route}/{id}/code", new { code = "739164" }));
        await World.RunJobsAsync();

        var mine = Sent().Where(span => span[AgentTelemetryNames.Org] == workspace.OrgId.ToString()).ToList();

        Assert.Contains(mine, span => span.Name == AccessSpan && (span[AgentTelemetryNames.Outcome], span[AgentTelemetryNames.Reason]) == ("needsPerson", PortalReasons.CodeNeeded));
        Assert.Contains(mine, span => span.Name == CodeSpan && (span[AgentTelemetryNames.Outcome], span[AgentTelemetryNames.Reason]) == ("ok", PortalReasons.SignedIn));
        AssertMeasured("code", "ok", PortalReasons.SignedIn);
        NothingOfTheSiteLeft(workspace.Property.Name, workspace.OwnerId);
        await AssertNothingLeakedAsync(workspace, id, "739164", FakePortal.Password);
    }

    [PostgresFact]
    public async Task BrowserThatIsNotThere_IsAFailureWithItsReason()
    {
        var workspace = await SeedHouseAsync();
        await ConnectAsync(workspace);
        World.HasBrowser = false;

        var runId = await StartOnAsync(workspace, FakePortalCards.Read);
        await RunAsync(workspace, runId);

        var work = Sent().First(span => span.Name == WorkSpan && span[AgentTelemetryNames.Run] == runId.ToString());
        Assert.Equal(("failed", PortalReasons.BrowserUnavailable), (work[AgentTelemetryNames.Outcome], work[AgentTelemetryNames.Reason]));
        AssertMeasured("work", "failed", PortalReasons.BrowserUnavailable);
    }

    [PostgresFact]
    public async Task AccessOfAPerson_IsToldWithoutThePerson()
    {
        var workspace = await SeedHouseAsync();
        var id = await CreateAsync(workspace, Assisted());

        await Client(workspace.OwnerId).PostAsJsonAsync($"{Route}/{id}/assisted-session", new { width = 1280, height = 800 });

        var assisted = Assert.Single(Sent(), span => span.Name == AssistedSpan && span[AgentTelemetryNames.Org] == workspace.OrgId.ToString());
        Assert.Equal(("needsPerson", PortalReasons.AccessNeeded), (assisted[AgentTelemetryNames.Outcome], assisted[AgentTelemetryNames.Reason]));
        NothingOfTheSiteLeft(workspace.Property.Name, workspace.OwnerId);
    }

    private async Task<Guid> StartFilingAsync(Workspace workspace)
    {
        World.Model.WillFinish(workspace.OrgId, output: new { period = "2026-11", amount = "42.50" });
        return await StartAsync(workspace, await ActiveFlowAsync(workspace, SubmitWithAmount));
    }

    private IReadOnlyList<OtlpSpan> Sent()
    {
        World.Flush();
        return World.Collector.Spans;
    }

    private void AssertMeasured(string part, string outcome, string reason)
    {
        var points = World.Collector.Points;
        Assert.Contains(points, point => point.Metric == AgentMetrics.PortalWork && point.Value > 0
            && point.Attributes[AgentTelemetryNames.Portal] == FakePortalCards.Key && point.Attributes[AgentTelemetryNames.PortalPart] == part
            && point.Attributes[AgentTelemetryNames.Outcome] == outcome && point.Attributes[AgentTelemetryNames.Reason] == reason);
        Assert.Contains(points, point => point.Metric == AgentMetrics.PortalDuration && point.Attributes[AgentTelemetryNames.PortalPart] == part);
        Assert.All(points, point => Assert.Empty(point.Attributes.Keys.Except(TelemetryMetricViews.Labels).Except(["otel.metric.overflow"])));
    }

    // Not even where the site and the browser are: the address of a page can hold a token, the one of an action the name of an open session.
    private void NothingOfTheSiteLeft(params string[] others)
    {
        var sent = World.Collector.Everything;
        Assert.NotEmpty(sent);
        Assert.All(
            others.Concat([FakePortal.Host, FakePortal.ProviderHost, FakePortal.User, "127.0.0.1", "ospite.prova", "RSSMRA80A01H501U"]),
            word => Assert.DoesNotContain(word, sent, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotMatch("sessions/[0-9A-Za-z_-]{8}", sent);
        Assert.All(World.Collector.Spans, span => Assert.Empty(span.Attributes.Keys.Except(TelemetryAttributes.OfSpans)));
        Assert.All(World.Collector.Spans, span => Assert.Equal((0, string.Empty), (span.Events, span.StatusMessage)));
    }
}
