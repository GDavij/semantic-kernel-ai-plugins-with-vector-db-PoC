using Core.Ai;
using Infra.OpenTelemetry;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var hostBuilder = Host.CreateDefaultBuilder(args)
    .ConfigureAppConfiguration((_, config) =>
    {
        config.AddJsonFile("appsettings.json", optional: true, reloadOnChange: false);

        var environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production";
        config.AddJsonFile($"appsettings.{environment}.json", optional: true, reloadOnChange: false);
        config.AddEnvironmentVariables();
        config.AddUserSecrets<Program>();
    });

hostBuilder.ConfigureLogging(loggingBuilder =>
{
    loggingBuilder.AddConsole();
    loggingBuilder.ConfigureTracingWithOpenTelemetryProvider();
});

hostBuilder.ConfigureServices((context, services) =>
{
    services.AddLogging(cfg => cfg.AddConsole().AddDebug().AddOpenTelemetry());
    using var tempProvider = services.BuildServiceProvider();
    var logger = tempProvider.GetRequiredService<ILogger<Program>>();
    services.AddSelfHostedCoreAi(context.Configuration, logger);
});

var host = hostBuilder.Build();
var logger = host.Services.GetRequiredService<ILogger<Program>>();
var agent = host.Services.GetRequiredService<AIAgent>();

var singleShot = args.Contains("--smoke");
var prompt = args.FirstOrDefault(a => !a.StartsWith("--"))
    ?? "Reply with 'OK' and confirm you are ready to manage tasks.";

if (singleShot)
{
    var response = await agent.RunAsync(prompt);
    Console.WriteLine($"AI Response: {response}");
    Console.Out.Flush();
    return;
}

using var cancellationTokenSource = new CancellationTokenSource();
while (!cancellationTokenSource.IsCancellationRequested)
{
    try
    {
        Console.WriteLine("Enter your question (or type 'exit' to quit):");
        var userInput = Console.ReadLine();

        if (string.IsNullOrWhiteSpace(userInput) || userInput.Equals("exit", StringComparison.OrdinalIgnoreCase))
        {
            break;
        }

        var response = await agent.RunAsync(userInput, cancellationToken: cancellationTokenSource.Token);
        Console.WriteLine($"AI Response: {response}");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Agent execution failed.");
        break;
    }
}
