using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Suppliers.Support;

internal static class SupplierShowcaseResponses
{
    internal static void MarkPrivate(this ControllerBase controller)
    {
        controller.Response.Headers["X-Robots-Tag"] = "noindex";
        controller.Response.Headers.CacheControl = "no-store";
    }

    internal static ObjectResult SupplierNotFound(this ControllerBase controller) =>
        controller.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "SupplierShowcaseNotFound");

    internal static ObjectResult RuleProblem(this ControllerBase controller, string code, string messageKey,
        IReadOnlyList<object> messageArgs, IReadOnlyList<string> fields)
    {
        var problem = ApiProblemDetails.Create(controller.HttpContext, StatusCodes.Status422UnprocessableEntity, code, messageKey, messageArgs);
        problem.Extensions["fields"] = fields;
        return new ObjectResult(problem)
        {
            StatusCode = StatusCodes.Status422UnprocessableEntity,
            ContentTypes = { ApiProblemDetails.ContentType },
        };
    }
}
