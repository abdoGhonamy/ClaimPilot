using System.Text;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

using ClaimPilot.Application.Interfaces.AI;
using ClaimPilot.Application.Interfaces.Documents;
using ClaimPilot.Infrastructure.Data;
using ClaimPilot.Infrastructure.Repositories;
using ClaimPilot.Infrastructure.Services;
using ClaimPilot.Infrastructure.Services.Documents;

namespace ClaimPilot.Tests.Rev2.Ingestion;

public sealed class PostgresIngestionTestFixture : IAsyncLifetime
{
    private string _adminConnectionString = string.Empty;
    private string _databaseName = string.Empty;
    private NpgsqlDataSource? _dataSource;

    public string ConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        var rawConnection = Environment.GetEnvironmentVariable("CLAIMPILOT_TEST_DB");
        if (string.IsNullOrWhiteSpace(rawConnection))
        {
            throw new InvalidOperationException(
                "CLAIMPILOT_TEST_DB is not set. PostgreSQL persistence tests (Category=Postgres) require a disposable PostgreSQL + pgvector database and must fail when unavailable.");
        }

        var baseBuilder = new NpgsqlConnectionStringBuilder(rawConnection);
        _databaseName = $"claimpilot_rev2_ing_{Guid.NewGuid():N}";

        var adminBuilder = new NpgsqlConnectionStringBuilder(rawConnection)
        {
            Database = string.IsNullOrWhiteSpace(baseBuilder.Database) ? "postgres" : baseBuilder.Database
        };
        _adminConnectionString = adminBuilder.ConnectionString;

        // Create a fresh disposable database on the test server.
        await using (var adminConn = new NpgsqlConnection(_adminConnectionString))
        {
            await adminConn.OpenAsync();
            await using var createCmd = adminConn.CreateCommand();
            createCmd.CommandText = $"CREATE DATABASE \"{_databaseName}\";";
            await createCmd.ExecuteNonQueryAsync();
        }

        var testBuilder = new NpgsqlConnectionStringBuilder(rawConnection)
        {
            Database = _databaseName
        };
        ConnectionString = testBuilder.ConnectionString;

        // Enable pgvector before running EF Core migrations.
        await using (var dbConn = new NpgsqlConnection(ConnectionString))
        {
            await dbConn.OpenAsync();
            await using var extCmd = dbConn.CreateCommand();
            extCmd.CommandText = "CREATE EXTENSION IF NOT EXISTS vector;";
            await extCmd.ExecuteNonQueryAsync();
        }

        var dataSourceBuilder = new NpgsqlDataSourceBuilder(ConnectionString);
        dataSourceBuilder.UseVector();
        _dataSource = dataSourceBuilder.Build();

        await using var migrationCtx = CreateDbContext();
        await migrationCtx.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
            _dataSource = null;
        }

        NpgsqlConnection.ClearAllPools();

        if (!string.IsNullOrWhiteSpace(_adminConnectionString) && !string.IsNullOrWhiteSpace(_databaseName))
        {
            try
            {
                await using var adminConn = new NpgsqlConnection(_adminConnectionString);
                await adminConn.OpenAsync();
                await using var dropCmd = adminConn.CreateCommand();
                dropCmd.CommandText = $"DROP DATABASE IF EXISTS \"{_databaseName}\" WITH (FORCE);";
                await dropCmd.ExecuteNonQueryAsync();
            }
            catch
            {
                // Best-effort cleanup of disposable test database.
            }
        }
    }

    public AppDbContext CreateDbContext(params IInterceptor[] interceptors)
    {
        if (_dataSource is null)
            throw new InvalidOperationException("PostgresIngestionTestFixture has not been initialized.");

        var builder = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(_dataSource, npgsql =>
            {
                npgsql.MigrationsAssembly(typeof(AppDbContext).Assembly.FullName);
                npgsql.UseVector();
            });

        if (interceptors.Length > 0)
            builder.AddInterceptors(interceptors);

        return new AppDbContext(builder.Options);
    }

    public DocumentIngestionService CreateIngestionService(
        AppDbContext db,
        IEmbeddingProviderResolver resolver,
        IEnumerable<IFileTextExtractor>? extractors = null,
        IChunkingStrategy? chunking = null,
        IConfiguration? configuration = null)
    {
        var policyRepo = new PolicyRepository(db);
        var chunkRepo = new ChunkRepository(db);
        var effectiveExtractors = extractors ?? new IFileTextExtractor[]
        {
            new PdfTextExtractor(),
            new MarkdownTextExtractor(),
            new DocxTextExtractor()
        };
        var effectiveChunking = chunking ?? new StructuralChunkingStrategy();

        return new DocumentIngestionService(
            db,
            policyRepo,
            chunkRepo,
            resolver,
            effectiveExtractors,
            effectiveChunking,
            NullLogger<DocumentIngestionService>.Instance,
            configuration);
    }
}

internal sealed class StubEmbeddingProvider : IEmbeddingProvider
{
    private int _batchCalls;

    public string ProviderName { get; }
    public string ModelName { get; }
    public int BatchCalls => Volatile.Read(ref _batchCalls);
    public Func<IReadOnlyList<string>, CancellationToken, Task<EmbeddingResult[]>>? BatchHandler { get; set; }

#pragma warning disable CS0067
    public event UsageRecordedHandler? UsageRecorded;
#pragma warning restore CS0067

    public StubEmbeddingProvider(string providerName, string modelName, float seedOffset = 0.01f)
    {
        ProviderName = providerName;
        ModelName = modelName;
        BatchHandler = (texts, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            var results = texts.Select(t =>
                new EmbeddingResult(MakeVector(t, seedOffset), t.Length / 4, ModelName, ProviderName)).ToArray();
            return Task.FromResult(results);
        };
    }

    public async Task<EmbeddingResult> EmbedAsync(string text, CancellationToken ct)
        => (await EmbedBatchAsync(new[] { text }, ct))[0];

    public Task<EmbeddingResult[]> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        Interlocked.Increment(ref _batchCalls);
        return BatchHandler!(texts, ct);
    }

    public static float[] MakeVector(string text, float offset)
    {
        var vec = DeterministicEmbeddingGenerator.Generate($"{offset}:{text}");
        return vec;
    }

    public static StubEmbeddingProvider Failing(string providerName, string modelName, string message = "Provider offline")
        => new(providerName, modelName)
        {
            BatchHandler = (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                throw new HttpRequestException(message);
            }
        };
}

internal sealed class StubEmbeddingProviderResolver : IEmbeddingProviderResolver
{
    public IEmbeddingProvider Ollama { get; set; }
    public IEmbeddingProvider Gemini { get; set; }

    public StubEmbeddingProviderResolver(IEmbeddingProvider ollama, IEmbeddingProvider gemini)
    {
        Ollama = ollama;
        Gemini = gemini;
    }

    public IEmbeddingProvider Get(AiPipeline pipeline)
        => pipeline == AiPipeline.Gemini ? Gemini : Ollama;
}

internal sealed class StubPayloadChunkingStrategy : IChunkingStrategy
{
    private readonly IReadOnlyList<IngestedChunkPayload> _payloads;

    public StubPayloadChunkingStrategy(params IngestedChunkPayload[] payloads)
        => _payloads = payloads;

    public IReadOnlyList<IngestedChunkPayload> Chunk(ExtractedDocument document) => _payloads;
}

internal sealed class ThrowingSaveChangesInterceptor : SaveChangesInterceptor
{
    private readonly Func<Exception> _exceptionFactory;

    public ThrowingSaveChangesInterceptor(Func<Exception> exceptionFactory)
        => _exceptionFactory = exceptionFactory;

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
        => throw _exceptionFactory();
}

internal sealed class SynchronizedFirstSaveInterceptor : SaveChangesInterceptor
{
    private readonly Barrier _barrier;
    private int _signaled;

    public SynchronizedFirstSaveInterceptor(Barrier barrier) => _barrier = barrier;

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _signaled, 1) == 0)
        {
            _barrier.SignalAndWait(TimeSpan.FromSeconds(15), cancellationToken);
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}

internal static class TestStreamHelper
{
    public static MemoryStream Utf8Stream(string text)
        => new(Encoding.UTF8.GetBytes(text));
}
