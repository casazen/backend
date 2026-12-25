using Casazen.Core.Agents.Contracts;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Web.Agents.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentModelRegistrationTests
{
    [Fact]
    public void AddAgentModel_RegistersTheModelTheReaderAndTheNames()
    {
        var services = new ServiceCollection().AddAgentModel();

        Assert.Equal(typeof(AgentModel), Registered<IAgentModel>(services));
        Assert.Equal(typeof(AgentProviderConnector), Registered<IAgentProviderConnector>(services));
        Assert.Equal(typeof(UntrustedReader), Registered<IUntrustedReader>(services));
        Assert.Equal(typeof(AgentNameDirectory), Registered<IAgentNameDirectory>(services));
        Assert.Equal(typeof(LoggedAgentTokenLedger), Registered<IAgentTokenLedger>(services));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddAgentModel_TheLedgerOfTheDatabaseWinsInAnyOrder(bool databaseFirst)
    {
        var services = new ServiceCollection();
        if (databaseFirst)
            services.AddScoped<IAgentTokenLedger, DatabaseLedger>().AddAgentModel();
        else
            services.AddAgentModel().AddScoped<IAgentTokenLedger, DatabaseLedger>();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.IsType<DatabaseLedger>(scope.ServiceProvider.GetRequiredService<IAgentTokenLedger>());
    }

    private static Type? Registered<T>(IServiceCollection services) => services.Single(service => service.ServiceType == typeof(T)).ImplementationType;

    private sealed class DatabaseLedger : IAgentTokenLedger
    {
        public Task RecordAsync(Guid orgId, string purpose, long tokens, CancellationToken ct) => Task.CompletedTask;
    }
}
