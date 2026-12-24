using System.ComponentModel.DataAnnotations;
using Casazen.Core.Routines.Contracts;
using Casazen.Core.Routines.Entities;
using Casazen.Core.Routines.Enums;

namespace Casazen.Web.Routines.DTOs;

public sealed class HostAutomationSettingsDto
{
    [Required]
    public bool? Enabled { get; set; }

    [Required]
    public HostAutomationMode? Mode { get; set; }

    [Required]
    public int? DaysBefore { get; set; }

    [Required]
    public BookingRequestCondition? Condition { get; set; }

    public Guid[] PropertyIds { get; set; } = [];

    public Guid[] OwnerIds { get; set; } = [];

    public HostAutomation ToSettings(Guid orgId, HostAutomationKind kind) => new()
    {
        OrgId = orgId,
        Kind = kind,
        Enabled = Enabled!.Value,
        Mode = Mode!.Value,
        DaysBefore = DaysBefore!.Value,
        Condition = Condition!.Value,
        PropertyIds = PropertyIds ?? [],
        OwnerIds = OwnerIds ?? [],
    };
}

public sealed record HostAutomationDto(
    HostAutomationKind Kind, bool Available, bool Enabled, HostAutomationMode Mode, int DaysBefore, BookingRequestCondition Condition,
    IReadOnlyList<Guid> PropertyIds, IReadOnlyList<Guid> OwnerIds)
{
    public static HostAutomationDto From(HostAutomationView view) => new(
        view.Settings.Kind, view.Available, view.Settings.Enabled, view.Settings.Mode, view.Settings.DaysBefore, view.Settings.Condition,
        view.Settings.PropertyIds, view.Settings.OwnerIds);
}

public sealed class RunHostAutomationDto
{
    [Required]
    public Guid? SubjectId { get; set; }

    public bool Send { get; set; }
}
