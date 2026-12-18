using System.Globalization;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Xunit;

namespace Casazen.Tests.Unit.Messages;

public class MessageTemplateRendererFieldsTests
{
    private static readonly CultureInfo Italian = CultureInfo.GetCultureInfo("it");

    private static MessageTemplateValues ValuesWith(Dictionary<string, string?>? fields) =>
        new("Anna", "Villa TEST", null, null, null, null, null, "Giulia", Fields: fields);

    [Fact]
    public void Render_FillsTheAccessFields_LikeTheOtherVariables()
    {
        var text = MessageTemplateRenderer.Render("Ciao {{guest_name}}, la rete è {{ rete_wifi }}.", ValuesWith(new() { ["rete_wifi"] = "Casa TEST" }), Italian);

        Assert.Equal("Ciao Anna, la rete è Casa TEST.", text);
    }

    [Fact]
    public void Render_AKeyOfTheOrgWithoutAValueHere_IsMissing_AndAKeyOfNoOrgIsUnknown()
    {
        var missing = Assert.Throws<DomainRuleException>(() =>
            MessageTemplateRenderer.Render("Codice: {{cassetta}}", ValuesWith(new() { ["cassetta"] = null }), Italian));
        var unknown = Assert.Throws<DomainRuleException>(() =>
            MessageTemplateRenderer.Render("Codice: {{cassetta}}", ValuesWith(null), Italian));

        Assert.Equal(MessageTemplateRenderer.MissingCode, missing.Code);
        Assert.Equal(MessageTemplateRenderer.UnknownCode, unknown.Code);
    }

    [Fact]
    public void VariablesOf_KnowsTheKeysGiven_AndStillRefusesTheOthers()
    {
        var used = MessageTemplateRenderer.VariablesOf("{{rete_wifi}} {{host_name}}", new HashSet<string> { "rete_wifi" });

        Assert.Equal(["rete_wifi", "host_name"], used);
        Assert.Throws<DomainRuleException>(() => MessageTemplateRenderer.VariablesOf("{{rete_wifi}}"));
    }
}
