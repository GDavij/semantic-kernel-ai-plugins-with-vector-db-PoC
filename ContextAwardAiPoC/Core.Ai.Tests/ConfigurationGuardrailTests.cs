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

public sealed class ConfigurationGuardrailTests
{
    [Fact]
    public void GetOrThrowValueForKey_ShouldReturnConfiguredValue_WhenKeyExists()
    {
        // Arrange
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [LmStudioRequirements.ModelId] = "local-model"
            })
            .Build();

        // Act
        var value = config.GetOrThrowValueForKey<string>(LmStudioRequirements.ModelId);

        // Assert
        Assert.Equal("local-model", value);
    }

    [Fact]
    public void GetOrThrowValueForKey_ShouldThrowKeyNotFound_WhenKeyIsMissing()
    {
        // Arrange
        var config = new ConfigurationBuilder().Build();

        // Act
        var ex = Assert.Throws<KeyNotFoundException>(
            () => config.GetOrThrowValueForKey<string>(WeaviateRequirements.DatabaseUrl));

        // Assert
        Assert.Contains(WeaviateRequirements.DatabaseUrl, ex.Message);
    }

    [Fact]
    public void AddSelfHostedCoreAi_ShouldThrowNotImplemented_WhenSelfHostedIsFalse()
    {
        // Arrange
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [LmStudioRequirements.IsSelfHosted] = "false"
            })
            .Build();
        var services = new ServiceCollection();

        // Act & Assert
        Assert.Throws<NotImplementedException>(() =>
            services.AddSelfHostedCoreAi(config, NullLogger<ConfigurationGuardrailTests>.Instance));
    }

    [Fact]
    public void AddSelfHostedCoreAi_ShouldRegisterAgentAndChatClientOffline_WhenRequiredKeysExist()
    {
        // Arrange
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

        // Act
        services.AddSelfHostedCoreAi(config, NullLogger<ConfigurationGuardrailTests>.Instance);
        using var provider = services.BuildServiceProvider();
        var chatClient = provider.GetService<IChatClient>();
        var agent = provider.GetService<AIAgent>();

        // Assert
        Assert.NotNull(chatClient);
        Assert.NotNull(agent);
        Assert.Equal("ContextAwardAgent", agent!.Name);
    }
}
