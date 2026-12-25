using System.Globalization;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Casazen.Infrastructure.Ross1000;

public enum Ross1000AreaStatus
{
    /// <summary>The area uses another system, or its official address is unknown: there is no direct link.</summary>
    NoAddress = 0,

    /// <summary>The address comes from an official source, but no real account has ever been accepted there: nothing is sent.</summary>
    ToVerify = 1,

    Verified = 2,
}

/// <param name="Key">Two digits for a whole region, three for a province, as ISTAT writes them.</param>
/// <param name="Source">The official page or service description where the address was read.</param>
public sealed record Ross1000Area(string Key, Uri? Address, string Layout, Ross1000AreaStatus Status, string Source, DateOnly CheckedOn);

/// <summary>
/// Where each territory receives the ROSS1000 days. An installation changes an area with <c>Ross1000:Areas:&lt;key&gt;:Status</c>, <c>Address</c>,
/// <c>Layout</c>, <c>Source</c> and <c>CheckedOn</c>.
/// </summary>
public sealed class Ross1000Areas
{
    /// <summary>The only layout the movement builder writes: «Tracciato XML e web service», version 2.4.</summary>
    public const string Layout = "2.4";

    private const string Section = "Ross1000:Areas";
    private static readonly DateOnly Checked = new(2026, 12, 24);

    public static IReadOnlyList<Ross1000Area> Official { get; } =
    [
        new("013", Ross1000Client.Lombardia, Layout, Ross1000AreaStatus.Verified, "https://www.flussituristici.servizirl.it/", Checked),
        new("014", null, Layout, Ross1000AreaStatus.NoAddress, "https://www.flussituristici.servizirl.it/", Checked),
        new("03", Ross1000Client.Lombardia, Layout, Ross1000AreaStatus.ToVerify, "https://www.flussituristici.servizirl.it/", Checked),
        Found("01", "https://piemontedatiturismo.regione.piemonte.it/ws/checkinV2", "https://piemontedatiturismo.regione.piemonte.it/"),
        Found("05", "https://flussituristici.regione.veneto.it/ws/checkinV2",
            "https://www.regione.veneto.it/web/turismo/rilevazione-flussi-turistici-ross1000"),
        Found("08", "https://datiturismo.regione.emilia-romagna.it/ws/checkinV2",
            "https://statistica.regione.emilia-romagna.it/metadati/rilevazioni/turismo/allegati-rilevazioni-turismo/manuali-e-tracciati-rilevazioni-turismo/tracciatoxml-webservice.pdf/@@download/file"),
        Found("048", "https://toscanaturismo.ross1000.it/turismo5-web/ws/checkinV2", "https://turismo5firenze.regione.toscana.it/"),
        Found("100", "https://toscanaturismo.ross1000.it/turismo5-web/ws/checkinV2", "https://turismo5prato.regione.toscana.it/"),
        Found("11", "https://istrice-ross1000.turismo.marche.it/ws/checkinV2", "https://istrice-ross1000.turismo.marche.it/"),
        Found("12", "https://lazioturismo.ross1000.it/ws/checkinV2",
            "https://regione.lazio.it/sites/default/files/2026-04/Linee-guida-iscrizione-strutture-ricettive-15-04-2026.pdf"),
        Found("13", "https://app.regione.abruzzo.it/Turismo5/ws/checkinV2", "https://app.regione.abruzzo.it/Turismo5/"),
    ];

    private readonly Dictionary<string, Ross1000Area> _areas;

    private Ross1000Areas(IEnumerable<Ross1000Area> areas) => _areas = areas.ToDictionary(a => a.Key, StringComparer.Ordinal);

    public static Ross1000Areas From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var areas = Official.ToDictionary(a => a.Key, StringComparer.Ordinal);
        foreach (var section in configuration.GetSection(Section).GetChildren().Where(s => IsKey(s.Key)))
            areas[section.Key] = Configured(section, areas.GetValueOrDefault(section.Key));
        return new Ross1000Areas(areas.Values);
    }

    /// <summary>The row of the province wins over the one of its region.</summary>
    public Ross1000Area? Find(string? comuneIstatCode, string? regionIstatCode)
    {
        var comune = comuneIstatCode?.Trim();
        if (comune is { Length: 6 } && _areas.TryGetValue(comune[..3], out var province))
            return province;
        return regionIstatCode is { Length: 2 } region ? _areas.GetValueOrDefault(region) : null;
    }

    public async Task<Ross1000Area?> OfPropertyAsync(AppDbContext db, Guid org, Guid property, CancellationToken ct)
    {
        var comune = await db.Properties.AsNoTracking()
            .Where(p => p.Id == property && p.OrgId == org && p.Country == "IT" && p.ComuneIstatCode != null)
            .Select(p => p.ComuneIstatCode).SingleOrDefaultAsync(ct);
        return comune is null ? null : await OfComuneAsync(db, comune, ct);
    }

    public async Task<Ross1000Area?> OfComuneAsync(AppDbContext db, string comuneIstatCode, CancellationToken ct) =>
        Find(comuneIstatCode, (await IstatRegionService.FindForComuneAsync(db, comuneIstatCode, ct))?.RegionIstatCode);

    private static Ross1000Area Found(string key, string address, string source) =>
        new(key, new Uri(address), Layout, Ross1000AreaStatus.ToVerify, source, Checked);

    private static Ross1000Area Configured(IConfigurationSection section, Ross1000Area? known)
    {
        var address = section["Address"] is { Length: > 0 } written ? HttpsAddress(written) : known?.Address;
        var layout = section["Layout"] ?? known?.Layout ?? Layout;
        var status = Enum.TryParse<Ross1000AreaStatus>(section["Status"], ignoreCase: true, out var asked) && Enum.IsDefined(asked)
            ? asked
            : address == known?.Address ? known?.Status ?? Ross1000AreaStatus.ToVerify : Ross1000AreaStatus.ToVerify;
        // Guests' data leave only for an encrypted address and only in a layout CasaZen really writes, whatever the configuration says.
        if (address is null)
            status = Ross1000AreaStatus.NoAddress;
        else if (status == Ross1000AreaStatus.Verified && layout != Layout)
            status = Ross1000AreaStatus.ToVerify;

        return new Ross1000Area(section.Key, address, layout, status, section["Source"] ?? known?.Source ?? string.Empty,
            DateOnly.TryParseExact(section["CheckedOn"], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var on)
                ? on
                : known?.CheckedOn ?? Checked);
    }

    private static Uri? HttpsAddress(string value) =>
        Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 ? uri : null;

    private static bool IsKey(string key) => key.Length is 2 or 3 && key.All(char.IsAsciiDigit);
}
