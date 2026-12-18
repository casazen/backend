using Casazen.Core.Owners.Contracts;
using Casazen.Core.Owners.Services;

namespace Casazen.Web.Owners.DTOs;

public sealed record OwnerNetLineDto(OwnerNetLineKind Kind, string Label, decimal Amount, bool Subtotal);

public sealed record OwnerNetShareDto(Guid OwnerId, string OwnerName, decimal SharePercent, string Currency, OwnerNetStatus Status, IReadOnlyList<OwnerNetLineDto> Lines, decimal Net)
{
    public static OwnerNetShareDto From(OwnerNetShare share, Func<OwnerNetLineKind, string> label) => new(
        share.OwnerId, share.OwnerName, share.SharePercent, share.Currency, share.Status,
        share.Lines.Select(l => new OwnerNetLineDto(l.Kind, label(l.Kind), l.Amount, l.Subtotal)).ToList(), share.Net);
}

public sealed record OwnerNetPeriodDto(int Year, int Month);

public sealed record OwnerBookingNetDto(
    OwnerNetStatus Status, string Currency, OwnerNetPeriodDto Period, IReadOnlyList<OwnerNetShareDto> Owners, decimal Net, IReadOnlyList<string> Issues)
{
    public static OwnerBookingNetDto From(OwnerBookingNet net, Func<OwnerNetLineKind, string> label) => new(
        net.Status, net.Currency, new OwnerNetPeriodDto(net.Year, net.Month), net.Owners.Select(o => OwnerNetShareDto.From(o, label)).ToList(), net.Net, net.Issues);
}

public sealed record OwnerPortalBookingNetDto(OwnerNetStatus Status, string Currency, IReadOnlyList<OwnerNetLineDto> Lines, decimal Net)
{
    public static OwnerPortalBookingNetDto From(OwnerNetShare share, Func<OwnerNetLineKind, string> label) => new(
        share.Status, share.Currency, share.Lines.Select(l => new OwnerNetLineDto(l.Kind, label(l.Kind), l.Amount, l.Subtotal)).ToList(), share.Net);
}
