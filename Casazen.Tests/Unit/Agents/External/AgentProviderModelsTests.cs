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
}
