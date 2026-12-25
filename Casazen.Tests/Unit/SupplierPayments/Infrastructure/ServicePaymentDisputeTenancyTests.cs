using System.Text.RegularExpressions;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Data.Encryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace Casazen.Tests.Unit.Infrastructure;

/// <summary>
/// SP-15c-c: <c>ServicePaymentDispute</c> belongs to a <c>ServiceRequestPayment</c> and, like it, has two parties (the supplier and the payer, who may be
/// a private customer with no org), so it is not tenant-filtered (allow-list of <see cref="TenantQueryFilterArchitectureTests"/>). Its isolation rests on
/// the payment: it is read and written only by the payments service, always under the payment lock of the request or by the id of the dispute, of its
/// payment, of its request or of its supplier org (or, for the job and the admin's queue, over the disputes by design). These guards keep it that way: the
/// model, the encryption of the words of the parties, and the only code allowed to use the table. The behavior is tested in <c>ServiceDisputeTests</c>.
/// </summary>
public class ServicePaymentDisputeTenancyTests
{
    private static readonly IReadOnlyDictionary<string, string> AllowedFiles = new Dictionary<string, string>
    {
        ["Casazen.Infrastructure/Suppliers/Services/SupplierReliabilityService.cs"] = "Only request and supplier ids of confirmed no-shows for the suppliers being ranked.",
        ["Casazen.Infrastructure/Suppliers/Services/SupplierServiceRequestReader.cs"] = "The disputes page and its counts in the supplier's portal: the disputes of its own org only, to pick and count its requests.",
        ["Casazen.Infrastructure/Dashboard/Reports/ReportOperationsService.cs"] = "The report of the host: how many disputes, and which jobs have one, only for the requests of its own org and homes.",
        ["Casazen.Infrastructure/Data/AppDbContext.cs"] = "Declares the DbSet and the model.",
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.Disputes.cs"] = "The payer's complaint, the supplier's reply and the payer's withdrawal: by payment id or request id, under the payment lock; the supplier's read adds its own supplier org. The list badges read the requests of a page the caller already scoped, with its own payer or supplier org.",
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.DisputesAdmin.cs"] = "The platform admin's queue, detail and decision (AdminOnly): the queue is a read-only projection across the suppliers, on purpose; the decision is by dispute id, under the payment lock.",
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.DisputesJobs.cs"] = "The system job of the disputes: it runs over the disputes in a state, across every supplier, and handles each one by id under the payment lock of its request; a job has no tenant.",
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.DisputesNotices.cs"] = "The e-mails after a commit: the dispute is read by its id.",
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.DisputesAi.cs"] = "The AI first pass and the request for a person: the job runs over the disputes awaiting a decision, across every supplier, and handles each one by id under the payment lock; a party's request is by request id with its own org.",
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentTodos.cs"] = "Whether a finished job is disputed, before the host is told that it can be paid: only the ids of the requests already read in the host's own org and homes.",
        ["Casazen.Infrastructure/Platform/Services/StaffConsoleSummaryService.cs"] = "The staff console menu count (AdminOnly): only the number of disputes awaiting a decision, across every supplier, on purpose; no dispute data leaves the query.",
        ["Casazen.Infrastructure/SupplierPayments/Services/ServiceDisputeEvidenceService.cs"] = "The photos of a dispute: a party's by request id with its own org (supplier org or paying host org), the admin's (AdminOnly) by dispute id.",
    };

    private static readonly string[] AllowedContinuations =
    [
        ".Add(",
        ".Where(d=>d.Id==",
        ".Where(d=>d.ServiceRequestPaymentId==",
        ".Where(d=>d.ServiceRequestId==",
        ".AsNoTracking().Where(d=>d.Id==",
        ".AsNoTracking().Where(d=>d.ServiceRequestPaymentId==",
        ".AsNoTracking().Where(d=>d.ServiceRequestId==",
    ];

    private static readonly IReadOnlyDictionary<string, string[]> ExtraContinuations = new Dictionary<string, string[]>
    {
        ["Casazen.Infrastructure/Suppliers/Services/SupplierReliabilityService.cs"] = [".AsNoTracking().Where(d=>ids.Contains(d.SupplierOrgId)"],
        ["Casazen.Infrastructure/Dashboard/Reports/ReportOperationsService.cs"] = [".AsNoTracking().Where(d=>requests.Any(r=>r.Id==d.ServiceRequestId)", ".Any(d=>d.ServiceRequestId==r.Id)"],
        ["Casazen.Infrastructure/Suppliers/Services/SupplierServiceRequestReader.cs"] = [".AsNoTracking().Where(d=>d.SupplierOrgId==supplierOrgId"],
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.DisputesJobs.cs"] = [".AsNoTracking().Where(d=>d.Status=="],
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.DisputesAdmin.cs"] = [".AsNoTracking()"],
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.DisputesAi.cs"] = [".AsNoTracking().Where(d=>d.Status=="],
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.Disputes.cs"] = [".AsNoTracking().Where(d=>d.ServiceRequestPayment.PayerOrgId==hostOrgId", ".AsNoTracking().Where(d=>d.SupplierOrgId==supplierOrgId"],
        ["Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentTodos.cs"] = [".AsNoTracking().Where(d=>ids.Contains(d.ServiceRequestId)"],
    };

    private static readonly Regex AnyTableUse = new(@"\.ServicePaymentDisputes\b|Set<ServicePaymentDispute>\(", RegexOptions.Compiled);

    private static readonly Regex DbSetUse = new(@"db\.ServicePaymentDisputes(?<rest>[\s\S]{0,90})", RegexOptions.Compiled);

    [Fact]
    public void Entity_IsNotTenantOwned()
    {
        Assert.False(typeof(ITenantOwned).IsAssignableFrom(typeof(ServicePaymentDispute)));
    }

    [Fact]
    public void Model_NoTenantFilter_AndEveryForeignKeyRestricts()
    {
        using var db = NewNpgsqlContext();
        var entity = db.Model.FindEntityType(typeof(ServicePaymentDispute));
        Assert.NotNull(entity);

        Assert.Null(entity.FindDeclaredQueryFilter(AppDbContext.TenantQueryFilter));

        var foreignKeys = entity.GetForeignKeys().ToList();
        Assert.Equal(3, foreignKeys.Count);
        Assert.All(foreignKeys, foreignKey => Assert.Equal(DeleteBehavior.Restrict, foreignKey.DeleteBehavior));
        Assert.Contains(foreignKeys, f => f.PrincipalEntityType.ClrType == typeof(ServiceRequestPayment));
        Assert.Contains(foreignKeys, f => f.PrincipalEntityType.ClrType == typeof(ServiceRequest));
        Assert.Contains(foreignKeys, f => f.PrincipalEntityType.ClrType == typeof(OrgEntity));
    }

    [Fact]
    public void Model_OneOpenDisputePerPayment_ByAUniquePartialIndex()
    {
        using var db = NewNpgsqlContext();
        var entity = db.Model.FindEntityType(typeof(ServicePaymentDispute))!;

        var index = Assert.Single(entity.GetIndexes(), i => i.GetDatabaseName() == "UIX_ServicePaymentDisputes_OpenPerPayment");
        Assert.True(index.IsUnique);
        Assert.Equal(new[] { nameof(ServicePaymentDispute.ServiceRequestPaymentId) }, index.Properties.Select(p => p.Name));

        Assert.Equal(
            $"\"Status\" IN ({(int)ServiceDisputeStatus.AwaitingSupplier}, {(int)ServiceDisputeStatus.AwaitingDecision})",
            index.GetFilter());
        Assert.Equal(0, (int)ServiceDisputeStatus.AwaitingSupplier);
        Assert.Equal(1, (int)ServiceDisputeStatus.AwaitingDecision);
    }

    [Fact]
    public void Model_MoneyIsInIntegerCents_AndTheWordsAreStoredEncrypted()
    {
        using var db = NewNpgsqlContext();
        var entity = db.Model.FindEntityType(typeof(ServicePaymentDispute))!;

        Assert.Equal(typeof(int?), entity.FindProperty(nameof(ServicePaymentDispute.DecidedRefundCents))!.ClrType);
        Assert.Equal(typeof(int?), entity.FindProperty(nameof(ServicePaymentDispute.RefundTargetCents))!.ClrType);
        Assert.Equal("ServicePaymentDisputes", entity.GetTableName());

        Assert.Equal("CustomerTextEncrypted", entity.FindProperty(nameof(ServicePaymentDispute.CustomerText))!.GetColumnName());
        Assert.Equal("SupplierReplyEncrypted", entity.FindProperty(nameof(ServicePaymentDispute.SupplierReply))!.GetColumnName());
        Assert.Equal("AdminNoteEncrypted", entity.FindProperty(nameof(ServicePaymentDispute.AdminNote))!.GetColumnName());
        Assert.Equal("AiReasonsEncrypted", entity.FindProperty(nameof(ServicePaymentDispute.AiReasons))!.GetColumnName());
    }

    [Fact]
    public void TheWordsOfTheParties_AreOnTheEncryptedColumnsList_UnderTheirOwnPurpose()
    {
        var columns = EncryptedColumns.All.Where(c => c.EntityType == typeof(ServicePaymentDispute)).Select(c => c.Property).Order().ToArray();

        Assert.Equal(
            new[]
            {
                nameof(ServicePaymentDispute.AdminNote),
                nameof(ServicePaymentDispute.AiReasons),
                nameof(ServicePaymentDispute.CustomerText),
                nameof(ServicePaymentDispute.SupplierReply),
            },
            columns);
        Assert.All(
            EncryptedColumns.All.Where(c => c.EntityType == typeof(ServicePaymentDispute)),
            column => Assert.Equal("Casazen.ServicePaymentDispute", column.Purpose));

        using var encrypted = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            tenantContext: null,
            TestDataProtection.Shared);
        Assert.True(EncryptedColumns.IsConfigured(encrypted));
    }

    [Fact]
    public void Model_DatabaseChecksMirrorTheRules()
    {
        using var db = NewNpgsqlContext();
        var model = db.GetService<IDesignTimeModel>().Model;

        var checks = model.FindEntityType(typeof(ServicePaymentDispute))!.GetCheckConstraints().ToDictionary(c => c.Name!, c => c.Sql);
        Assert.Equal(
            new[] { "CK_ServicePaymentDisputes_AiConfidence", "CK_ServicePaymentDisputes_Refund", "CK_ServicePaymentDisputes_Resolved", "CK_ServicePaymentDisputes_Status" },
            checks.Keys.Order().ToArray());

        Assert.Contains("\"AiConfidence\" BETWEEN 0 AND 100", checks["CK_ServicePaymentDisputes_AiConfidence"], StringComparison.Ordinal);
        Assert.Contains("\"ResolvedAt\" IS NOT NULL", checks["CK_ServicePaymentDisputes_Resolved"], StringComparison.Ordinal);
        Assert.Contains("\"ResolvedAt\" IS NULL", checks["CK_ServicePaymentDisputes_Resolved"], StringComparison.Ordinal);

        Assert.Contains($"\"Status\" = {(int)ServiceDisputeStatus.ResolvedForCustomer}", checks["CK_ServicePaymentDisputes_Refund"], StringComparison.Ordinal);
        Assert.Contains("\"RefundTargetCents\" >= \"DecidedRefundCents\"", checks["CK_ServicePaymentDisputes_Refund"], StringComparison.Ordinal);
    }

    [Fact]
    public void TheValuesOfTheEnums_AreStoredAsNumbers_AndNeverMove()
    {
        Assert.Equal(
            new[] { 0, 1, 2, 3, 4 },
            new[]
            {
                (int)ServiceDisputeStatus.AwaitingSupplier, (int)ServiceDisputeStatus.AwaitingDecision, (int)ServiceDisputeStatus.ResolvedForSupplier,
                (int)ServiceDisputeStatus.ResolvedForCustomer, (int)ServiceDisputeStatus.Withdrawn,
            });
        Assert.Equal(
            new[] { 0, 1, 2, 3, 4 },
            new[]
            {
                (int)ServiceDisputeReason.NotDone, (int)ServiceDisputeReason.Incomplete, (int)ServiceDisputeReason.PoorQuality,
                (int)ServiceDisputeReason.NotAsDescribed, (int)ServiceDisputeReason.Other,
            });
        Assert.Equal(
            new[] { 0, 1, 2 },
            new[] { (int)ServiceDisputeOpener.Customer, (int)ServiceDisputeOpener.Host, (int)ServiceDisputeOpener.System });
        Assert.Equal(5, (int)SupplierAdminAuditAction.ServiceDisputeResolved);
    }

    [Fact]
    public void ANewDispute_WaitsForTheSupplier_AndHasNoDecision()
    {
        var dispute = new ServicePaymentDispute();

        Assert.Equal(ServiceDisputeStatus.AwaitingSupplier, dispute.Status);
        Assert.Null(dispute.SupplierReply);
        Assert.Null(dispute.ResolvedAt);
        Assert.Null(dispute.DecidedRefundCents);
        Assert.Null(dispute.RefundTargetCents);
        Assert.Null(dispute.SettledAt);
        Assert.False(dispute.NoShow);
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
            "ServicePaymentDisputes is not tenant-filtered (it belongs to a payment with two parties and an anonymous payer): any other reader must " +
            "go through SupplierPaymentService (IServiceDisputeService), or be added to AllowedFiles with its reason and an explicit predicate on the " +
            "dispute, its payment or its request: " + string.Join(", ", offenders));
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
    [InlineData("Casazen.Infrastructure/Dashboard/Reports/ReportOperationsService.cs")]
    [InlineData("Casazen.Infrastructure/Suppliers/Services/SupplierReliabilityService.cs")]
    [InlineData("Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.Disputes.cs")]
    [InlineData("Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.DisputesAdmin.cs")]
    [InlineData("Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.DisputesJobs.cs")]
    [InlineData("Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentService.DisputesNotices.cs")]
    [InlineData("Casazen.Infrastructure/SupplierPayments/Services/SupplierPaymentTodos.cs")]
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
            $"{relative}: a statement on ServicePaymentDisputes without an explicit predicate: {string.Join(" | ", offenders)}");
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
