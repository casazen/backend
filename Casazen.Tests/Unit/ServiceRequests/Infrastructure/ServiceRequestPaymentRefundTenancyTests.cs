using System.Text.RegularExpressions;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace Casazen.Tests.Unit.Infrastructure;

/// <summary>
/// SP-15b: <c>ServiceRequestPaymentRefund</c> belongs to a <c>ServiceRequestPayment</c> and, like it, has two parties (the supplier
/// and the payer, who may be a private customer with no org), so it is not tenant-filtered (allow-list of
/// <see cref="TenantQueryFilterArchitectureTests"/>). Its isolation rests on the payment: it is read and written only by the
/// payments service and the admin tools, always by the id of the refund or of the payment (or, for the jobs and the admin
/// reports, over the payments by design). These guards keep it that way: the model and the only code allowed to use the table.
/// The behavior is tested in <c>SupplierPaymentRefundTests</c>, <c>SupplierPaymentJobsTests</c> and the Postgres tests.
/// </summary>
public class ServiceRequestPaymentRefundTenancyTests
{
    private static readonly IReadOnlyDictionary<string, string> AllowedFiles = new Dictionary<string, string>
    {
        ["Casazen.Web/Fiscal/Jobs/ServiceInvoiceJob.cs"] = "The background worker selects due captures, then loads each payment and its confirmed refunds by payment ID.",
        ["Casazen.Web/Suppliers/Controllers/SupplierInvoiceDocumentsController.cs"] = "Access is limited to the supplier of both payment and request, including each associated refund.",
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.Disputes.cs"] = "Host receipts only for the payment selected by request and paying host organization.",
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentReadModels.cs"] = "The refunds of the payments of the supplier's own jobs: the payment ids come from a read already limited to its org.",
        ["Casazen.Infrastructure/Data/AppDbContext.cs"] = "Declares the DbSet and the model.",
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.Refunds.cs"] = "The refund asked by an admin and the refund events: by refund id or by payment id, under the payment lock.",
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.Jobs.cs"] = "The sync job looks for the refunds that wait for Stripe, across every supplier, and handles each by id under the payment lock; a job has no tenant.",
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.Notices.cs"] = "The emails after a refund commit: the refund is read by its id.",
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentAdminService.cs"] = "The detail and the commission export of the platform admin (AdminOnly): read-only projections, on purpose.",
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.DisputesAdmin.cs"] = "The admin's decision of a dispute for the customer (SP-15c-c): the refund it decides is reserved with the decision, under the payment lock, as a new pending row.",
    };

    private static readonly string[] AllowedContinuations =
    [
        ".Add(",
        ".Local",
        ".Where(r=>r.Id==",
        ".Where(r=>r.ServiceRequestPaymentId==",
        ".AsNoTracking().Where(r=>r.Id==",
        ".AsNoTracking().Where(r=>r.ServiceRequestPaymentId==",
    ];

    private static readonly IReadOnlyDictionary<string, string[]> ExtraContinuations = new Dictionary<string, string[]>
    {
        ["Casazen.Web/Suppliers/Controllers/SupplierInvoiceDocumentsController.cs"] = [".Any(r=>r.Id==id&&r.ServiceRequestPaymentId==p.Id)"],
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentReadModels.cs"] = [".AsNoTracking().Where(r=>paymentIds.Contains(r.ServiceRequestPaymentId)"],
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.Jobs.cs"] = [".AsNoTracking().Where(r=>r.Status==", ".AsNoTracking().Where(r=>(r.Status=="],
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentAdminService.cs"] = [".AsNoTracking().Where(r=>r.Status==", ".AsNoTracking().Where(later=>later.ServiceRequestPaymentId=="],
    };

    private static readonly Regex AnyTableUse = new(@"\.ServiceRequestPaymentRefunds\b|Set<ServiceRequestPaymentRefund>\(", RegexOptions.Compiled);

    private static readonly Regex DbSetUse = new(@"db\.ServiceRequestPaymentRefunds(?<rest>[\s\S]{0,90})", RegexOptions.Compiled);

    [Fact]
    public void Entity_IsNotTenantOwned()
    {
        Assert.False(typeof(ITenantOwned).IsAssignableFrom(typeof(ServiceRequestPaymentRefund)));
    }

    [Fact]
    public void Model_NoTenantFilter_AndTheForeignKeyToThePaymentRestricts()
    {
        using var db = NewNpgsqlContext();
        var entity = db.Model.FindEntityType(typeof(ServiceRequestPaymentRefund));
        Assert.NotNull(entity);

        Assert.Null(entity.FindDeclaredQueryFilter(AppDbContext.TenantQueryFilter));

        var foreignKey = Assert.Single(entity.GetForeignKeys());
        Assert.Equal(typeof(ServiceRequestPayment), foreignKey.PrincipalEntityType.ClrType);
        Assert.Equal(DeleteBehavior.Restrict, foreignKey.DeleteBehavior);
        Assert.Equal(new[] { nameof(ServiceRequestPaymentRefund.ServiceRequestPaymentId) }, foreignKey.Properties.Select(p => p.Name));
    }

    [Fact]
    public void Model_TheKeysOfExactlyOnce_AreUniqueIndexes()
    {
        using var db = NewNpgsqlContext();
        var entity = db.Model.FindEntityType(typeof(ServiceRequestPaymentRefund))!;

        var sequence = Assert.Single(entity.GetIndexes(), index => index.GetDatabaseName() == "UIX_ServiceRequestPaymentRefunds_Payment_Sequence");
        Assert.True(sequence.IsUnique);
        Assert.Equal(
            new[] { nameof(ServiceRequestPaymentRefund.ServiceRequestPaymentId), nameof(ServiceRequestPaymentRefund.Sequence) },
            sequence.Properties.Select(p => p.Name));
        Assert.Null(sequence.GetFilter());

        // One row per Stripe refund, and one per idempotency key: the webhook and the sync job can never record a refund twice.
        var stripe = Assert.Single(entity.GetIndexes(), index => index.GetDatabaseName() == "UIX_ServiceRequestPaymentRefunds_StripeRefundId");
        Assert.True(stripe.IsUnique);
        Assert.Equal("\"StripeRefundId\" IS NOT NULL", stripe.GetFilter());

        var key = Assert.Single(entity.GetIndexes(), index => index.GetDatabaseName() == "UIX_ServiceRequestPaymentRefunds_IdempotencyKey");
        Assert.True(key.IsUnique);
        Assert.Equal("\"IdempotencyKey\" IS NOT NULL", key.GetFilter());
    }

    [Fact]
    public void Model_MoneyIsInIntegerCents_AndTheTextsHaveALimit()
    {
        using var db = NewNpgsqlContext();
        var entity = db.Model.FindEntityType(typeof(ServiceRequestPaymentRefund))!;

        Assert.Equal(typeof(int), entity.FindProperty(nameof(ServiceRequestPaymentRefund.AmountCents))!.ClrType);
        Assert.Equal(typeof(int?), entity.FindProperty(nameof(ServiceRequestPaymentRefund.ApplicationFeeRefundedCents))!.ClrType);
        Assert.Equal(255, entity.FindProperty(nameof(ServiceRequestPaymentRefund.StripeRefundId))!.GetMaxLength());
        Assert.Equal(255, entity.FindProperty(nameof(ServiceRequestPaymentRefund.IdempotencyKey))!.GetMaxLength());
        Assert.Equal(100, entity.FindProperty(nameof(ServiceRequestPaymentRefund.FailureCode))!.GetMaxLength());
        Assert.Equal(ServicePaymentLimits.OfflineNoteMaxLength, entity.FindProperty(nameof(ServiceRequestPaymentRefund.Reason))!.GetMaxLength());
        Assert.Equal("ServiceRequestPaymentRefunds", entity.GetTableName());
    }

    [Fact]
    public void Model_DatabaseChecksMirrorTheRules()
    {
        using var db = NewNpgsqlContext();
        var model = db.GetService<IDesignTimeModel>().Model;

        var refund = model.FindEntityType(typeof(ServiceRequestPaymentRefund))!.GetCheckConstraints().ToDictionary(c => c.Name!, c => c.Sql);
        Assert.Equal(
            new[] { "CK_ServiceRequestPaymentRefunds_Amounts", "CK_ServiceRequestPaymentRefunds_Succeeded" },
            refund.Keys.Order().ToArray());

        Assert.Contains($"BETWEEN 1 AND {ServiceRequestLimits.MaxAmountCents}", refund["CK_ServiceRequestPaymentRefunds_Amounts"], StringComparison.Ordinal);
        Assert.Contains($"\"Status\" <> {(int)ServicePaymentRefundStatus.Succeeded}", refund["CK_ServiceRequestPaymentRefunds_Succeeded"], StringComparison.Ordinal);
        Assert.Contains("\"CompletedAt\" IS NOT NULL", refund["CK_ServiceRequestPaymentRefunds_Succeeded"], StringComparison.Ordinal);

        var profile = model.FindEntityType(typeof(SupplierProfile))!.GetCheckConstraints().Select(c => c.Name).ToList();
        Assert.Contains("CK_SupplierProfiles_CommissionOverrideUntil", profile);
    }

    [Fact]
    public void ANewRefund_IsPendingAndAskedByAnAdmin_UntilStripeSaysOtherwise()
    {
        var refund = new ServiceRequestPaymentRefund();

        Assert.Equal(ServicePaymentRefundStatus.Pending, refund.Status);
        Assert.Equal(ServicePaymentRefundOrigin.Admin, refund.Origin);
        Assert.Null(refund.StripeRefundId);
        Assert.Null(refund.ApplicationFeeRefundedCents);
        Assert.Null(refund.CompletedAt);
        Assert.Equal(
            new[] { 0, 1, 2, 3, 4 },
            new[]
            {
                (int)ServicePaymentRefundStatus.Pending, (int)ServicePaymentRefundStatus.Succeeded, (int)ServicePaymentRefundStatus.Failed,
                (int)ServicePaymentRefundStatus.Canceled, (int)ServicePaymentRefundStatus.RequiresAction,
            });
        Assert.Equal(0, (int)ServicePaymentRefundOrigin.Admin);
        Assert.Equal(1, (int)ServicePaymentRefundOrigin.Stripe);
    }

    [Fact]
    public void TheTable_IsUsedOnlyByThePaymentsServiceAndTheContext()
    {
        var root = FindRepositoryRoot();
        var offenders = new List<string>();

        foreach (var (relative, text) in ReadSources(root))
        {
            if (!AnyTableUse.IsMatch(text) || AllowedFiles.ContainsKey(relative))
                continue;
            offenders.Add(relative);
        }

        Assert.True(
            offenders.Count == 0,
            "ServiceRequestPaymentRefunds is not tenant-filtered (it belongs to a payment with two parties): any other reader must " +
            "go through SupplierPaymentService, or be added to AllowedFiles with its reason and an explicit predicate on the refund " +
            "or the payment: " + string.Join(", ", offenders));
    }

    [Fact]
    public void TheAllowedFiles_AreAllInUse()
    {
        var root = FindRepositoryRoot();

        Assert.All(AllowedFiles, file => Assert.True(
            File.Exists(Path.Combine(root, file.Key.Replace('/', Path.DirectorySeparatorChar))), $"{file.Key} no longer exists: remove it from AllowedFiles."));
        Assert.All(AllowedFiles, file => Assert.True(file.Value.Length >= 30, $"{file.Key}: say why the file may touch the table."));
    }

    [Theory]
    [InlineData("Casazen.Web/Fiscal/Jobs/ServiceInvoiceJob.cs")]
    [InlineData("Casazen.Web/Suppliers/Controllers/SupplierInvoiceDocumentsController.cs")]
    [InlineData("Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.Disputes.cs")]
    [InlineData("Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.Refunds.cs")]
    [InlineData("Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.Jobs.cs")]
    [InlineData("Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.Notices.cs")]
    [InlineData("Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentAdminService.cs")]
    [InlineData("Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.DisputesAdmin.cs")]
    public void EveryStatementOnTheTable_CarriesAnExplicitPredicateOrIsAnInsert(string relative)
    {
        var text = File.ReadAllText(Path.Combine(FindRepositoryRoot(), relative.Replace('/', Path.DirectorySeparatorChar)));
        var statements = DbSetUse.Matches(text);
        Assert.NotEmpty(statements);

        var allowedHere = AllowedContinuations.Concat(ExtraContinuations.GetValueOrDefault(relative) ?? []).ToList();
        var offenders = statements
            .Select(m => Regex.Replace(m.Groups["rest"].Value, @"\s+", string.Empty))
            .Where(rest => !allowedHere.Any(allowed => rest.StartsWith(allowed, StringComparison.Ordinal)))
            .Select(rest => rest[..Math.Min(rest.Length, 60)])
            .ToList();

        Assert.True(
            offenders.Count == 0,
            $"{relative}: a statement on ServiceRequestPaymentRefunds without an explicit predicate: {string.Join(" | ", offenders)}");
    }

    private static AppDbContext NewNpgsqlContext() =>
        new(
            new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(
                    "Host=localhost;Database=casazen_design;Username=postgres;Password=postgres",
                    npgsql => npgsql.MigrationsAssembly("Casazen.Infrastructure"))
                .Options);

    private static IEnumerable<(string Relative, string Text)> ReadSources(string root)
    {
        foreach (var project in new[] { "Casazen.Core", "Casazen.Infrastructure", "Casazen.Web" })
        {
            foreach (var path in Directory.EnumerateFiles(Path.Combine(root, project), "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                if (relative.Contains("/bin/", StringComparison.Ordinal)
                    || relative.Contains("/obj/", StringComparison.Ordinal)
                    || relative.Contains("/Migrations/", StringComparison.Ordinal))
                    continue;

                yield return (relative, File.ReadAllText(path));
            }
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Casazen.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Casazen.sln not found above the test output folder.");
    }
}
