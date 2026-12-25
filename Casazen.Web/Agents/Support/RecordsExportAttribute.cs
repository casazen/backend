using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Casazen.Web.Agents.Support;

/// <summary>An export saves nothing, so the register of the repeated actions hears of it from here. Only the file counts: the same address can also answer with data for the page.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RecordsExportAttribute(string list) : Attribute, IAsyncResultFilter
{
    public string List { get; } = list;

    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var executed = await next();
        var response = context.HttpContext.Response;
        if ((executed.Exception is not null && !executed.ExceptionHandled) || response.StatusCode != StatusCodes.Status200OK || response.ContentType is not { } type || type.Contains("json", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            await context.HttpContext.RequestServices.GetRequiredService<IOperatorActionLog>()
                .RecordAsync(OperatorActionCodes.ListExport, AgentSubjectTypes.Organization, null, [OperatorActionConditions.ListPrefix + List], CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The file has already left: the register cannot turn it into an error.
            context.HttpContext.RequestServices.GetRequiredService<ILogger<RecordsExportAttribute>>().LogWarning(ex, "The export of {List} was not written in the register of the actions", List);
        }
    }
}
