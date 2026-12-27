using System.Net;
using Casazen.Core.Options;
using Casazen.Infrastructure.Agents.External;
using Xunit;

namespace Casazen.Tests.Unit.Agents.External;

public sealed class AgentProviderModelsTests
{
    [Fact]
    public void Read_TheListOfAProvider_KeepsOnlyWhatLooksLikeAName()
    {
        const string body = """
            {"object":"list","data":[
              {"id":"qwen/qwen3-32b:latest","object":"model"},
              {"id":"gpt-oss-120b"},
              {"id":"gpt-oss-120b"},
              {"id":"a model\nwith a line of its own"},
              {"id":"a-name-and-a-new-line\n"},
              {"id":42},
              "text"
            ]}
            """;

        Assert.Equal(["gpt-oss-120b", "qwen/qwen3-32b:latest"], AgentProviderModels.Read(body));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>404</html>")]
    [InlineData("[]")]
    [InlineData("""{"data":"none"}""")]
    public void Read_AnythingElse_IsNothing(string body) => Assert.Empty(AgentProviderModels.Read(body));

    [Theory]
    [InlineData("not an address", "sk-test")]
    [InlineData("https://ai.example/v1", "sk-test\nX-Other: 1")]
    public async Task ListAsync_SettingsThatCannotBeWrittenInARequest_AreNoList(string address, string key)
    {
        var config = new AiOptions { Provider = AiOptions.CompatibleProvider, ApiKey = key, Model = "small-model", OpenAiBaseUrl = address };
        using var client = new HttpClient(new Answering());

        Assert.Empty(await AgentProviderModels.ListAsync(config, client, CancellationToken.None));
    }

    private sealed class Answering : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":"small-model"}]}""") });
    }
}
