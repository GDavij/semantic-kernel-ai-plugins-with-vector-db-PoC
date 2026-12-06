using Core.Ai;
using Core.Ai.Constants;
using Core.Ai.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;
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
                [OllamaRequirements.OllamaModelId] = "llama3.2"
            })
            .Build();

        var value = config.GetOrThrowValueForKey<string>(OllamaRequirements.OllamaModelId);

        Assert.Equal("llama3.2", value);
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
                [OllamaRequirements.IsSelfHosted] = "false"
            })
            .Build();

        var services = new ServiceCollection();

        Assert.Throws<NotImplementedException>(() =>
            services.AddSelfHostedCoreAi(config, NullLogger<ConfigurationGuardrailTests>.Instance));
    }

    [Fact]
    public void AddSelfHostedCoreAi_RegistersKernelOffline_WhenRequiredKeysExist()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [OllamaRequirements.IsSelfHosted] = "true",
                [OllamaRequirements.OllamaModelId] = "llama3.2",
                [OllamaRequirements.ServiceEndpoint] = "http://127.0.0.1:11434",
                [WeaviateRequirements.DatabaseUrl] = "http://127.0.0.1:8080"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSelfHostedCoreAi(config, NullLogger<ConfigurationGuardrailTests>.Instance);

        using var provider = services.BuildServiceProvider();
        var kernel = provider.GetService<Kernel>();
        var plugins = provider.GetService<KernelPluginCollection>();

        Assert.NotNull(kernel);
        Assert.NotNull(plugins);
    }
}
