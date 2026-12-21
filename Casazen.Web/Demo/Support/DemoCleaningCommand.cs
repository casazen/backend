using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Infrastructure;

/// <summary>One-off Railway test fixture. No HTTP entry point or direct changes to request state.</summary>
public static class DemoCleaningCommand
{
    public const string Command = "demo:complete-cleanings";
    private const string Report = "[DEMO] Simulazione pulizia di fine soggiorno con immagini generate e checklist di prova.";

    public static async Task<int> RunAsync(WebApplication app)
    {
        if (Environment.GetEnvironmentVariable("RAILWAY_ENVIRONMENT_NAME") != "test")
            throw new InvalidOperationException("Cleaning fixtures require Railway test.");

        var config = app.Configuration.GetRequiredSection("DemoCleaning");
        var supplier = config.GetValue<Guid>("SupplierId");
        var host = config.GetValue<Guid>("HostId");
        var jobs = config.GetRequiredSection("Jobs").GetChildren().ToArray();
        if (jobs.Length is < 1 or > 2 || supplier == Guid.Empty || host == Guid.Empty)
            throw new InvalidOperationException("Missing demo scope.");

        foreach (var job in jobs)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            services.GetRequiredService<IBackgroundTenantScope>().EnterOrg(supplier);
            var db = services.GetRequiredService<AppDbContext>();
            var schema = await db.Database.SqlQueryRaw<string>("select current_schema()::text as \"Value\"").SingleAsync();
            if (schema != "casazen_test")
                throw new InvalidOperationException("Cleaning fixtures require casazen_test.");

            var flow = services.GetRequiredService<IServiceRequestService>();
            var id = job.GetValue<Guid>("RequestId");
            var request = await flow.GetByIdForSupplierAsync(id, supplier);
            if (request is null || request.OrgId != host || request.BookingId != job.GetValue<Guid>("BookingId")
                || !request.SupplierOrg.Name.EndsWith("[TEST]", StringComparison.Ordinal)
                || request.Category != ServiceCategories.Cleaning || request.ChargeToGuest
                || request.Currency != job["Currency"] || request.EstimatedAmountCents != job.GetValue<int>("Amount")
                || request.QuotedAmountCents != null || request.PaymentMode != ServiceRequestPaymentMode.Manual
                || request.ScheduledEndUtc is null || request.ScheduledEndUtc > DateTime.UtcNow)
                throw new InvalidOperationException("Unexpected cleaning fixture.");

            if (request.Status == ServiceRequestStatus.Completato && request.CompletionNotes == Report)
                continue;

            var items = ServiceRequestJson.ReadChecklist(request.ChecklistJson);
            if (request.Status is not (ServiceRequestStatus.PresoInCarico or ServiceRequestStatus.InCorso)
                || items.Count == 0 || items.Any(item => !item.Id.StartsWith("cleaning.", StringComparison.Ordinal)))
                throw new InvalidOperationException("Unexpected state or checklist.");

            var before = Convert.FromBase64String(job["Before"] ?? "");
            var after = Convert.FromBase64String(job["After"] ?? "");
            var bathroom = Convert.FromBase64String(job["AfterBathroom"] ?? "");
            if (before.Length == 0 || after.Length == 0 || bathroom.Length == 0
                || before.SequenceEqual(after) || before.SequenceEqual(bathroom) || after.SequenceEqual(bathroom))
                throw new InvalidOperationException("Three distinct demo photos required.");

            if (request.Status == ServiceRequestStatus.PresoInCarico)
                request = await flow.StartAsync(id, supplier);

            async Task PhotoAsync(WorkPhotoPhase phase, byte[] bytes, int index = 0)
            {
                if (ServiceRequestJson.ReadPhotos(request.WorkPhotosJson).Count(p => p.Phase == phase) == index)
                {
                    using var stream = new MemoryStream(bytes);
                    var photo = new FormFile(stream, 0, bytes.Length, "photos", $"demo-{phase}.jpg")
                    {
                        Headers = new HeaderDictionary(),
                        ContentType = "image/jpeg",
                    };
                    request = await flow.AddWorkPhotosAsync(id, supplier, [photo], phase);
                }

                var saved = ServiceRequestJson.ReadPhotos(request.WorkPhotosJson).Where(p => p.Phase == phase).ElementAt(index);
                var content = await flow.OpenWorkPhotoAsync(request, saved.Id)
                    ?? throw new InvalidOperationException("Missing demo photo.");
                await using var source = content.Content;
                using var buffer = new MemoryStream();
                await source.CopyToAsync(buffer);
                if (!bytes.SequenceEqual(buffer.ToArray()))
                    throw new InvalidOperationException("Unexpected work photo.");
            }

            await PhotoAsync(WorkPhotoPhase.Before, before);
            foreach (var item in items.Where(item => item.DoneAt is null))
                request = await flow.MarkChecklistItemAsync(id, supplier, item.Id, true);
            await PhotoAsync(WorkPhotoPhase.After, after);
            await PhotoAsync(WorkPhotoPhase.After, bathroom, 1);
            if (WorkChecklist.OpenCount(ServiceRequestJson.ReadChecklist(request.ChecklistJson)) != 0)
                throw new InvalidOperationException("Incomplete checklist.");

            await flow.CompleteAsync(id, supplier, new CompleteServiceRequestCommand(Report, request.EstimatedAmountCents));
            app.Logger.LogInformation("Demo cleaning completed with three verified photos and {Count} checks", items.Count);
        }

        return 0;
    }
}
