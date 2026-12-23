using System.ComponentModel.DataAnnotations;
using Casazen.Core.Owners.Contracts;
using Casazen.Core.Users.Contracts;

namespace Casazen.Web.Owners.DTOs;

public sealed record OwnerPortalSettingsDto(
    bool ShowBookings,
    bool ShowStatements,
    bool ShowDocuments,
    bool AllowMessages,
    string DefaultLanguage,
    DateTime? UpdatedAt,
    UserReference? UpdatedBy)
{
    public static OwnerPortalSettingsDto From(OwnerPortalSettings settings, UserReference? updatedBy) => new(
        settings.ShowBookings,
        settings.ShowStatements,
        settings.ShowDocuments,
        settings.AllowMessages,
        settings.DefaultLanguage,
        settings.UpdatedAt,
        updatedBy);
}

// A switch left out is an error and never «off»: it would hide a section of the portal from every owner at once.
public sealed class OwnerPortalSettingsRequest
{
    [Required(ErrorMessage = "OwnerPortalSettingRequired")]
    public bool? ShowBookings { get; set; }

    [Required(ErrorMessage = "OwnerPortalSettingRequired")]
    public bool? ShowStatements { get; set; }

    [Required(ErrorMessage = "OwnerPortalSettingRequired")]
    public bool? ShowDocuments { get; set; }

    [Required(ErrorMessage = "OwnerPortalSettingRequired")]
    public bool? AllowMessages { get; set; }

    public string? DefaultLanguage { get; set; }

    public OwnerPortalSettings ToSettings() =>
        new(ShowBookings!.Value, ShowStatements!.Value, ShowDocuments!.Value, AllowMessages!.Value, DefaultLanguage ?? string.Empty);
}
