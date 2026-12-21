using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Entities;

/// <summary>
/// One call to the SDI intermediary for a fiscal document of an organization, accepted or refused: the intermediary bills each one, a refusal too,
/// so the rows are the count CasaZen reconciles with its bill and with the subscriptions of the organizations that chose its channel. A row is
/// never changed or deleted.
/// </summary>
/// <remarks>Ids and a stable code only: never the file, a name or a fiscal id.</remarks>
[Table("SdiSubmissionAttempts")]
public class SdiSubmissionAttempt : ITenantOwned
{
    public const int ErrorCodeMaxLength = 64;

    public const int ProviderMaxLength = 64;

    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public Guid FiscalDocumentId { get; set; }

    public DateTime AttemptedAt { get; set; }

    public bool Accepted { get; set; }

    [MaxLength(ErrorCodeMaxLength)]
    public string? ErrorCode { get; set; }

    [Required]
    [MaxLength(ProviderMaxLength)]
    public string Provider { get; set; } = string.Empty;
}
