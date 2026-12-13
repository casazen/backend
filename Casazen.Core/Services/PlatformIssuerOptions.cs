namespace Casazen.Core.Services;

/// <summary>CasaZen's own Italian legal identity. Independent of a tenant and its fiscal add-on.</summary>
public sealed class PlatformIssuerOptions
{
    public string VatNumber { get; set; } = "";
    public string LegalName { get; set; } = "";
    public string RegimeCode { get; set; } = "";
    public string Street { get; set; } = "";
    public string PostalCode { get; set; } = "";
    public string City { get; set; } = "";
    public string Province { get; set; } = "";
    public string? FiscalCode { get; set; }
    public string? Civic { get; set; }

    public FatturaPaParty ToParty()
    {
        if (VatNumber.Length != 11 || !VatNumber.All(char.IsAsciiDigit)
            || PostalCode.Length != 5 || !PostalCode.All(char.IsAsciiDigit)
            || Province.Length != 2 || string.IsNullOrWhiteSpace(LegalName)
            || string.IsNullOrWhiteSpace(RegimeCode) || string.IsNullOrWhiteSpace(Street) || string.IsNullOrWhiteSpace(City))
            throw new InvalidOperationException("platform_issuer_incomplete");

        return new FatturaPaParty(new FatturaPaId("IT", VatNumber), FiscalCode, LegalName, null, null,
            new FatturaPaAddress(Street, Civic, PostalCode, City, Province.ToUpperInvariant(), "IT"), RegimeCode);
    }
}
