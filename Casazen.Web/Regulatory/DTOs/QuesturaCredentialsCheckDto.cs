using System.Text.Json.Serialization;
using Casazen.Core.Services;

namespace Casazen.Web.Regulatory.DTOs;

public sealed record QuesturaCredentialsCheckDto(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] QuesturaAccountCheck Outcome);
