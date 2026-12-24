using System.ComponentModel.DataAnnotations;
using Casazen.Core.ServiceRequests;
using Casazen.Core.ServiceRequests.Enums;
using Casazen.Core.Validation;

namespace Casazen.Web.ServiceRequests.DTOs;

public class SetServiceRequestPayerRequest
{
    [Required(ErrorMessage = "ServiceRequestPayerRequired")]
    public ServiceRequestPayer? Payer { get; set; }
}

public class RateServiceRequestSupplierRequest
{
    [Required(ErrorMessage = "ServiceRequestRatingInvalid")]
    [Range(InterventionRatingRules.Min, InterventionRatingRules.Max, ErrorMessage = "ServiceRequestRatingInvalid")]
    public int? Rating { get; set; }
}

public class ReassignServiceRequestRequest
{
    [NotEmptyGuid(ErrorMessage = "ServiceRequestSupplierRequired")]
    public Guid SupplierOrgId { get; set; }
}
