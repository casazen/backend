using System.Security.Cryptography;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Options;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Agents.Services.Portals;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Portals;

public class PortalVaultTests
{
    private static readonly PortalSecrets Given = new() { UserName = "nome", Password = "parola-segreta" };

    [Fact]
    public void Secrets_AreReadBackOnlyInTheirOwnRow()
    {
        var vault = Vault(NewKey());
        var connection = new PortalConnection { OrgId = Guid.NewGuid() };

        vault.Put(connection, Given);
        var moved = new PortalConnection { OrgId = connection.OrgId, SecretCipher = connection.SecretCipher };
        var elsewhere = new PortalConnection { Id = connection.Id, OrgId = Guid.NewGuid(), SecretCipher = connection.SecretCipher };
        var asWork = new PortalConnection { Id = connection.Id, OrgId = connection.OrgId, SessionCipher = connection.SecretCipher };

        Assert.Equal(Given, vault.Secrets(connection));
        Assert.DoesNotContain("parola", connection.SecretCipher!, StringComparison.Ordinal);
        Assert.False(vault.Secrets(moved).HasPassword);
        Assert.False(vault.Secrets(elsewhere).HasPassword);
        Assert.Equal(new PortalWork(), vault.Work(asWork));
    }

    [Fact]
    public void SameSecret_IsNeverWrittenTheSameWay()
    {
        var vault = Vault(NewKey());
        var connection = new PortalConnection { OrgId = Guid.NewGuid() };
        vault.Put(connection, Given);
        var first = connection.SecretCipher;

        vault.Put(connection, Given);

        Assert.NotEqual(first, connection.SecretCipher);
    }

    [Fact]
    public void KeyThatChanges_StillReadsWhatTheOldOneWrote()
    {
        var (old, current) = (NewKey(), NewKey());
        var connection = new PortalConnection { OrgId = Guid.NewGuid() };
        Vault(old).Put(connection, Given);

        Assert.Equal(Given, Vault(current, old).Secrets(connection));
        Assert.False(Vault(current).Secrets(connection).HasPassword);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("troppo-corta")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAA==")]
    public void WithoutAGoodKey_NothingCanBeEntrusted(string? key)
    {
        var vault = Vault(key);

        Assert.False(vault.IsReady);
        Assert.Equal(PortalReasons.SecretsUnavailable, Assert.Throws<DomainConflictException>(() => vault.Put(new PortalConnection(), Given)).Code);
    }

    [Fact]
    public void NothingLeft_LeavesNothingInTheRow()
    {
        var vault = Vault(NewKey());
        var connection = new PortalConnection { OrgId = Guid.NewGuid() };
        vault.Put(connection, Given);
        vault.Put(connection, new PortalWork { State = "{}" });

        vault.Put(connection, new PortalSecrets());
        vault.Put(connection, new PortalWork());

        Assert.Null(connection.SecretCipher);
        Assert.Null(connection.SessionCipher);
    }

    private static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static PortalVault Vault(string? key, string? previous = null) =>
        new(Mock.Of<IOptionsMonitor<PortalOptions>>(options => options.CurrentValue == new PortalOptions { SecretKey = key, PreviousSecretKey = previous }), NullLogger<PortalVault>.Instance);
}
