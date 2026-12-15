using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External.Sdi;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public partial class PlatformInvoiceDispatchTests
{
    [Fact]
    public async Task Storage_OpenapiDoesNotAlsoDepositInExternalArchive()
    {
        using var handler = new Channel(false) { Outcome = "NOT_DELIVERED" };
        using var http = new HttpClient(handler);
        await using var db = NewDb();
        var (dispatch, id) = await DeliveredAsync(db, http, false);
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var archive = new SdiPreservationClient(http, Microsoft.Extensions.Options.Options.Create(new SdiPreservationOptions
        {
            Enabled = true,
            BaseUrl = "https://archive.invalid",
            ApiKey = "mock",
            ReceiptPublicKeyPem = key.ExportSubjectPublicKeyInfoPem()
        }));
        Assert.True(archive.IsConfigured);
        var before = handler.Requests;
        await dispatch.PreserveAsync(id, archive, default);
        Assert.Equal(before, handler.Requests);
        Assert.Null((await db.PlatformInvoices.AsNoTracking().SingleAsync()).SdiPreservationAttemptedAt);
    }

    private static readonly Guid StorageId = new("9b8dddbd-7900-48c6-b159-0f60cc9b413c");

    private sealed partial class Channel
    {
        public int Requests { get; private set; }
        public string Outcome { get; set; } = "NOT_DELIVERED";
        public string? FileName { get; set; } = "IT01234567897_00001.xml";
        public int Imports { get; private set; }
        public bool LoseImport { get; init; }
        public bool WrongOriginal { get; set; }
        public bool RegistryEnabled { get; set; } = true;
        public string Receipt { get; set; } = "stored";
        public Func<Task>? OnImport { get; set; }

        private async Task<HttpResponseMessage> StorageAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/customer_invoice_imports_legal_storage", path);
                using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var body = payload.RootElement;
                Assert.Equal(FileName, body.GetProperty("invoice_file_name").GetString());
                Assert.Equal("12345", body.GetProperty("sdi_id").GetString());
                Assert.Equal(Document, Encoding.UTF8.GetString(body.GetProperty("invoice").GetBytesFromBase64()));
                Imports++;
                if (OnImport != null) await OnImport();
                if (LoseImport) throw new HttpRequestException();
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { uuid = StorageId }), Encoding.UTF8, "application/json"),
                };
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            if (path == "/business_registry_configurations/01234567897")
                return Response(JsonSerializer.Serialize(new
                {
                    data = new { fiscal_id = "01234567897", active = true, apply_legal_storage = RegistryEnabled, legal_storage_paid_until = "2099-12-31" },
                }));
            if (path == $"/invoices_download/{StorageId:D}")
                return Response(WrongOriginal ? Document!.Replace("TEST Buyer", "Different Buyer", StringComparison.Ordinal) : Document!, "application/xml");
            Assert.StartsWith("/invoices/", path);
            return Response(JsonSerializer.Serialize(new
            {
                data = new
                {
                    uuid = StorageId,
                    sender = new { business_vat_number_country = "IT", business_vat_number_code = "01234567897" },
                    sdi_file_name = FileName,
                    sdi_file_id = "12345",
                    legally_stored = Receipt == "stored",
                    preserved_document = new
                    {
                        status = Receipt,
                        object_type = "customer-invoice",
                        object_id = StorageId,
                        preserved_object_id = "archive-123",
                        receipt_received_at = "2026-12-15T11:59:24+01:00",
                    },
                },
            }));
        }
    }

    private static async Task<(PlatformInvoiceDispatch Dispatch, Guid Id)> DeliveredAsync(
        AppDbContext db, HttpClient http, bool sandbox = true, string mode = "openapi")
    {
        var (dispatch, id) = await ApprovedInvoiceAsync(db, http, sandbox, mode);
        await dispatch.SendApprovedAsync(id, default);
        await dispatch.RefreshAsync(id, default);
        return (dispatch, id);
    }

    [Theory]
    [InlineData(true, "DELIVERED", false)]
    [InlineData(true, "NOT_DELIVERED", true)]
    [InlineData(false, "DELIVERED", true)]
    [InlineData(false, "NOT_DELIVERED", false)]
    public async Task Storage_OnlyAValidatedReceiptIsStored_OnlyLiveUpdatesFiscalFields(bool sandbox, string outcome, bool historical)
    {
        using var handler = new Channel(sandbox) { Outcome = outcome };
        using var http = new HttpClient(handler);
        await using var db = NewDb();
        var (dispatch, id) = await DeliveredAsync(db, http, sandbox);
        if (historical)
        {
            var attempt = await db.PlatformInvoiceAttempts.SingleAsync();
            attempt.SdiId = attempt.SdiFileName = attempt.TransmittedXml = null;
            await db.SaveChangesAsync();
        }
        var before = handler.Requests;
        Assert.Equal("ready", (await dispatch.StorageAsync(id, default)).State);
        await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.DepositAsync(id, false, "staff", default));
        await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.RecordPreservationAsync(id, "external", "staff", default));
        Assert.Equal(before, handler.Requests);

        handler.OnImport = async () =>
        {
            var attempt = await db.PlatformInvoiceAttempts.AsNoTracking().SingleAsync();
            Assert.Equal("sending", attempt.StorageState);
            Assert.NotNull(attempt.StorageStartedAt);
            Assert.Null(attempt.StorageReference);
        };
        var accepted = await dispatch.DepositAsync(id, true, "staff", default);
        Assert.Equal("pending", accepted.State);
        Assert.Null(accepted.Reference);
        Assert.Null((await db.PlatformInvoices.AsNoTracking().SingleAsync()).SdiPreservedAt);
        await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.DepositAsync(id, true, "staff", default));
        await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.RefreshStorageAsync(id, Guid.NewGuid(), "staff", default));

        handler.Receipt = "SENT";
        Assert.Equal("pending", (await dispatch.RefreshStorageAsync(id, null, "staff", default)).State);
        handler.Receipt = "stored";
        var stored = await dispatch.RefreshStorageAsync(id, null, "staff", default);
        Assert.Equal("stored", stored.State);
        Assert.Equal(sandbox, stored.Sandbox);
        Assert.Equal("archive-123", stored.Reference);
        Assert.Equal(new DateTime(2026, 12, 15, 10, 59, 24, DateTimeKind.Utc), stored.StoredAt);
        before = handler.Requests;
        Assert.Equal(stored, await dispatch.StorageAsync(id, default));
        Assert.Equal(stored, await dispatch.RefreshStorageAsync(id, null, "staff", default));
        await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.DepositAsync(id, true, "staff", default));
        Assert.Equal(before, handler.Requests);
        var bill = await db.PlatformInvoices.AsNoTracking().SingleAsync();
        Assert.Equal(sandbox ? null : stored.Reference, bill.SdiPreservationReceipt);
        Assert.Equal(sandbox ? null : stored.StoredAt, bill.SdiPreservedAt);
        Assert.Equal(sandbox ? null : "staff", bill.PreservationRecordedBy);
        Assert.Equal(1, handler.Imports);
        Assert.Equal(1, handler.Submissions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Storage_UnknownOutcome_RequiresMatchingUuidAndOriginalWithoutAnotherPost(bool interrupted)
    {
        using var handler = new Channel { LoseImport = true };
        using var http = new HttpClient(handler);
        await using var db = NewDb();
        var (dispatch, id) = await DeliveredAsync(db, http);
        Assert.Equal("uncertain", (await dispatch.DepositAsync(id, true, "staff", default)).State);
        if (interrupted)
        {
            var attempt = await db.PlatformInvoiceAttempts.SingleAsync();
            attempt.StorageState = "sending";
            attempt.StorageError = null;
            await db.SaveChangesAsync();
            Assert.Equal("sending", (await dispatch.StorageAsync(id, default)).State);
            await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.RefreshStorageAsync(id, StorageId, "staff", default));
            attempt.StorageStartedAt = new Clock().GetUtcNow().UtcDateTime.AddMinutes(-4);
            await db.SaveChangesAsync();
        }
        Assert.Equal("uncertain", (await dispatch.StorageAsync(id, default)).State);
        await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.DepositAsync(id, true, "staff", default));
        await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.RefreshStorageAsync(id, null, "staff", default));
        Assert.Equal("uncertain", (await dispatch.RefreshStorageAsync(id, Guid.NewGuid(), "staff", default)).State);
        handler.WrongOriginal = true;
        Assert.Equal("uncertain", (await dispatch.RefreshStorageAsync(id, StorageId, "staff", default)).State);
        Assert.Null((await db.PlatformInvoiceAttempts.AsNoTracking().SingleAsync()).StorageId);
        handler.WrongOriginal = false;
        Assert.Equal("stored", (await dispatch.RefreshStorageAsync(id, StorageId, "staff", default)).State);
        Assert.Equal(1, handler.Imports);
        Assert.Equal(1, handler.Submissions);
    }

    [Fact]
    public async Task Storage_RegistryRefusalCanBeRetried_ButReceiptErrorCannotBeReimported()
    {
        using var handler = new Channel(false) { RegistryEnabled = false, Receipt = "ERROR" };
        using var http = new HttpClient(handler);
        await using var db = NewDb();
        var (dispatch, id) = await DeliveredAsync(db, http, sandbox: false);
        var refused = await dispatch.DepositAsync(id, true, "staff", default);
        Assert.Equal("failed", refused.State);
        Assert.Equal("storage_disabled", refused.Error);
        Assert.Equal(0, handler.Imports);
        handler.RegistryEnabled = true;
        Assert.Equal("pending", (await dispatch.DepositAsync(id, true, "staff", default)).State);
        var result = await dispatch.RefreshStorageAsync(id, null, "staff", default);
        Assert.Equal("error", result.State);
        Assert.Equal("storage_failed", result.Error);
        Assert.Null(result.Reference);
        Assert.Null((await db.PlatformInvoices.AsNoTracking().SingleAsync()).SdiPreservationReceipt);
        await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.DepositAsync(id, true, "staff", default));
        Assert.Equal(1, handler.Imports);
    }

    [Fact]
    public async Task SendApprovedAsync_LiveMustStillHaveValidPreservationAtSubmission()
    {
        using var handler = new Channel(false);
        using var http = new HttpClient(handler);
        await using var db = NewDb();
        var (dispatch, id) = await ApprovedInvoiceAsync(db, http, sandbox: false);
        var config = await db.PlatformBillingConfigurations.SingleAsync();
        config.StorageCheck = "storage_credit";
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.SendApprovedAsync(id, default));
        Assert.Equal(0, handler.Requests);
        Assert.Equal("approved", (await db.PlatformInvoices.AsNoTracking().SingleAsync()).DispatchState);
    }

    [Fact]
    public async Task Storage_PendingImportRemainsReadOnlyWhenModeChangesToExternal()
    {
        using var handler = new Channel(false);
        using var http = new HttpClient(handler);
        await using var db = NewDb();
        var (dispatch, id) = await DeliveredAsync(db, http, sandbox: false);
        Assert.Equal("pending", (await dispatch.DepositAsync(id, true, "staff", default)).State);
        var config = await db.PlatformBillingConfigurations.SingleAsync();
        config.Data = JsonSerializer.Serialize(JsonSerializer.Deserialize<PlatformSettings>(config.Data)! with { Preservation = "external" });
        await db.SaveChangesAsync();

        Assert.Equal("pending", (await dispatch.StorageAsync(id, default)).State);
        await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.RecordPreservationAsync(id, "external", "staff", default));
        await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.DepositAsync(id, true, "staff", default));
        Assert.Equal("stored", (await dispatch.RefreshStorageAsync(id, null, "staff", default)).State);
        Assert.Equal(1, handler.Imports);
    }

    [Fact]
    public async Task Storage_AnExistingExternalReferenceSurvivesAChangeOfProvider()
    {
        using var handler = new Channel(false);
        using var http = new HttpClient(handler);
        await using var db = NewDb();
        var (dispatch, id) = await DeliveredAsync(db, http, sandbox: false, mode: "external");
        await dispatch.RecordPreservationAsync(id, "proof", "staff", default);
        var config = await db.PlatformBillingConfigurations.SingleAsync();
        config.Data = JsonSerializer.Serialize(JsonSerializer.Deserialize<PlatformSettings>(config.Data)! with { Preservation = "openapi" });
        await db.SaveChangesAsync();
        var view = await dispatch.StorageAsync(id, default);
        Assert.Equal("external", view.State);
        Assert.Equal("proof", view.Reference);
        await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.DepositAsync(id, true, "staff", default));
        Assert.Equal(0, handler.Imports);
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("different_sandbox")]
    [InlineData("wrong_vat")]
    [InlineData("changed_xml")]
    [InlineData("wrong_transmission")]
    [InlineData("missing_filename")]
    [InlineData("unverified")]
    public async Task Storage_MissingOrConflictingEvidenceBlocksImport(string condition)
    {
        using var handler = new Channel();
        using var http = new HttpClient(handler);
        await using var db = NewDb();
        var (dispatch, id) = await DeliveredAsync(db, http);
        var bill = await db.PlatformInvoices.SingleAsync();
        var attempt = await db.PlatformInvoiceAttempts.SingleAsync();
        var config = await db.PlatformBillingConfigurations.SingleAsync();
        switch (condition)
        {
            case "rejected": bill.DispatchState = bill.SdiStatus = attempt.Status = "rejected"; break;
            case "different_sandbox": bill.ApprovedSandbox = false; break;
            case "wrong_vat": config.Data = config.Data.Replace("01234567897", "09876543217", StringComparison.Ordinal); break;
            case "changed_xml": attempt.TransmittedXml = attempt.Xml.Replace("TEST Buyer", "Other Buyer", StringComparison.Ordinal); break;
            case "wrong_transmission": attempt.TransmissionId = "other"; break;
            case "missing_filename": attempt.SdiFileName = handler.FileName = null; break;
            case "unverified": config.StorageCheck = null; break;
        }
        await db.SaveChangesAsync();
        if (condition is "changed_xml" or "missing_filename")
            Assert.Equal("failed", (await dispatch.DepositAsync(id, true, "staff", default)).State);
        else
            await Assert.ThrowsAsync<DomainConflictException>(() => dispatch.DepositAsync(id, true, "staff", default));
        Assert.Equal(0, handler.Imports);
        Assert.Equal(1, handler.Submissions);
    }
}
