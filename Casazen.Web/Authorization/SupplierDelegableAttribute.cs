namespace Casazen.Web.Authorization;

/// <summary>
/// A supplier route that an agency admin may call for one of its trusted suppliers (<c>X-Casazen-Delegated-Supplier</c>). Every
/// other supplier route refuses the header: the allowlist is closed, so a new route stays the supplier's own until it is marked.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true)]
public sealed class SupplierDelegableAttribute : Attribute
{
    /// <summary>Require the route id to belong to both the granting supplier and the acting agency.</summary>
    public bool AgencyRequest { get; set; }
}
