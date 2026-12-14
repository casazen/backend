namespace Casazen.Core.Services;

/// <summary>
/// DNS lookups of the records a custom domain must have to be served by Vercel (BK-17, A3-25). Injectable so the domain check
/// is tested with mocked records, not real DNS.
/// </summary>
public interface IDnsRecordLookup
{
    Task<IReadOnlyList<string>> LookupCnameAsync(string host, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> LookupAddressesAsync(string host, CancellationToken cancellationToken = default);
}

/// <summary>
/// Thin DNS TXT record lookup abstraction (#298). Injectable so
/// <see cref="IDomainVerificationService"/> can be unit tested with mocked records instead of
/// hitting real DNS.
/// </summary>
public interface IDnsTxtLookup
{
    Task<IReadOnlyList<string>> LookupTxtAsync(string host, CancellationToken cancellationToken = default);
}
