using System.ComponentModel.DataAnnotations.Schema;
using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Suppliers;

namespace Casazen.Core.Entities;

/// <summary>
/// Days the supplier does not work (SP-03, <c>api/supplier/availability/time-off</c>): holidays, a public holiday, an
/// illness. Every day from <see cref="FromDate"/> to <see cref="ToDate"/> (both included, Europe/Rome calendar days) is
/// closed to new bookings; the jobs already accepted stay.
/// </summary>
/// <remarks>
/// Keyed by the supplier org and not tenant-filtered, like <see cref="SupplierWorkingHours"/> (same reasons, same guard).
/// The <see cref="Label"/> is shown only to the supplier: it is never public.
/// </remarks>
[Table("SupplierTimeOff")]
public class SupplierTimeOff
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid OrgId { get; set; }

    public DateOnly FromDate { get; set; }

    public DateOnly ToDate { get; set; }

    public SupplierTimeOffReason Reason { get; set; } = SupplierTimeOffReason.Vacation;

    [MaxLength(SupplierAgendaLimits.LabelMaxLength)]
    public string? Label { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [ForeignKey(nameof(OrgId))]
    public SupplierProfile SupplierProfile { get; set; } = null!;
}

[Table("SupplierAvailability")]
public class SupplierAvailability
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid OrgId { get; set; }

    [Required]
    public DateOnly Date { get; set; }

    public bool Available { get; set; } = true;

    public SupplierAvailabilitySource Source { get; set; } = SupplierAvailabilitySource.Manual;

    [ForeignKey(nameof(OrgId))]
    public SupplierProfile SupplierProfile { get; set; } = null!;
}

/// <summary>
/// One band of the supplier's weekly working hours (SP-03, <c>api/supplier/availability/hours</c>): the supplier works on
/// <see cref="Weekday"/> from <see cref="StartMinute"/> to <see cref="EndMinute"/>, on the wall clock of Europe/Rome
/// (a supplier has up to three bands a day, for example morning and afternoon; a weekday with no band is a rest day).
/// </summary>
/// <remarks>
/// <para><b>Minutes, not instants.</b> The band is a wall-clock time of Rome, so it does not move when daylight saving
/// time changes: 09:00 stays 09:00. The planner turns it into UTC for each date with <c>RomeCalendar.ToUtc</c>, which
/// also decides what happens to a time that does not exist (29 March) or happens twice (25 October).</para>
/// <para><b>Tenancy.</b> Keyed by the supplier org (<see cref="OrgId"/> = <see cref="SupplierProfile.OrgId"/>), like
/// <see cref="SupplierAvailability"/> and <see cref="SupplierServiceListing"/>: it is <b>not</b> <c>ITenantOwned</c> (a
/// supplier acts as <c>User.SupplierOrgId</c> and a supplier-only account has no <c>User.OrgId</c>, so the host-org filter
/// would give it no rows). It is in the allow-list of <c>TenantQueryFilterArchitectureTests</c> and every statement
/// carries an explicit <c>OrgId</c> predicate (<c>SupplierAgendaService</c> only, <c>SupplierAgendaTenancyTests</c>).</para>
/// </remarks>
[Table("SupplierWorkingHours")]
public class SupplierWorkingHours
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid OrgId { get; set; }

    public DayOfWeek Weekday { get; set; }

    public int StartMinute { get; set; }

    public int EndMinute { get; set; }

    public int? Capacity { get; set; }

    [ForeignKey(nameof(OrgId))]
    public SupplierProfile SupplierProfile { get; set; } = null!;
}
