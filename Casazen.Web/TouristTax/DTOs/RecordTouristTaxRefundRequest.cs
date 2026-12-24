using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Casazen.Core.TouristTax.Enums;

namespace Casazen.Web.TouristTax.DTOs;

public sealed class RecordTouristTaxRefundRequest
{
    [Range(0, 100000)]
    public decimal Amount { get; init; }

    [Required]
    [EnumDataType(typeof(TouristTaxRefundMethod))]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TouristTaxRefundMethod? Method { get; init; }
}
