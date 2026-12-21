using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Octorate;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

public class CalendarChangeRunnerTests
{
    private static readonly Guid OrgA = Guid.Parse("3d5f7a91-2c4e-4b6d-8f1a-0c2e4a6b8d01");
    private static readonly Guid OrgB = Guid.Parse("3d5f7a91-2c4e-4b6d-8f1a-0c2e4a6b8d02");
    private static readonly DateTimeOffset Now = new(2026, 10, 9, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task RunDue_RunsTheProcessesThatAreDue_OldestFirst_OneOrgAtATime_AndLeavesTheOthersAlone()
    {
        var h = new Runner();
        var a1 = await h.SeedAsync(OrgA, CalendarChangeState.Queued, due: -30, CalendarChunkState.Pending);
        var b1 = await h.SeedAsync(OrgB, CalendarChangeState.Sending, due: -20, CalendarChunkState.Accepted, CalendarChunkState.Pending);
        var a2 = await h.SeedAsync(OrgA, CalendarChangeState.Queued, due: -10, CalendarChunkState.Pending);
        await h.SeedAsync(OrgA, CalendarChangeState.Queued, due: 5, CalendarChunkState.Pending);
        await h.SeedAsync(OrgA, CalendarChangeState.Failed, due: -10, CalendarChunkState.Failed);
        await h.SeedAsync(OrgA, CalendarChangeState.Queued, due: null, CalendarChunkState.Pending);
        var ran = new List<Guid>();
        h.Push.Setup(p => p.RunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).Callback<Guid, CancellationToken>((id, _) => ran.Add(id)).Returns(Task.CompletedTask);

        var count = await h.Service().RunDueAsync();

        Assert.Equal(3, count);
        Assert.Equal([a1, a2, b1], ran);
    }

    [Fact]
    public async Task RunDue_TakesAtMostTheBatchOfAnOrg_TheRestWaitsForTheNextRun_AndNothingRunsWhileTheConnectorIsOff()
    {
        var h = new Runner();
        var ids = new List<Guid>();
        for (var i = 0; i < CalendarChangeRunner.PerOrgBatch + 3; i++)
            ids.Add(await h.SeedAsync(OrgA, CalendarChangeState.Queued, due: -100 + i, CalendarChunkState.Pending));

        var ran = new List<Guid>();
        h.Push.Setup(p => p.RunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).Callback<Guid, CancellationToken>((id, _) => ran.Add(id)).Returns(Task.CompletedTask);

        Assert.Equal(CalendarChangeRunner.PerOrgBatch, await h.Service().RunDueAsync());
        Assert.Equal(ids.Take(CalendarChangeRunner.PerOrgBatch), ran);

        var off = new Runner(connector: false);
        await off.SeedAsync(OrgA, CalendarChangeState.Queued, due: -10, CalendarChunkState.Pending);
        Assert.Equal(0, await off.Service().RunDueAsync());
        off.Push.Verify(p => p.RunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunDue_AProcessThatFails_DoesNotStopTheOthers_AndTheFailureIsRaisedAtTheEnd()
    {
        var h = new Runner();
        var broken = await h.SeedAsync(OrgA, CalendarChangeState.Queued, due: -20, CalendarChunkState.Pending);
        var fine = await h.SeedAsync(OrgB, CalendarChangeState.Queued, due: -10, CalendarChunkState.Pending);
        var ran = new List<Guid>();
        h.Push.Setup(p => p.RunAsync(broken, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("a bug"));
        h.Push.Setup(p => p.RunAsync(fine, It.IsAny<CancellationToken>())).Callback<Guid, CancellationToken>((id, _) => ran.Add(id)).Returns(Task.CompletedTask);

        var ex = await Assert.ThrowsAsync<AggregateException>(() => h.Service().RunDueAsync());

        Assert.IsType<InvalidOperationException>(Assert.Single(ex.InnerExceptions));
        Assert.Equal([fine], ran);
    }

    [Fact]
    public async Task RunDue_AProcessTheChannelManagerAccepted_IsDone_AndIsNotRunAgain()
    {
        var h = new Runner();
        await h.SeedAsync(OrgA, CalendarChangeState.Sent, due: -10, CalendarChunkState.Accepted);
        await h.SeedAsync(OrgA, CalendarChangeState.Confirmed, due: -10, CalendarChunkState.Confirmed);
        await h.SeedAsync(OrgA, CalendarChangeState.PartiallySent, due: -10, CalendarChunkState.Accepted, CalendarChunkState.Failed);

        Assert.Equal(0, await h.Service().RunDueAsync());
        h.Push.Verify(p => p.RunAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Retry_SendsAgainWhatFailed_ThePartlySentProcessKeepsItsAcceptedChunks_AndARunIsEnqueued()
    {
        var h = new Runner();
        var failed = await h.SeedAsync(OrgA, CalendarChangeState.Failed, due: null, CalendarChunkState.Failed);
        var partly = await h.SeedAsync(OrgA, CalendarChangeState.PartiallySent, due: null, CalendarChunkState.Accepted, CalendarChunkState.Failed);

        Assert.Equal(CalendarChangeState.Queued, await h.Service().RetryAsync(failed));
        Assert.Equal(CalendarChangeState.Sending, await h.Service().RetryAsync(partly));

        var (process, chunks) = await h.ReadAsync(failed);
        var chunk = Assert.Single(chunks);
        Assert.Equal((CalendarChunkState.Pending, 0, (string?)null), (chunk.State, chunk.Attempts, chunk.ErrorCode));
        Assert.Equal((CalendarChangeState.Queued, (string?)null, (DateTime?)null, (DateTime?)Now.UtcDateTime), (process.State, process.ErrorCode, process.FinishedAt, process.NextAttemptAt));
        var (partlyProcess, partlyChunks) = await h.ReadAsync(partly);
        Assert.Equal([CalendarChunkState.Pending, CalendarChunkState.Accepted], partlyChunks.Select(c => c.State).Order());
        Assert.Equal(CalendarChangeState.Sending, partlyProcess.State);
        h.Jobs.Verify(
            j => j.Create(
                It.Is<Job>(job => job.Type == typeof(CalendarChangeProcessJob) && job.Method.Name == nameof(CalendarChangeProcessJob.RunAsync)),
                It.IsAny<IState>()),
            Times.Exactly(2));
    }

    [Theory]
    [InlineData(CalendarChangeState.Applied)]
    [InlineData(CalendarChangeState.Queued)]
    [InlineData(CalendarChangeState.Sending)]
    [InlineData(CalendarChangeState.Sent)]
    [InlineData(CalendarChangeState.Confirmed)]
    public async Task Retry_OnlyAFailedOrPartlySentProcessCanBeSentAgain_AnyOtherIsAConflict_AndAnUnknownOneIsNotFound(CalendarChangeState state)
    {
        var h = new Runner();
        var id = await h.SeedAsync(OrgA, state, due: null, CalendarChunkState.Pending);

        var conflict = await Assert.ThrowsAsync<DomainConflictException>(() => h.Service().RetryAsync(id));
        await Assert.ThrowsAsync<NotFoundException>(() => h.Service().RetryAsync(Guid.NewGuid()));

        Assert.Equal("calendar_change_not_retryable", conflict.Code);
        Assert.Equal(CalendarChunkState.Pending, (await h.ReadAsync(id)).Chunks.Single().State);
        h.Jobs.VerifyNoOtherCalls();
    }

    private sealed class Runner
    {
        private readonly string _database = $"calendar-runner-{Guid.NewGuid():N}";
        private readonly bool _connector;

        public Runner(bool connector = true)
        {
            _connector = connector;
            Db = NewDb();
        }

        public AppDbContext Db { get; }

        public Mock<ICalendarPushService> Push { get; } = new();

        public Mock<IBackgroundJobClient> Jobs { get; } = new();

        public AppDbContext NewDb() =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_database).Options, NullTenantContext.Instance);

        public CalendarChangeRunner Service(DateTimeOffset? at = null)
        {
            var flags = new Mock<IFeatureFlags>();
            flags.Setup(f => f.IsEnabled(FeatureFlags.OctorateConnector)).Returns(_connector);
            return new CalendarChangeRunner(
                Db,
                Push.Object,
                flags.Object,
                new FixedTimeProvider(at ?? Now),
                NullLogger<CalendarChangeRunner>.Instance,
                Jobs.Object);
        }

        public async Task<Guid> SeedAsync(
            Guid orgId,
            CalendarChangeState state,
            int? due,
            params CalendarChunkState[] all)
        {
            var propertyId = Guid.NewGuid();
            var process = new CalendarChangeProcess
            {
                OrgId = orgId,
                Kind = CalendarChangeKind.Block,
                State = state,
                PropertyCount = 1,
                DayCount = 3,
                CreatedAt = Now.UtcDateTime.AddMinutes(-40),
                StartedAt = Now.UtcDateTime,
                NextAttemptAt = due is null ? null : Now.UtcDateTime.AddMinutes(due.Value),
                SummaryJson = CalendarChangeSummary.Build([new CalendarWindow(propertyId, new DateOnly(2026, 10, 10), new DateOnly(2026, 10, 12))], null),
            };
            await using var db = NewDb();
            db.CalendarChangeProcesses.Add(process);
            for (var i = 0; i < all.Length; i++)
            {
                db.CalendarChangeChunks.Add(new CalendarChangeChunk
                {
                    OrgId = orgId,
                    ProcessId = process.Id,
                    PropertyId = propertyId,
                    FromDate = new DateOnly(2026, 10, 10).AddDays(i * 3),
                    ToDate = new DateOnly(2026, 10, 12).AddDays(i * 3),
                    State = all[i],
                    OctorateProcessId = all[i] is CalendarChunkState.Accepted or CalendarChunkState.Confirmed ? "100" : null,
                    ErrorCode = all[i] == CalendarChunkState.Failed ? "octorate_unavailable" : null,
                    Attempts = all[i] == CalendarChunkState.Failed ? 5 : 1,
                });
            }

            await db.SaveChangesAsync();
            return process.Id;
        }

        public async Task<(CalendarChangeProcess Process, List<CalendarChangeChunk> Chunks)> ReadAsync(Guid id)
        {
            await using var db = NewDb();
            return (
                await db.CalendarChangeProcesses.AsNoTracking().SingleAsync(p => p.Id == id),
                await db.CalendarChangeChunks.AsNoTracking().Where(c => c.ProcessId == id).OrderBy(c => c.FromDate).ToListAsync());
        }
    }
}
