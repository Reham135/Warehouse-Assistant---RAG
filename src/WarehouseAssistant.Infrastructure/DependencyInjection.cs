using System.ClientModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenAI;
using Qdrant.Client;
using WarehouseAssistant.Application;
using WarehouseAssistant.Application.Answering;
using WarehouseAssistant.Application.Audit;
using WarehouseAssistant.Application.Privacy;
using WarehouseAssistant.Application.Ingestion;
using WarehouseAssistant.Application.Options;
using WarehouseAssistant.Application.Retrieval;
using WarehouseAssistant.Infrastructure.Audit;
using WarehouseAssistant.Infrastructure.Privacy;
using WarehouseAssistant.Infrastructure.Qdrant;
using WarehouseAssistant.Infrastructure.Resilience;

namespace WarehouseAssistant.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddWarehouseAssistantOptions(this IServiceCollection services, IConfiguration config)
    {
        // ValidateOnStart: a bad config fails at boot, not on the first request.
        services.AddOptions<ChatModelOptions>().Bind(config.GetSection(ChatModelOptions.Section)).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<EmbeddingOptions>().Bind(config.GetSection(EmbeddingOptions.Section)).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<QdrantOptions>().Bind(config.GetSection(QdrantOptions.Section)).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<RagOptions>().Bind(config.GetSection(RagOptions.Section)).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<PathsOptions>().Bind(config.GetSection(PathsOptions.Section)).ValidateDataAnnotations().ValidateOnStart();
        return services;
    }

    public static IServiceCollection AddWarehouseAssistantServices(this IServiceCollection services)
    {
        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<IOptions<QdrantOptions>>().Value;
            return new QdrantClient(o.Host, o.GrpcPort, o.UseTls, o.ApiKey);
        });
        services.AddSingleton<IVectorStore, QdrantVectorStore>();

        // Any OpenAI-compatible endpoint (Ollama /v1, OpenAI, ...). Provider switch = configuration only.
        // Data-protection layer: the ONLY registered chat/embedding clients are the redacting decorators, so no code path
        // (ingestion, retrieval, answering, the eval harness) can reach a provider without passing through redaction.
        services.AddSingleton<IPiiRedactor, RegexPiiRedactor>();

        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
            var client = new OpenAIClient(new ApiKeyCredential(o.ApiKey), new OpenAIClientOptions { Endpoint = new Uri(o.Endpoint), RetryPolicy = o.ForbiddenRetries > 0 ? new RetryOnForbiddenPolicy(o.ForbiddenRetries, TimeSpan.FromMilliseconds(o.ForbiddenRetryDelayMs)) : null });
            IEmbeddingGenerator<string, Embedding<float>> generator = client.GetEmbeddingClient(o.Model).AsIEmbeddingGenerator();
            if (o.MaxInputsPerMinute > 0) generator = new ThrottlingEmbeddingGenerator(generator, o.MaxInputsPerMinute, scope: $"{o.Model}|{new Uri(o.Endpoint).Host}");
            if (!string.IsNullOrWhiteSpace(o.CacheDirectory))
                generator = new CachingEmbeddingGenerator(generator, o.CacheDirectory, $"{o.Model}|{new Uri(o.Endpoint).Host}");
            // Outermost, so every layer below (cache keys, throttle, wire) only ever sees redacted text.
            return new RedactingEmbeddingGenerator(generator, sp.GetRequiredService<IPiiRedactor>());
        });

        services.AddSingleton<IChatClient>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<ChatModelOptions>>().Value;
            var client = new OpenAIClient(new ApiKeyCredential(o.ApiKey), new OpenAIClientOptions { Endpoint = new Uri(o.Endpoint) });
            return new RedactingChatClient(client.GetChatClient(o.Model).AsIChatClient(), sp.GetRequiredService<IPiiRedactor>());
        });

        services.AddSingleton<IAuditLog, FileAuditLog>();

        services.AddSingleton<IngestionService>();
        services.AddSingleton<RetrievalService>();
        services.AddSingleton<AnswerService>();
        return services;
    }
}
