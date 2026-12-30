using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using ClaimPilot.Application.Interfaces.AI;
using ClaimPilot.Application.Interfaces.Repositories;
using ClaimPilot.Infrastructure;
using ClaimPilot.Infrastructure.Services;

namespace ClaimPilot.Tests.Rev2.Providers;

// Exercise the production service registrations without starting the API, Redis or seeder.
internal sealed class ProviderRig : IDisposable
{
    private readonly ServiceProvider _services;
    public readonly ConcurrentQueue<(string Leaf, string Body)> Calls = new();
    public readonly ConcurrentQueue<UsageRecordEntry> Records = new();
    public Func<string, string, HttpResponseMessage> Respond = Success;
    public IAiPipelineContext Pipeline => _services.GetRequiredService<IAiPipelineContext>();
    public ILLMProvider Chat => _services.GetRequiredService<ILLMProvider>();
    public IEmbeddingProviderResolver Embeddings => _services.GetRequiredService<IEmbeddingProviderResolver>();
    public QueryEmbeddingSelector Selector => new(Embeddings, Pipeline, NullLogger.Instance);
    public UsageEventForwarder Forwarder => _services.GetRequiredService<UsageEventForwarder>();

    public ProviderRig(string primary = "Gemini", IUsageRepository? store = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AI:Provider"] = primary, ["Gemini:ApiKey"] = "offline-stub",
            ["Gemini:EmbeddingModel"] = "g-model", ["Ollama:EmbeddingModel"] = "o-model"
        }).Build();
        var services = new ServiceCollection().AddLogging().AddInfrastructure(config);
        foreach (var leaf in new[] { nameof(GeminiLLMProvider), nameof(OllamaLLMProvider),
                     nameof(GeminiEmbeddingProvider), nameof(OllamaEmbeddingProvider) })
            services.AddHttpClient(leaf).ConfigurePrimaryHttpMessageHandler(() => new Stub(this, leaf));
        services.AddSingleton<IUsageRepository>(new Sink(Records, store));
        _services = services.BuildServiceProvider(validateScopes: true);
    }

    public void Dispose() => _services.Dispose();

    public static HttpResponseMessage Text(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    public static HttpResponseMessage Success(string leaf, string body)
    {
        var vector = Enumerable.Repeat(0.25f, 768);
        return leaf switch
        {
            nameof(GeminiEmbeddingProvider) => Text(JsonSerializer.Serialize(new { embedding = new { values = vector } })),
            nameof(OllamaEmbeddingProvider) => Text(JsonSerializer.Serialize(new { embedding = vector, prompt_eval_count = 7 })),
            nameof(GeminiLLMProvider) => Text("""{"candidates":[{"content":{"parts":[{"text":"Fire [source: Limits/C.1]"}]}}],"usageMetadata":{"promptTokenCount":4,"candidatesTokenCount":2,"totalTokenCount":9}}"""),
            _ => Text("""{"message":{"content":"Fire [source: Limits/C.1]"},"prompt_eval_count":5,"eval_count":3}""")
        };
    }

    private sealed class Stub(ProviderRig rig, string leaf) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            rig.Calls.Enqueue((leaf, body));
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            return rig.Respond(leaf, body);
        }
    }

    private sealed class Sink(ConcurrentQueue<UsageRecordEntry> rows, IUsageRepository? store) : IUsageRepository
    {
        public async Task AddAsync(UsageRecordEntry entry, CancellationToken ct)
        {
            await Task.Yield();
            if (store is not null) await store.AddAsync(entry, ct);
            rows.Enqueue(entry);
        }
        public Task<IReadOnlyList<UsageRecordEntry>> GetByRunAsync(string runId, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<decimal> SumRunCostAsync(string runId, CancellationToken ct) => throw new NotSupportedException();
    }
}
