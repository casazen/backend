using System.Text.Json;
using Casazen.Core.Options;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Web.StaffCrm;

public sealed class StaffCrmStore(AppDbContext db, IConfiguration config, IOptions<EmailOptions> email,
    IOptions<WhatsAppOptions> whatsapp, IServiceProvider services)
{
    public string ApiRoot => config["StaffCrm:ApiRoot"]?.TrimEnd('/') ?? "";
    public string Template => config["StaffCrm:Template"] ?? "";
    public string Language => config["StaffCrm:Language"] ?? "it";
    public string TemplateText => config["StaffCrm:TemplateText"] ?? "";

    public bool Ready(string channel)
    {
        if (services.GetService<IBackgroundJobClient>() is null || !config.GetValue<bool>("StaffCrm:Enabled"))
            return false;
        var wa = whatsapp.Value;
        return channel switch
        {
            "invite" => email.Value.IsConfigured,
            "email" => email.Value.IsConfigured && Uri.TryCreate(ApiRoot, UriKind.Absolute, out var uri)
                && uri.Scheme == "https",
            "whatsapp" => wa.Enabled && !string.IsNullOrWhiteSpace(wa.PhoneNumberId)
                && !string.IsNullOrWhiteSpace(wa.AccessToken) && !string.IsNullOrWhiteSpace(Template)
                && TemplateText.Contains("{azienda}") && TemplateText.Contains("{zona}"),
            _ => false
        };
    }

    public async Task<List<Prospect>> ListAsync(CancellationToken ct)
    {
        var profiles = await db.Database.SqlQueryRaw<string>("SELECT profile::text FROM staff_prospects ORDER BY id").ToListAsync(ct);
        return profiles.ConvertAll(p => JsonSerializer.Deserialize<Prospect>(p, Prospect.Json)!);
    }

    public async Task<Prospect?> ReadAsync(string id, CancellationToken ct)
    {
        var data = await db.Database.SqlQuery<string>($"SELECT profile::text FROM staff_prospects WHERE id={id} FOR UPDATE").ToListAsync(ct);
        return data.Count == 0 ? null : JsonSerializer.Deserialize<Prospect>(data[0], Prospect.Json);
    }

    public async Task<int> ImportAsync(IEnumerable<Prospect> records, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(records.Select(p => p with
        {
            EmailProof = "",
            WhatsappProof = "",
            CallProof = "",
            Revision = 1
        }), Prospect.Json);
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO staff_prospects(id, profile, unsubscribe)
            SELECT item->>'id', item, gen_random_uuid() FROM jsonb_array_elements({payload}::jsonb) item
            ON CONFLICT DO NOTHING
            """, ct);
    }
}
