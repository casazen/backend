using Casazen.Core.Entities.Enums;
using Casazen.Core.Suppliers;

namespace Casazen.Core.ServiceRequests;

public enum RequestPhotoSide
{
    Host = 0,

    Supplier = 1,
}

/// <summary>A photo that says what the job is about, before anybody takes it. The photos of the work are another list.</summary>
public sealed record RequestPhoto(Guid Id, string Key, DateTime UploadedAt, RequestPhotoSide UploadedBy, string? Caption = null);

public static class RequestPhotos
{
    public const int MaxPerSide = 5;

    public const int CaptionMaxLength = 60;

    public static IReadOnlyList<RequestPhoto> Read(string? json) => ServiceRequestJson.ReadRequestPhotos(json);

    /// <summary>Photos are added while a price or an answer is still to be given; afterwards the photos of the work say how it went.</summary>
    public static bool CanAdd(ServiceRequestStatus status, string? json, RequestPhotoSide side) =>
        status == ServiceRequestStatus.Richiesto && Read(json).Count(photo => photo.UploadedBy == side) < MaxPerSide;

    public static string? NormalizeCaption(string? caption)
    {
        var text = new string((caption ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (text.Length == 0)
            return null;

        return text.Length <= CaptionMaxLength ? text : text[..CaptionMaxLength].TrimEnd();
    }
}
