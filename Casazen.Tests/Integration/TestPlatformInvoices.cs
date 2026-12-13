using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Features;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Casazen.Tests.Integration;

/// <summary>Real <see cref="PlatformInvoiceService"/> for webhook tests (PL-13): no SDI provider unless one is given.</summary>
internal static class TestPlatformInvoices
{
    public static PlatformInvoiceService Create(
        AppDbContext db,
        IStripeBillingService stripeBilling,
        ISdiEInvoiceProvider? sdiProvider = null,
        IConfiguration? configuration = null) =>
        new(db, stripeBilling, sdiProvider ?? new UnconfiguredSdiEInvoiceProvider(), NullLogger<PlatformInvoiceService>.Instance,
            configuration is null ? null : new ConfigurationFeatureFlags(configuration), configuration);
}
