using System.ClientModel;
using Core.Ai.Constants;
using Core.Ai.Extensions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenAI;
using OpenAI.Chat;

namespace Core.Ai;

public static class DependencyInjection
{
    public static IServiceCollection AddSelfHostedCoreAi<T>(
        this IServiceCollection services,
        IConfiguration configuration,
        ILogger<T> logger)
    {
        if (configuration.GetOrThrowValueForKey<bool>(LmStudioRequirements.IsSelfHosted) is false)
        {
            logger.LogError(
                "Self-hosted LM Studio is not enabled in the configuration. Set 'IsSelfHosted' to true.");
            throw new NotImplementedException("Only self-hosted LM Studio is supported at this time.");
        }

        logger.LogInformation("Verifying LM Studio configuration...");
        var modelId = configuration.GetOrThrowValueForKey<string>(LmStudioRequirements.ModelId);
        var endpoint = configuration.GetOrThrowValueForKey<string>(LmStudioRequirements.ServiceEndpoint);
        var apiKey = configuration.GetValue<string>(LmStudioRequirements.ApiKey);
        var credentialKey = string.IsNullOrWhiteSpace(apiKey) ? "lm-studio" : apiKey;

        // Validate Weaviate URL requirement early.
        _ = configuration.GetOrThrowValueForKey<string>(WeaviateRequirements.DatabaseUrl);

        logger.LogInformation("Configuring Microsoft Agent Framework with LM Studio model {ModelId} at {Endpoint}", modelId, endpoint);

        services.AddSingleton(sp =>
        {
            var client = new OpenAIClient(
                new ApiKeyCredential(credentialKey),
                new OpenAIClientOptions { Endpoint = new Uri(endpoint) });

            return client.GetChatClient(modelId);
        });

        services.AddSingleton<IChatClient>(sp =>
            sp.GetRequiredService<ChatClient>().AsIChatClient());

        services.AddTransient<AIAgent>(sp =>
        {
            var chatClient = sp.GetRequiredService<ChatClient>();
            var tools = sp.GetServices<AITool>().ToList();
            var loggerFactory = sp.GetService<ILoggerFactory>();

            return chatClient.AsAIAgent(
                instructions: "You are a helpful assistant that can manage tasks using the available tools.",
                name: "ContextAwardAgent",
                description: "Context-aware assistant backed by Microsoft Agent Framework and LM Studio.",
                tools: tools.Count > 0 ? tools : null,
                loggerFactory: loggerFactory,
                services: sp);
        });

        return services;
    }
}
