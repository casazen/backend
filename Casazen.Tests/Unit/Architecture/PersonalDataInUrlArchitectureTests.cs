using System.Reflection;
using Casazen.Web.Controllers;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xunit;

namespace Casazen.Tests.Unit.Architecture;

/// <summary>
/// A URL ends up in proxy and access logs and in the history of the browser. The searches that match an e-mail address or a phone number take
/// the text in the body, and no action takes an address from the URL. The only exceptions are the two GET lists in
/// <see cref="LegacySearchesInTheUrl"/>, still served to the web app deployed before the POST searches.
/// </summary>
public class PersonalDataInUrlArchitectureTests
{
    // TODO: remove CrmController.GetGuests and GuestsController.GetAll, and this list with them, once the web app that searches with POST is
    // live in production.
    private static readonly HashSet<(Type Controller, string Action)> LegacySearchesInTheUrl =
    [
        (typeof(CrmController), nameof(CrmController.GetGuests)),
        (typeof(GuestsController), nameof(GuestsController.GetAll)),
    ];

    private static readonly HashSet<string> SearchTextNames = new(StringComparer.OrdinalIgnoreCase) { "search", "q", "query", "term" };

    public static TheoryData<Type, string> SearchesOfPersonalData => new()
    {
        { typeof(CrmController), nameof(CrmController.SearchGuests) },
        { typeof(GuestsController), nameof(GuestsController.Search) },
    };

    [Theory]
    [MemberData(nameof(SearchesOfPersonalData))]
    public void Search_IsAPostWithTheTextInABoundedBody(Type controller, string actionName)
    {
        var action = controller.GetMethod(actionName)!;
        var verb = Assert.Single(action.GetCustomAttributes<HttpMethodAttribute>());

        Assert.Equal(["POST"], verb.HttpMethods);
        Assert.DoesNotContain("{", verb.Template ?? string.Empty);
        Assert.DoesNotContain(action.GetParameters(), IsBoundFromTheUrl);
        Assert.Single(action.GetParameters(), p => p.GetCustomAttribute<FromBodyAttribute>() is not null);
        var limit = action.GetCustomAttribute<RequestSizeLimitAttribute>();
        Assert.NotNull(limit);
        Assert.True(((IRequestSizeLimitMetadata)limit).MaxRequestBodySize <= 4096, $"{controller.Name}.{actionName}: the body of a search is small");
    }

    [Theory]
    [InlineData(typeof(GuestsController))]
    [InlineData(typeof(CrmController))]
    public void NoOtherAction_TakesASearchTextFromTheUrl(Type controller)
    {
        foreach (var action in Actions(controller).Where(action => !LegacySearchesInTheUrl.Contains((controller, action.Name))))
        {
            var fromTheUrl = action.GetParameters()
                .Where(p => IsBoundFromTheUrl(p) && p.ParameterType == typeof(string) && SearchTextNames.Contains(p.Name!))
                .Select(p => p.Name)
                .ToList();

            Assert.True(fromTheUrl.Count == 0, $"{controller.Name}.{action.Name} takes {string.Join(", ", fromTheUrl)} from the URL");
        }
    }

    [Theory]
    [InlineData(typeof(PublicMarketingController))]
    [InlineData(typeof(GuestsController))]
    [InlineData(typeof(CrmController))]
    public void NoAction_TakesAnEmailAddressFromTheUrl(Type controller)
    {
        foreach (var action in Actions(controller))
        {
            var templates = action.GetCustomAttributes<HttpMethodAttribute>().Select(verb => verb.Template ?? string.Empty);

            Assert.DoesNotContain(templates, template => template.Contains("email", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(
                action.GetParameters(),
                p => IsBoundFromTheUrl(p)
                    && p.ParameterType == typeof(string)
                    && p.Name!.Contains("email", StringComparison.OrdinalIgnoreCase)
                    && p.Name != "emailHash");
        }
    }

    private static IEnumerable<MethodInfo> Actions(Type controller) =>
        controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(method => method.GetCustomAttributes<HttpMethodAttribute>().Any());

    private static bool IsBoundFromTheUrl(ParameterInfo parameter) =>
        parameter.GetCustomAttribute<FromQueryAttribute>() is not null
        || parameter.GetCustomAttribute<FromRouteAttribute>() is not null
        || (parameter.ParameterType == typeof(string) && parameter.GetCustomAttributes().All(a => a is not FromBodyAttribute));
}
