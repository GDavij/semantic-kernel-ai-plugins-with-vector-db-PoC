using Core.Ai;
using Core.Ai.Constants;
using Core.Ai.Extensions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Core.Ai.Tests;

public class ConfigurationGuardrailTests
{
    [Fact]
    public void GetOrThrowValueForKey_ReturnsConfiguredValue()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [LmStudioRequirements.ModelId] = "local-model"
            })
            .Build();

        var value = config.GetOrThrowValueForKey<string>(LmStudioRequirements.ModelId);

        Assert.Equal("local-model", value);
    }

    [Fact]
    public void GetOrThrowValueForKey_ThrowsKeyNotFound_WhenKeyMissing()
    {
        var config = new ConfigurationBuilder().Build();

        var ex = Assert.Throws<KeyNotFoundException>(
            () => config.GetOrThrowValueForKey<string>(WeaviateRequirements.DatabaseUrl));

        Assert.Contains(WeaviateRequirements.DatabaseUrl, ex.Message);
    }

    [Fact]
    public void AddSelfHostedCoreAi_ThrowsNotImplemented_WhenSelfHostedIsFalse()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [LmStudioRequirements.IsSelfHosted] = "false"
            })
            .Build();

        var services = new ServiceCollection();

        Assert.Throws<NotImplementedException>(() =>
            services.AddSelfHostedCoreAi(config, NullLogger<ConfigurationGuardrailTests>.Instance));
    }

    [Fact]
    public void AddSelfHostedCoreAi_RegistersAgentAndChatClientOffline_WhenRequiredKeysExist()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [LmStudioRequirements.IsSelfHosted] = "true",
                [LmStudioRequirements.ModelId] = "local-model",
                [LmStudioRequirements.ServiceEndpoint] = "http://127.0.0.1:1234/v1",
                [WeaviateRequirements.DatabaseUrl] = "http://127.0.0.1:8080"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSelfHostedCoreAi(config, NullLogger<ConfigurationGuardrailTests>.Instance);

        using var provider = services.BuildServiceProvider();
        var chatClient = provider.GetService<IChatClient>();
        var agent = provider.GetService<AIAgent>();

        Assert.NotNull(chatClient);
        Assert.NotNull(agent);
        Assert.Equal("ContextAwardAgent", agent!.Name);
    }
}
