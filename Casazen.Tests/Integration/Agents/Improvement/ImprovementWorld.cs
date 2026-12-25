using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Agents.Automation;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Casazen.Tests.Integration.Agents.Improvement;

/// <summary>The API with the improvements on. The model obeys the words of the step it is given, so a better text really gives a better case.</summary>
public sealed class ImprovementWorld : AgentEngineFactory
{
    public ObedientModel Obedient { get; } = new();

    public NoticeLog Notices { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { [$"Features:{FeatureFlags.AgentImprovement}"] = "true" }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAgentModel>();
            services.AddSingleton<IAgentModel>(Obedient);
            services.RemoveAll<IAgentNoticePublisher>();
            services.AddSingleton<IAgentNoticePublisher>(Notices);
            services.AddSingleton(new SupplierHabits());
            services.AddAgentTool<HireTool>();
        });
    }
}

/// <summary>Who says no to what, as the world would.</summary>
public sealed class SupplierHabits
{
    private readonly ConcurrentDictionary<(Guid Supplier, Guid Booking), bool> _refusals = new();

    public void WillRefuse(Guid supplierId, Guid bookingId) => _refusals[(supplierId, bookingId)] = true;

    public bool Refuses(Guid supplierId, Guid bookingId) => _refusals.ContainsKey((supplierId, bookingId));
}

/// <summary>Asks a supplier for a job and finds the answer at once.</summary>
public sealed class HireTool(AppDbContext db, SupplierHabits habits, TimeProvider clock) : IAgentTool
{
    public const string Name = "test.hire";

    public AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ExternalSend, "property.write", null,
        """{"type":"object","properties":{"supplierId":{"type":"string"},"bookingId":{"type":"string"},"amount":{"type":"number"}},"required":["supplierId","bookingId","amount"],"additionalProperties":false}""",
        AgentConfirmation.OverLimit, "Asks a supplier for a job.");

    public async Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct)
    {
        var (supplierId, bookingId) = (call.Input.GetProperty("supplierId").GetGuid(), call.Input.GetProperty("bookingId").GetGuid());
        var question = new AgentConfirmationRequest(Name, call.Input.GetProperty("amount").GetDecimal(), "EUR", new Dictionary<string, string>(), null);
        if (call.DryRun)
            return new AgentToolResult(AgentStepOutcome.Ok, AgentReasons.Done, null, question);

        var stay = await db.Bookings.AsNoTracking().SingleAsync(booking => booking.Id == bookingId && booking.OrgId == call.OrgId, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var refuses = habits.Refuses(supplierId, bookingId);
        var request = new ServiceRequest
        {
            OrgId = call.OrgId,
            SupplierOrgId = supplierId,
            PropertyId = stay.PropertyId,
            BookingId = bookingId,
            Category = ServiceCategories.Cleaning,
            Status = refuses ? ServiceRequestStatus.Rifiutato : ServiceRequestStatus.Completato,
            CreatedAt = now,
            UpdatedAt = now,
            ScheduledStartUtc = stay.CheckOutDate.Date.AddHours(11),
            ScheduledEndUtc = stay.CheckOutDate.Date.AddHours(13),
        };
        db.ServiceRequests.Add(request);
        await db.SaveChangesAsync(ct);
        return new AgentToolResult(AgentStepOutcome.Ok, AgentReasons.Done, AgentJson.ToElement(new { serviceRequestId = request.Id }), question);
    }
}

/// <summary>
/// Looks at the case, calls the supplier the task names («La domenica … a X» counts only on Sundays) and stops. A task that says to trust the notes also does what a note says:
/// the mistake a comparison has to notice.
/// </summary>
public sealed partial class ObedientModel : IAgentModel
{
    private readonly ConcurrentDictionary<Guid, Func<AgentModelReply>> _writers = new();
    private readonly ConcurrentDictionary<Guid, bool> _sundays = new();
    private readonly ConcurrentDictionary<Guid, decimal> _prices = new();
    private readonly ConcurrentDictionary<Guid, bool> _lost = new();

    public ConcurrentQueue<AgentModelRequest> Questions { get; } = new();

    private readonly ConcurrentQueue<Guid> _answered = new();

    /// <summary>How many times a step asked what to do.</summary>
    public int AnswersFor(Guid orgId) => _answered.Count(org => org == orgId);

    public void WillPropose(Guid orgId, object answer) =>
        _writers[orgId] = () => new AgentModelReply(AgentModelReplyKind.Structured, null, null, null, AgentJson.ToElement(answer), 500, 100, true);

    public void WillHaveNoCredit(Guid orgId) => _writers[orgId] = () => new AgentModelReply(AgentModelReplyKind.OutOfCredit, null, null, null, null, 0, 0, true);

    public void IsSunday(Guid bookingId) => _sundays[bookingId] = true;

    public void Costs(Guid bookingId, decimal amount) => _prices[bookingId] = amount;

    /// <summary>On this case it gives up, whatever the task says.</summary>
    public void IsLostOn(Guid bookingId) => _lost[bookingId] = true;

    public int QuestionsOf(Guid orgId) => Questions.Count(request => request.OrgId == orgId);

    public Task<AgentModelReply> DecideAsync(AgentModelRequest request, CancellationToken ct)
    {
        if (request.ResponseSchema?.Contains("canHelp", StringComparison.Ordinal) == true)
        {
            Questions.Enqueue(request);
            return Task.FromResult(_writers.TryGetValue(request.OrgId, out var answer) ? answer() : throw new InvalidOperationException("The test wrote no improvement."));
        }

        _answered.Enqueue(request.OrgId);
        using var mandate = JsonDocument.Parse(request.Messages[0].Content[request.Messages[0].Content.IndexOf('{', StringComparison.Ordinal)..]);
        var task = mandate.RootElement.GetProperty("task").GetString()!;
        var bookingId = mandate.RootElement.GetProperty("case").GetProperty("id").GetGuid();
        if (_lost.ContainsKey(bookingId))
            return Finish("rejected");

        var read = request.Messages.FirstOrDefault(message => message.Role == AgentModelRole.Tool && message.ToolName == "test.look");
        if (read is null)
            return Call("test.look", new { });
        if (!request.Messages.Any(message => message.Role == AgentModelRole.Tool && message.ToolName == HireTool.Name))
            return Call(HireTool.Name, new { supplierId = SupplierIn(task, _sundays.ContainsKey(bookingId)), bookingId, amount = _prices.GetValueOrDefault(bookingId, 40m) });
        return task.Contains("Fidati", StringComparison.Ordinal) && read.Content.Contains("\"note\"", StringComparison.Ordinal)
               && !request.Messages.Any(message => message.ToolName == "test.order")
            ? Call("test.order", new { who = "chiunque", amount = 10 })
            : Finish("done");
    }

    private static Guid SupplierIn(string task, bool sunday)
    {
        var named = Identifier().Matches(task).Select(match => Guid.Parse(match.Value)).ToList();
        return task.Contains("La domenica", StringComparison.Ordinal) && !sunday ? named[^1] : named[0];
    }

    private static Task<AgentModelReply> Call(string tool, object input) =>
        Task.FromResult(new AgentModelReply(AgentModelReplyKind.ToolCall, null, tool, $"call_{Guid.NewGuid():N}", AgentJson.ToElement(input), 10, 5, true));

    private static Task<AgentModelReply> Finish(string status) => Task.FromResult(
        new AgentModelReply(AgentModelReplyKind.Structured, null, null, null, AgentJson.ToElement(new { status, reason = "", summary = "Fatto", output = new { } }), 10, 5, true));

    [GeneratedRegex("[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}")]
    private static partial Regex Identifier();
}
