using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAI;
using WarehouseAssistant.Application.Agent;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Application.Privacy;
using WarehouseAssistant.Infrastructure.Privacy;
using WarehouseAssistant.Infrastructure.Resilience;
using WarehouseAssistant.Infrastructure.Tools;

namespace WarehouseAssistant.Infrastructure;

public static class AgentRegistration
{
    /// <summary>
    /// Registers the Phase 2 agent. It is OPT-IN: without <c>ConnectionStrings:Warehouse</c> nothing is registered, the Phase 1
    /// endpoints behave exactly as before, and the agent endpoint reports that it is not configured.
    /// The connection string is a SQL Server Express/Windows-authentication string by default and holds no secret.
    /// </summary>
    public static IServiceCollection AddWarehouseAgent(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<AgentOptions>().Bind(config.GetSection(AgentOptions.Section)).ValidateDataAnnotations().ValidateOnStart();

        var connectionString = config.GetConnectionString("Warehouse");
        if (string.IsNullOrWhiteSpace(connectionString)) return services;

        services.AddSingleton(new AgentDataTools(new WarehouseTools(connectionString).CreateTools().Cast<AITool>().ToList()));

        services.AddSingleton(sp =>
        {
            var chat = sp.GetRequiredService<IOptions<ChatModelOptions>>().Value;
            var agent = sp.GetRequiredService<IOptions<AgentOptions>>().Value;
            var model = string.IsNullOrWhiteSpace(agent.Model) ? chat.Model : agent.Model;

            // The SDK's own retry is switched off: the rate-limit client below is the single retry policy, so waits are
            // predictable, honour the provider's hint, and are bounded by the request timeout.
            var real = new OpenAIClient(new ApiKeyCredential(chat.ApiKey), new OpenAIClientOptions
            {
                Endpoint = new Uri(chat.Endpoint),
                RetryPolicy = new ClientRetryPolicy(0),
                NetworkTimeout = TimeSpan.FromSeconds(agent.TimeoutSeconds),
            }).GetChatClient(model).AsIChatClient();

            // Redaction sits directly above the provider client, so tool arguments and tool RESULTS are redacted on every step
            // of the loop; retry sits above redaction, so each attempt is redacted and audited.
            var redacting = new RedactingChatClient(real, sp.GetRequiredService<IPiiRedactor>());
            var retrying = new RateLimitRetryChatClient(redacting, agent.RateLimitRetries,
                TimeSpan.FromSeconds(agent.RateLimitBaseDelaySeconds), TimeSpan.FromSeconds(agent.RateLimitMaxDelaySeconds),
                sp.GetService<ILoggerFactory>()?.CreateLogger<RateLimitRetryChatClient>());
            return new AgentChatClient(retrying);
        });

        services.AddSingleton<AgentService>();
        return services;
    }
}
