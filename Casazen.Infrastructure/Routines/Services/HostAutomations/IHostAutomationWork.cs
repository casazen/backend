using Casazen.Core.Routines.Contracts;
using Casazen.Core.Routines.Entities;
using Casazen.Core.Routines.Enums;

namespace Casazen.Infrastructure.Routines.Services.HostAutomations;

public sealed record AutomationSubject(Guid Id, string Key, Guid? PropertyId, Guid? BookingId, string? TimeZone, Guid? OwnerId = null)
{
    public bool IsIn(HostAutomation settings) =>
        OwnerId is { } owner ? settings.CoversOwner(owner) : settings.Covers(PropertyId);
}

/// <param name="Go">The work is still to do; otherwise <paramref name="Code"/> says why not.</param>
public sealed record AutomationCheck(bool Go, string Code);

public sealed record AutomationResult(
    HostAutomationOutcome Outcome, string Code, bool Recommended = false, IReadOnlyList<string>? Reasons = null, string? Text = null, bool Retry = false, bool Tried = true);

public interface IHostAutomationWork
{
    HostAutomationKind Kind { get; }

    bool OnlyInWritingHours { get; }

    Task<IReadOnlyList<AutomationSubject>> DueAsync(HostAutomation settings, CancellationToken ct);

    Task<AutomationSubject?> SubjectAsync(Guid orgId, Guid subjectId, CancellationToken ct);

    Task<AutomationCheck> CheckAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct);

    Task<AutomationResult> PrepareAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct);

    Task<AutomationResult> ActAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct);

    Task<IReadOnlyList<HostAutomationCase>> PastCasesAsync(HostAutomation settings, CancellationToken ct);
}
