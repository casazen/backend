using Casazen.Core.Entities;
using Casazen.Core.Suppliers;

namespace Casazen.Core.Services;

/// <summary>
/// Decides which supplier profiles operate in a comune (SU-04, A4-12). A supplier covers the comuni it chose from the
/// official list (<see cref="SupplierProfile.ComuneIstatCodesJson"/>) and those it wrote as free text before
/// (<see cref="SupplierProfile.ComuniJson"/>: an ISTAT code, a cadastral code such as <c>H501</c>, a name), the latter resolved
/// against the list. The match is by ISTAT code; only when the comune or a written entry cannot be resolved (list not imported,
/// an unknown or ambiguous name) does it fall back to the written name, as before. With <c>Features:SupplierCoverageAreas</c> on, a
/// supplier also covers every comune of the regions it declared and every place within the radius it declared around a comune,
/// measured from the centre of that comune to the house when the host placed it, to the centre of the house's comune otherwise.
/// </summary>
public interface ISupplierComuneMatcher
{
    Task<IReadOnlyList<SupplierProfile>> FilterAsync(
        IReadOnlyCollection<SupplierProfile> suppliers,
        ComuneTarget target,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SupplierProfile>> FilterAnyAsync(
        IReadOnlyCollection<SupplierProfile> suppliers,
        IReadOnlyCollection<ComuneTarget> targets,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<Guid, double>> MatchingDistancesAsync(
        IReadOnlyCollection<SupplierProfile> suppliers, IReadOnlyCollection<ComuneTarget> targets, CancellationToken cancellationToken = default);

    Task<bool> CoversAsync(SupplierProfile supplier, ComuneTarget target, CancellationToken cancellationToken = default);
}
