using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External.Sdi;
using Casazen.Infrastructure.Platform.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Casazen.Infrastructure.Services;

public sealed class PlatformBillingSettingsService(
    AppDbContext db, IHostEnvironment environment, IConfiguration configuration, TimeProvider clock, OpenapiSdiClient client, IFeatureFlags flags,
    OpenapiStorageClient? storage = null)
{
    private static readonly PlatformSettings Defaults = new(
        Guid.Empty, "", "", "", "RF01", "", "", "", "", "", "CZ", 0, null, null, false, "none");

    private bool Sandbox => OpenapiSdiClient.IsSandbox(environment, configuration);

    private bool ChannelEnabled => flags.IsEnabled(FeatureFlags.StaffConsole)
        && flags.IsEnabled(FeatureFlags.PlatformFiscalAutomation) && flags.IsEnabled(FeatureFlags.SdiSubmission);

    private IQueryable<PlatformBillingConfiguration> Current =>
        db.PlatformBillingConfigurations.Where(x => x.Id == PlatformBillingConfiguration.SingletonId);

    public async Task<PlatformSetup> GetAsync(CancellationToken ct) =>
        Describe(await Current.AsNoTracking().SingleOrDefaultAsync(ct));

    // The name is only for the settings page: the channel reads the setup on every transmission.
    public async Task<PlatformSetup> GetForStaffAsync(CancellationToken ct)
    {
        var row = await Current.AsNoTracking().SingleOrDefaultAsync(ct);
        return Describe(row) with { UpdatedByName = await db.StaffNameAsync(row?.UpdatedBy, ct) };
    }

    public Task<string?> TokenAsync(CancellationToken ct, Guid? version = null)
    {
        var sandbox = Sandbox;
        var query = Current.AsNoTracking().Where(x => x.Sandbox == sandbox);
        if (version.HasValue) query = query.Where(x => x.Version == version.Value);
        return query.Select(x => x.OpenapiToken).SingleOrDefaultAsync(ct);
    }

    private PlatformSetup Describe(PlatformBillingConfiguration? row)
    {
        var settings = row == null ? Defaults : JsonSerializer.Deserialize<PlatformSettings>(row.Data)! with { Version = row.Version };
        var sandbox = Sandbox;
        var moved = row != null && row.Sandbox != sandbox;
        var hasToken = !moved && !string.IsNullOrEmpty(row?.OpenapiToken);
        var issuerReady = settings.LegalName.Length > 0 && settings.VatNumber.Length > 0 && settings.Regime.Length > 0
            && settings.Street.Length > 0 && settings.Postal.Length > 0 && settings.City.Length > 0 && settings.Province.Length > 0;
        var channelReady = hasToken && row?.LastCheck == "ok" && ChannelEnabled;
        var showStorage = hasToken && settings.Preservation == "openapi";
        var paidUntil = showStorage ? row?.StoragePaidUntil : null;
        var storageCheck = showStorage ? row?.StorageCheck : null;
        if (storageCheck == "ok" && !StorageCurrent(paidUntil)) storageCheck = "storage_credit";
        var setup = new PlatformSetup(settings, sandbox, hasToken, issuerReady, channelReady, [], paidUntil, storageCheck,
            hasToken ? row?.TokenSetAt : null, row?.UpdatedAt);
        if (moved || !sandbox && !setup.PreservationReady)
            setup = setup with { Settings = settings with { Enabled = false } };
        var problems = new List<string>();
        if (moved) problems.Add("environment_changed");
        if (!issuerReady) problems.Add("issuer_incomplete");
        if (!ChannelEnabled) problems.Add("channel_disabled");
        else if (!hasToken) problems.Add("token_missing");
        else if (!channelReady) problems.Add("connection_required");
        if (settings.CommissionIncludesVat is null || settings.CommissionVatPercent is null) problems.Add("commission_incomplete");
        if (!setup.PreservationReady) problems.Add("preservation_missing");
        if (!setup.Settings.Enabled) problems.Add("sending_disabled");
        return setup with { Problems = [.. problems] };
    }

    public async Task<PlatformSetup> SaveAsync(PlatformSettingsUpdate input, string actor, CancellationToken ct)
    {
        if (input.Settings is null) throw Invalid("settings");
        var token = input.Token?.Trim();
        if (!string.IsNullOrEmpty(token) && (input.ClearToken || !OpenapiSdiClient.IsValidToken(token)))
            throw Invalid("token");

        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.PlatformFiscalNumber, "CZ"));
        var row = await Current.SingleOrDefaultAsync(ct);
        var previous = Describe(row);
        if (input.Settings.Version != previous.Settings.Version) throw Outdated();
        var updated = Normalize(input.Settings);
        if (updated.LastNumber < previous.Settings.LastNumber) throw Invalid("lastNumber");

        // A database copied across deployments must never carry an active live credential into the sandbox.
        var retainCheck = previous.HasToken && !input.ClearToken && string.IsNullOrEmpty(token)
            && updated.VatNumber == previous.Settings.VatNumber;
        var retainStorage = retainCheck && previous.Settings.Preservation == "openapi" && updated.Preservation == "openapi";
        var pending = new PlatformBillingConfiguration
        {
            Sandbox = Sandbox,
            OpenapiToken = !string.IsNullOrEmpty(token) ? token : previous.HasToken && !input.ClearToken ? row?.OpenapiToken : null,
            TokenSetAt = !string.IsNullOrEmpty(token) ? clock.GetUtcNow().UtcDateTime
                : previous.HasToken && !input.ClearToken ? row?.TokenSetAt : null,
            LastCheck = retainCheck ? row?.LastCheck : null,
            CheckedAt = retainCheck ? row?.CheckedAt : null,
            StorageCheck = retainStorage ? row?.StorageCheck : null,
            StoragePaidUntil = retainStorage ? row?.StoragePaidUntil : null,
        };
        Update(pending, updated, actor);
        var next = Describe(pending);
        if (updated.Enabled && (!next.IssuerReady || !next.ChannelReady || (!next.Sandbox && !next.PreservationReady)))
            throw Invalid("enabled");

        if (row is null)
            db.PlatformBillingConfigurations.Add(pending);
        else
            db.Entry(row).CurrentValues.SetValues(pending);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return next with { UpdatedByName = await db.StaffNameAsync(actor, ct) };
    }

    public Task<PlatformConnection> TestAsync(string actor, CancellationToken ct) =>
        ConnectAsync(actor, null, null, ct);

    public Task<PlatformConnection> ActivateAsync(Guid version, string email, bool confirm, string actor, CancellationToken ct)
    {
        return ConnectAsync(actor, version, ConfirmedEmail(email, confirm), ct);
    }

    private static string ConfirmedEmail(string email, bool confirm)
    {
        if (!confirm) throw Invalid("confirm");
        if (string.IsNullOrWhiteSpace(email) || email.Length > 254 || !InvoiceDataFormats.IsValidPec(email.Trim()))
            throw Invalid("email");
        return email.Trim();
    }

    private async Task<PlatformConnection> ConnectAsync(string actor, Guid? version, string? email, CancellationToken ct)
    {
        // Activation can be billable. Serialize it with settings changes and reject duplicate confirmations.
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.PlatformFiscalNumber, "CZ"));
        var row = await Current.SingleOrDefaultAsync(ct);
        var setup = Describe(row);
        if (version.HasValue && version != setup.Settings.Version) throw Outdated();
        if (!ChannelEnabled) return new(false, "channel_disabled");
        if (row is null || !setup.HasToken) return new(false, "token_missing");
        if (!setup.IssuerReady) return new(false, "issuer_incomplete");
        if (email is not null && row.LastCheck is not ("openapi_issuer_missing" or "openapi_customer_invoice_disabled"))
            throw Invalid("confirm");

        var result = email is null
            ? await client.CheckAsync(row.OpenapiToken!, setup.Sandbox, setup.Settings.VatNumber, ct)
            : await client.ActivateAsync(row.OpenapiToken!, setup.Sandbox, setup.Settings.VatNumber, setup.Settings.LegalName, email, ct);

        var code = result.Success ? "ok" : result.Error ?? "openapi_unavailable";
        row.LastCheck = code;
        row.CheckedAt = clock.GetUtcNow().UtcDateTime;
        Update(row, setup.Settings with { Enabled = setup.Settings.Enabled && row.LastCheck == "ok" }, actor);
        await db.SaveChangesAsync(ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return new(result.Success, code);
    }

    public Task<PlatformConnection> TestStorageAsync(Guid version, string actor, CancellationToken ct) =>
        StorageAsync(version, null, actor, ct);

    public Task<PlatformConnection> ActivateStorageAsync(Guid version, string email, bool confirm, string actor, CancellationToken ct) =>
        StorageAsync(version, ConfirmedEmail(email, confirm), actor, ct);

    private bool StorageCurrent(DateOnly? paidUntil) =>
        OpenapiStorageClient.StorageCurrent(paidUntil, clock.TodayInRomeAsDateOnly().Year);

    private async Task<PlatformConnection> StorageAsync(Guid version, string? email, string actor, CancellationToken ct)
    {
        // The annual fee may be charged. Serialize with issuance and consume each confirmation exactly once.
        await using var tx = await PostgresAdvisoryLocks.BeginLockedTransactionAsync(db, ct,
            (PostgresAdvisoryLocks.Scope.PlatformFiscalNumber, "CZ"));
        var row = await Current.SingleOrDefaultAsync(ct);
        var setup = Describe(row);
        if (version != setup.Settings.Version) throw Outdated();
        if (!ChannelEnabled) return new(false, "channel_disabled");
        if (setup.Settings.Preservation != "openapi") return new(false, "storage_not_selected");
        if (row is null || !setup.HasToken) return new(false, "token_missing");
        if (!setup.IssuerReady) return new(false, "issuer_incomplete");
        if (!setup.ChannelReady) return new(false, "connection_required");
        if (storage is null) return new(false, "storage_unconfigured");
        if (email is not null && setup.StorageCheck is not ("storage_issuer_missing" or "storage_disabled" or "storage_credit"))
            throw Invalid("confirm");

        var result = email is null
            ? await storage.CheckAsync(row.OpenapiToken!, setup.Sandbox, setup.Settings.VatNumber, ct)
            : await storage.ActivateAsync(row.OpenapiToken!, setup.Sandbox, setup.Settings.VatNumber, setup.Settings.LegalName, email, ct);
        var code = result.Uncertain ? "storage_uncertain" :
            !result.Success ? result.Error ?? "storage_unavailable" :
            StorageCurrent(result.PaidUntil) ? "ok" : "storage_credit";
        row.StorageCheck = code;
        row.StoragePaidUntil = result.PaidUntil;
        var enabled = setup.Settings.Enabled && (setup.Sandbox || code == "ok");
        Update(row, setup.Settings with { Enabled = enabled }, actor);
        // Persist the provider's response even if the caller disconnects during a billable activation.
        var save = email is null ? ct : CancellationToken.None;
        await db.SaveChangesAsync(save);
        if (tx is not null) await tx.CommitAsync(save);
        return new(code == "ok", code);
    }

    private void Update(PlatformBillingConfiguration row, PlatformSettings settings, string actor)
    {
        row.Version = Guid.NewGuid();
        row.Data = JsonSerializer.Serialize(settings with { Version = row.Version });
        row.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        row.UpdatedBy = actor;
    }

    private static PlatformSettings Normalize(PlatformSettings input)
    {
        static string Text(string? value, string field, int length)
        {
            value = value?.Trim() ?? "";
            return value.Length > length || value.Any(char.IsControl) ? throw Invalid(field) : value;
        }

        var vat = Text(input.VatNumber, "vatNumber", 13).ToUpperInvariant();
        if (vat.StartsWith("IT", StringComparison.Ordinal)) vat = vat[2..];
        if (vat.Length > 0 && (vat == "00000000000" || !ItalianFiscalCode.IsValidNumericCode(vat))) throw Invalid("vatNumber");
        var fiscalCode = Text(input.FiscalCode, "fiscalCode", 16).ToUpperInvariant();
        if (fiscalCode.Length > 0 && (fiscalCode == "00000000000" || !ItalianFiscalCode.IsValid(fiscalCode))) throw Invalid("fiscalCode");
        var province = Text(input.Province, "province", 2).ToUpperInvariant();
        if (province.Length > 0 && (province.Length != 2 || !province.All(char.IsAsciiLetter))) throw Invalid("province");
        var postal = Text(input.Postal, "postal", 5);
        if (postal.Length > 0 && (postal.Length != 5 || !postal.All(char.IsAsciiDigit))) throw Invalid("postal");
        var regime = Text(input.Regime, "regime", 4).ToUpperInvariant();
        if (regime is not ("RF01" or "RF19" or "")) throw Invalid("regime");
        var series = Text(input.Series, "series", 6).ToUpperInvariant();
        if (series.Length == 0 || !series.All(char.IsAsciiLetterOrDigit)) throw Invalid("series");
        if (input.LastNumber is < 0 or > 999999) throw Invalid("lastNumber");
        if (input.Preservation is not ("none" or "external" or "openapi")) throw Invalid("preservation");
        if (input.CommissionVatPercent is { } rate && (rate is <= 0 or > 100 || decimal.Round(rate, 2) != rate))
            throw Invalid("commissionVatPercent");

        return input with
        {
            LegalName = Text(input.LegalName, "legalName", 80),
            VatNumber = vat,
            FiscalCode = fiscalCode,
            Regime = regime,
            Street = Text(input.Street, "street", 60),
            Civic = Text(input.Civic, "civic", 8),
            Postal = postal,
            City = Text(input.City, "city", 60),
            Province = province,
            Series = series,
        };
    }

    private static DomainRuleException Invalid(string field) => new("platform_settings_invalid", "PlatformSettingsInvalid")
    {
        Extensions = new Dictionary<string, object?> { ["field"] = field },
    };

    private static DomainConflictException Outdated() => new("platform_settings_version", "PlatformSettingsInvalid");
}
