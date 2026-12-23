using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External.Sdi;
using Casazen.Infrastructure.Platform.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Casazen.Infrastructure.Services;

public sealed record WorkspaceSdiSettings(
    Guid Version, bool Sandbox, bool HasToken, bool Enabled, bool PreservationExternal, bool PlatformIssuerReady, bool Checked,
    int MonthlyDocuments, int TopUpDocuments, decimal MonthlyPrice, decimal TopUpPrice,
    string MonthlyPriceId, string TopUpPriceId, decimal OperationCost, decimal AnnualCost,
    int ActiveIssuers, int Used, decimal EstimatedCost, decimal EstimatedRevenue, decimal EstimatedMargin,
    decimal SupplierBusinessPrice = 12.90m, decimal SupplierProPrice = 18.90m,
    int SupplierBusinessDocuments = 20, int SupplierProDocuments = 50,
    string SupplierBusinessPriceId = "", string SupplierProPriceId = "",
    DateTime? TokenSetAt = null, DateTime? UpdatedAt = null, string? UpdatedByName = null);

public sealed record WorkspaceSdiUpdate(
    Guid Version, bool Enabled, bool PreservationExternal, int MonthlyDocuments, int TopUpDocuments,
    decimal MonthlyPrice, decimal TopUpPrice, string MonthlyPriceId, string TopUpPriceId,
    decimal OperationCost, decimal AnnualCost, string? Token = null, bool ClearToken = false,
    decimal SupplierBusinessPrice = 12.90m, decimal SupplierProPrice = 18.90m,
    int SupplierBusinessDocuments = 20, int SupplierProDocuments = 50,
    string SupplierBusinessPriceId = "", string SupplierProPriceId = "")
{
    public override string ToString() => nameof(WorkspaceSdiUpdate);
}

public sealed partial class WorkspaceSdiAccess(
    AppDbContext db, PlatformBillingSettingsService platform, OpenapiSdiClient api, IHostEnvironment environment,
    IConfiguration config, TimeProvider clock, IFeatureFlags features, IServiceProvider services) : IWorkspaceSdiAccess
{
    private IFiscalDelegationService Delegation => services.GetRequiredService<IFiscalDelegationService>();
    private WorkspaceSdiBillingService Billing => services.GetRequiredService<WorkspaceSdiBillingService>();
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    public bool Sandbox => OpenapiSdiClient.IsSandbox(environment, config);
    private IQueryable<WorkspaceSdiConfiguration> Account => db.WorkspaceSdiConfigurations.Where(x => x.Sandbox == Sandbox);
    private IQueryable<WorkspaceSdiIssuer> Registrations => db.WorkspaceSdiIssuers.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
        .Where(x => x.Sandbox == Sandbox && x.RevokedAt == null);
    private IQueryable<WorkspaceSdiOperation> Operations => db.WorkspaceSdiOperations.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
        .Where(x => x.Sandbox == Sandbox);
    private IQueryable<WorkspaceSdiPurchase> Purchases => db.WorkspaceSdiPurchases.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
        .Where(x => x.Sandbox == Sandbox);
    private (DateTime From, DateTime Until) Period()
    {
        var today = clock.TodayInRomeAsDateOnly();
        var first = new DateOnly(today.Year, today.Month, 1);
        return (RomeCalendar.StartOfDayUtc(first), RomeCalendar.StartOfDayUtc(first.AddMonths(1)));
    }

    private static DomainRuleException Invalid(string field) => new("workspace_sdi_invalid", "PlatformSettingsInvalid")
    {
        Extensions = new Dictionary<string, object?> { ["field"] = field },
    };

    private bool FeaturesEnabled => features.IsEnabled(FeatureFlags.FiscalDocumentIssuance)
        && features.IsEnabled(FeatureFlags.SdiSubmission) && features.IsEnabled(FeatureFlags.SdiChannelChoice);

    private bool Open(WorkspaceSdiConfiguration? row) => FeaturesEnabled &&
        row is { Enabled: true, Token.Length: > 0, VerifiedAt: not null } && row.Sandbox == Sandbox &&
        (Sandbox || row.PreservationExternal);

    public async Task<WorkspaceSdiSettings> GetSettingsAsync(CancellationToken ct)
    {
        var row = await Account.AsNoTracking().SingleOrDefaultAsync(ct) ?? new WorkspaceSdiConfiguration { Sandbox = Sandbox };
        var setup = await platform.GetAsync(ct);
        return new(row.Version, Sandbox, !string.IsNullOrEmpty(row.Token), row.Enabled, row.PreservationExternal,
            setup.IssuerReady, row.VerifiedAt.HasValue, row.MonthlyDocuments, row.TopUpDocuments,
            row.MonthlyPrice, row.TopUpPrice, row.MonthlyPriceId, row.TopUpPriceId, row.OperationCost, row.AnnualCost,
            0, 0, 0, 0, 0, row.SupplierBusinessPrice, row.SupplierProPrice,
            row.SupplierBusinessDocuments, row.SupplierProDocuments, row.SupplierBusinessPriceId, row.SupplierProPriceId,
            row.TokenSetAt, row.Version == Guid.Empty ? null : row.UpdatedAt, await db.StaffNameAsync(row.UpdatedBy, ct));
    }

    public async Task<WorkspaceSdiSettings> DashboardAsync(CancellationToken ct)
    {
        var state = await GetSettingsAsync(ct);
        var (from, until) = Period();
        var used = await Operations.CountAsync(x => x.CreatedAt >= from && x.CreatedAt < until && x.Status != "failed", ct);
        var count = await Registrations.CountAsync(ct);
        var costs = decimal.Round(count * state.AnnualCost / 12m + used * state.OperationCost, 2);
        var revenue = await Purchases.Where(x => x.PaidAt != null &&
            ((x.Kind == "subscription" && x.CurrentPeriodEnd > Now && x.Status == "active") ||
             (x.Kind == "topup" && x.PaidAt >= from && x.PaidAt < until && x.Status == "paid")))
            .SumAsync(x => x.UnitAmount, ct) / 100m;
        return state with
        {
            ActiveIssuers = count,
            Used = used,
            EstimatedCost = costs,
            EstimatedRevenue = revenue,
            EstimatedMargin = revenue - costs,
        };
    }

    private static string PriceId(string? value, string field)
    {
        var trimmed = value?.Trim() ?? "";
        if (trimmed.Length > 255 || (trimmed.Length > 0 &&
            (CommercialPricing.Valid(trimmed) == null || !trimmed[6..].All(char.IsAsciiLetterOrDigit)))) throw Invalid(field);
        return trimmed;
    }

    private static void Validate(WorkspaceSdiUpdate input)
    {
        if (input.MonthlyDocuments is < 1 or > 100000) throw Invalid("monthlyDocuments");
        if (input.TopUpDocuments is < 1 or > 100000) throw Invalid("topUpDocuments");
        if (input.MonthlyPrice is <= 0 or > 100000 || decimal.Round(input.MonthlyPrice, 2) != input.MonthlyPrice) throw Invalid("monthlyPrice");
        if (input.TopUpPrice is <= 0 or > 100000 || decimal.Round(input.TopUpPrice, 2) != input.TopUpPrice) throw Invalid("topUpPrice");
        if (input.SupplierBusinessDocuments is < 1 or > 100000) throw Invalid("supplierBusinessDocuments");
        if (input.SupplierProDocuments is < 1 or > 100000 || input.SupplierProDocuments <= input.SupplierBusinessDocuments)
            throw Invalid("supplierProDocuments");
        if (input.SupplierBusinessPrice is <= 0 or > 100000 || decimal.Round(input.SupplierBusinessPrice, 2) != input.SupplierBusinessPrice)
            throw Invalid("supplierBusinessPrice");
        if (input.SupplierProPrice <= input.SupplierBusinessPrice || input.SupplierProPrice > 100000 || decimal.Round(input.SupplierProPrice, 2) != input.SupplierProPrice)
            throw Invalid("supplierProPrice");
        if (input.OperationCost is < 0 or > 100000 || decimal.Round(input.OperationCost, 4) != input.OperationCost) throw Invalid("operationCost");
        if (input.AnnualCost is < 0 or > 100000 || decimal.Round(input.AnnualCost, 2) != input.AnnualCost) throw Invalid("annualCost");
        if (!string.IsNullOrWhiteSpace(input.Token) && (input.ClearToken || !OpenapiSdiClient.IsValidToken(input.Token.Trim())))
            throw Invalid("token");
    }

    public async Task<WorkspaceSdiSettings> SaveAsync(WorkspaceSdiUpdate input, string actor, CancellationToken ct)
    {
        Validate(input);
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.WorkspaceSdiSettings, Sandbox.ToString()));
        var row = await Account.SingleOrDefaultAsync(ct);
        if ((row?.Version ?? Guid.Empty) != input.Version)
            throw new DomainConflictException("workspace_sdi_version", "PlatformSettingsInvalid");
        if (row is null)
        {
            row = new WorkspaceSdiConfiguration { Id = Guid.NewGuid(), Sandbox = Sandbox };
            db.WorkspaceSdiConfigurations.Add(row);
        }
        if (input.ClearToken || !string.IsNullOrWhiteSpace(input.Token))
        {
            row.Token = input.ClearToken ? null : input.Token!.Trim();
            row.TokenSetAt = input.ClearToken ? null : Now;
            row.VerifiedAt = null;
            row.CredentialVersion = Guid.NewGuid();
        }
        if (input.Enabled && (!FeaturesEnabled || row.Token == null || row.VerifiedAt == null ||
            (!Sandbox && !input.PreservationExternal) || !(await platform.GetAsync(ct)).IssuerReady)) throw Invalid("enabled");
        row.Enabled = input.Enabled;
        row.PreservationExternal = input.PreservationExternal;
        row.MonthlyDocuments = input.MonthlyDocuments;
        row.TopUpDocuments = input.TopUpDocuments;
        row.MonthlyPrice = input.MonthlyPrice;
        row.TopUpPrice = input.TopUpPrice;
        row.MonthlyPriceId = PriceId(input.MonthlyPriceId, "monthlyPriceId");
        row.TopUpPriceId = PriceId(input.TopUpPriceId, "topUpPriceId");
        if (row.MonthlyPriceId.Length > 0 && row.MonthlyPriceId == row.TopUpPriceId) throw Invalid("topUpPriceId");
        row.SupplierBusinessPrice = input.SupplierBusinessPrice;
        row.SupplierProPrice = input.SupplierProPrice;
        row.SupplierBusinessDocuments = input.SupplierBusinessDocuments;
        row.SupplierProDocuments = input.SupplierProDocuments;
        row.SupplierBusinessPriceId = PriceId(input.SupplierBusinessPriceId, "supplierBusinessPriceId");
        row.SupplierProPriceId = PriceId(input.SupplierProPriceId, "supplierProPriceId");
        if (row.SupplierBusinessPriceId.Length > 0 && (row.SupplierBusinessPriceId == row.MonthlyPriceId || row.SupplierBusinessPriceId == row.TopUpPriceId))
            throw Invalid("supplierBusinessPriceId");
        if (row.SupplierProPriceId.Length > 0 && (row.SupplierProPriceId == row.MonthlyPriceId || row.SupplierProPriceId == row.TopUpPriceId ||
            row.SupplierProPriceId == row.SupplierBusinessPriceId)) throw Invalid("supplierProPriceId");
        row.OperationCost = input.OperationCost;
        row.AnnualCost = input.AnnualCost;
        await SaveSettingsAsync(row, actor, ct);
        if (tx != null) await tx.CommitAsync(ct);
        return await DashboardAsync(ct);
    }

    public async Task<PlatformConnection> CheckAsync(string actor, CancellationToken ct)
    {
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.WorkspaceSdiSettings, Sandbox.ToString()));
        var row = await Account.SingleOrDefaultAsync(ct);
        if (row?.Token is not { Length: > 0 } token) return new(false, "token_missing");
        var result = await api.CheckAccountAsync(token, Sandbox, ct);
        row.VerifiedAt = result.Success ? Now : null;
        if (!result.Success) row.Enabled = false;
        await SaveSettingsAsync(row, actor, ct);
        if (tx != null) await tx.CommitAsync(ct);
        return new(result.Success, result.Success ? "ok" : result.Error ?? "openapi_unavailable");
    }

    private async Task SaveSettingsAsync(WorkspaceSdiConfiguration row, string actor, CancellationToken ct)
    {
        row.Version = Guid.NewGuid();
        row.UpdatedAt = Now;
        row.UpdatedBy = actor;
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> IsAvailableAsync(CancellationToken ct) =>
        Open(await Account.AsNoTracking().SingleOrDefaultAsync(ct)) && (await platform.GetAsync(ct)).IssuerReady;

    public async Task<FatturaPaParty?> ThirdPartyAsync(CancellationToken ct)
    {
        if (!Open(await Account.AsNoTracking().SingleOrDefaultAsync(ct))) return null;
        var setup = await platform.GetAsync(ct);
        if (!setup.IssuerReady) return null;
        var p = setup.Settings;
        return new(new("IT", p.VatNumber), string.IsNullOrEmpty(p.FiscalCode) ? null : p.FiscalCode, p.LegalName, null, null,
            new(p.Street, string.IsNullOrEmpty(p.Civic) ? null : p.Civic, p.Postal, p.City, p.Province, "IT"), p.Regime);
    }
}
