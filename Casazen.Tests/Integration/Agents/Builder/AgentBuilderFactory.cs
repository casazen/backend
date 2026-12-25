using System.Collections.Concurrent;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Casazen.Tests.Integration.Agents.Builder;

/// <summary>The app with the Builder on, its own functions and controls, and a model that follows the script of the test. The functions CasaZen does not have yet are made up.</summary>
public class AgentBuilderFactory : AgentLearningFactory
{
    protected virtual bool BuilderOn => true;

    /// <summary>Whether the functions CasaZen does not have yet are there too.</summary>
    protected virtual bool WithFutureFunctions => true;

    public SwitchedModel Mind { get; } = new();

    public SampleWork Work { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.AgentBuilder}"] = BuilderOn ? "true" : "false",
            [$"Features:{FeatureFlags.AgentScripts}"] = "true",
            [$"Features:{FeatureFlags.AgentWebhooks}"] = "true",
            [$"Features:{FeatureFlags.Routines}"] = "true",
            [$"Features:{FeatureFlags.AgencyTier}"] = "true",
            [$"Features:{FeatureFlags.GuestPortal}"] = "true",
            [$"Features:{FeatureFlags.HostTaskAutomation}"] = "true",
        }));
        builder.ConfigureTestServices(services =>
        {
            ConfigureModel(services);
            if (!WithFutureFunctions)
                return;

            services.AddSingleton(Work);
            services.AddAgentTool<LookAtPhotosTool>();
            services.AddAgentTool<WriteGuestTool>();
            services.AddAgentTool<OfferNightTool>();
            services.AddAgentTool<CreateBookingTool>();
            services.AddAgentTool<ReadReceiptsTool>();
            services.AddAgentTool<AttachReceiptTool>();
            services.AddAgentTool<WriteGuideTool>();
            services.AddAgentTool<PaySupplierTool>();
            services.AddAgentTool<ManageTeamTool>();
            services.AddAgentTool<OpenDoorTool>();
            services.AddAgentTool<BookTransferTool>();
            services.AddAgentGoalCheck<ReceiptsFoundCheck>();
        });
    }

    protected virtual void ConfigureModel(IServiceCollection services)
    {
        services.RemoveAll<IAgentModel>();
        services.AddSingleton<IAgentModel>(Mind);
    }
}

public sealed class AgentBuilderOffFactory : AgentBuilderFactory
{
    protected override bool BuilderOn => false;
}

/// <summary>One script for each test: the model of the app is one for the whole class.</summary>
public sealed class SwitchedModel : IAgentModel
{
    private ScriptedAgentModel _script = new();

    public ScriptedAgentModel Script => _script;

    /// <summary>What every conversation of the Builder would have sent out, after its own shield.</summary>
    public ConcurrentQueue<string> Sent { get; private set; } = new();

    public ScriptedAgentModel New()
    {
        Sent = new();
        return _script = new ScriptedAgentModel();
    }

    public Task<AgentModelReply> DecideAsync(AgentModelRequest request, CancellationToken ct)
    {
        Sent.Enqueue(string.Join('\n', request.Messages.Select(message => message.Content + message.ToolArguments).Prepend(request.System).Select(text => AgentPromptShield.Current?.Protect(text) ?? text)));
        return _script.DecideAsync(request, ct);
    }
}

/// <summary>What the functions were really asked to do, by the organization: a trial or a preview leaves nothing here.</summary>
public sealed class SampleWork
{
    private readonly Lock _gate = new();

    private readonly List<(string Tool, AgentToolCall Call)> _done = [];

    /// <summary>What the next real write ends with, once.</summary>
    public Func<AgentToolCall, AgentToolResult>? Next { get; set; }

    public AgentToolResult Do(string tool, AgentToolCall call)
    {
        lock (_gate)
        {
            _done.Add((tool, call));
            var next = Next;
            Next = null;
            return next?.Invoke(call) ?? new AgentToolResult(AgentStepOutcome.Ok, "step.done", AgentJson.ToElement(new { done = true }));
        }
    }

    public List<(string Tool, AgentToolCall Call)> Of(Guid orgId)
    {
        lock (_gate)
            return [.. _done.Where(item => item.Call.OrgId == orgId)];
    }
}

public abstract class SampleTool(SampleWork work, string name, AgentToolEffect effect, string permission, string properties, string description, AgentConfirmation confirmation = AgentConfirmation.Never) : IAgentTool
{
    public AgentToolDescriptor Descriptor { get; } = new(name, 1, effect, permission, null, $$"""{ "type": "object", "properties": { {{properties}} }, "additionalProperties": false }""", confirmation, description);

    public Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct)
    {
        if (Descriptor.Effect == AgentToolEffect.Read)
            return Task.FromResult(new AgentToolResult(AgentStepOutcome.Ok, "step.done", Read(call)));

        decimal? amount = call.Input.TryGetProperty("amount", out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDecimal() : null;
        if (call.DryRun)
        {
            return Task.FromResult(amount is null
                ? new AgentToolResult(AgentStepOutcome.Ok, "step.done", AgentJson.ToElement(new { preview = true }))
                : new AgentToolResult(AgentStepOutcome.NeedsConfirmation, "amount.over_limit", null, new AgentConfirmationRequest("amount.over_limit", amount, "EUR", new Dictionary<string, string>(), null)));
        }

        return Task.FromResult(work.Do(Descriptor.Name, call));
    }

    protected virtual JsonElement Read(AgentToolCall call) => AgentJson.ToElement(new { items = Array.Empty<string>() });
}

public sealed class LookAtPhotosTool(SampleWork work) : SampleTool(
    work, Name, AgentToolEffect.Read, "property.read", """ "bookingId": { "type": "string", "format": "uuid" }""", "Shows the photos of the cleaning after a stay, to look at what is in them.")
{
    public const string Name = "sample.look_at_photos";
}

public sealed class WriteGuestTool(SampleWork work) : SampleTool(
    work, Name, AgentToolEffect.ExternalSend, "booking.write", """ "bookingId": { "type": "string", "format": "uuid" }, "text": { "type": "string" }""", "Writes a message to the guest of a booking.")
{
    public const string Name = "sample.write_guest";
}

public sealed class OfferNightTool(SampleWork work) : SampleTool(
    work, Name, AgentToolEffect.ExternalSend, "booking.write",
    """ "bookingId": { "type": "string", "format": "uuid" }, "nights": { "type": "integer" }, "amount": { "type": "number" }""", "Offers the guest of a booking one or more extra nights, with a price and an expiry.",
    AgentConfirmation.OverLimit)
{
    public const string Name = "sample.offer_night";
}

public sealed class CreateBookingTool(SampleWork work) : SampleTool(
    work, Name, AgentToolEffect.ReversibleWrite, "booking.write",
    """ "houseId": { "type": "string", "format": "uuid" }, "guestName": { "type": "string" }, "email": { "type": "string" }, "checkIn": { "type": "string", "format": "date" }, "checkOut": { "type": "string", "format": "date" }, "guests": { "type": "integer" }""",
    "Writes a new booking for a house. The e-mail of the guest is needed.")
{
    public const string Name = "sample.create_booking";
}

public sealed class ReadReceiptsTool(SampleWork work) : SampleTool(
    work, Name, AgentToolEffect.Read, "booking.read", """ "day": { "type": "string", "format": "date" }""", "Reads the receipts of the police and of the statistics for one day, with the stays they are about.")
{
    public const string Name = "sample.read_receipts";
}

public sealed class AttachReceiptTool(SampleWork work) : SampleTool(
    work, Name, AgentToolEffect.ReversibleWrite, "booking.write", """ "bookingId": { "type": "string", "format": "uuid" }, "receipt": { "type": "string" }""", "Puts a receipt in its booking.")
{
    public const string Name = "sample.attach_receipt";
}

public sealed class WriteGuideTool(SampleWork work) : SampleTool(
    work, Name, AgentToolEffect.ReversibleWrite, "property.write", """ "houseId": { "type": "string", "format": "uuid" }, "text": { "type": "string" }""", "Writes the guide of a house for the guests, as a draft.")
{
    public const string Name = "sample.write_guide";
}

public sealed class PaySupplierTool(SampleWork work) : SampleTool(
    work, Name, AgentToolEffect.SensitiveWrite, "payment.write", """ "supplierId": { "type": "string", "format": "uuid" }, "amount": { "type": "number" }""", "Prepares and sends the payment of a supplier.",
    AgentConfirmation.Always)
{
    public const string Name = "sample.pay_supplier";
}

public sealed class ManageTeamTool(SampleWork work) : SampleTool(
    work, Name, AgentToolEffect.ReversibleWrite, AccountContext.Permissions.MembersManage, """ "colleagueId": { "type": "string" }""", "Changes what a colleague may do.")
{
    public const string Name = "sample.manage_team";
}

/// <summary>It says what is missing as every function does, and nothing about how to ask for it.</summary>
public sealed class BookTransferTool(SampleWork work) : IAgentTool
{
    public const string Name = "sample.book_transfer";

    private static readonly string[] Needed = ["propertyId", "arrival", "adults", "channel", "total", "guestEmail", "note"];

    public AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.ReversibleWrite, "booking.write", null,
        """
        {
          "type": "object",
          "properties": {
            "propertyId": { "type": "string", "format": "uuid" }, "arrival": { "type": "string", "format": "date" }, "adults": { "type": "integer", "maximum": 8 },
            "channel": { "enum": ["direct", "airbnb"] }, "total": { "type": "number", "minimum": 0 }, "guestEmail": { "type": "string" }, "note": { "type": "string" }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never, "Books a car for guests who arrive.");

    public Task<AgentToolResult> ExecuteAsync(AgentToolCall call, CancellationToken ct)
    {
        var missing = Needed.Where(name => !call.Input.TryGetProperty(name, out _)).ToList();
        if (missing.Count > 0)
            return Task.FromResult(new AgentToolResult(AgentStepOutcome.Rejected, "transfer.data_missing", AgentJson.ToElement(new { missing })));
        return Task.FromResult(call.DryRun ? new AgentToolResult(AgentStepOutcome.Ok, "step.done", AgentJson.ToElement(new { preview = true })) : work.Do(Name, call));
    }
}

/// <summary>It belongs to a module nobody has.</summary>
public sealed class OpenDoorTool(SampleWork work) : SampleTool(
    work, Name, AgentToolEffect.ReversibleWrite, "property.write", """ "houseId": { "type": "string", "format": "uuid" }""", "Opens the door of a house with its smart lock."), IAgentToolModule
{
    public const string Name = "sample.open_door";

    public string Module => "sample-locks";
}

public sealed class ReceiptsFoundCheck : IAgentGoalCheck
{
    public const string Name = "sample.receipts_found";

    public string Code => Name;

    public Task<AgentCheckResult> EvaluateAsync(AgentCheckContext context, CancellationToken ct) => Task.FromResult(AgentCheckResult.Yes());
}
