using ClaimPilot.Application.Interfaces.AI;
using ClaimPilot.Infrastructure.Services;

namespace ClaimPilot.Tests.Rev2.Providers;

public sealed class IndexTests
{
    [Fact]
    public async Task MatchOnlyTheExactVersionProviderAndModelBeforeCallingAnEmbeddingApi()
    {
        using var rig = new ProviderRig();
        await rig.Forwarder.StartAsync(default);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var d = Guid.NewGuid();
        var indexed = new HashSet<(Guid, string, string)>
        {
            (a, "gemini", "g-model"), (b, "ollama", "o-model"),
            (c, "gemini", "old-model"), (d, "ollama", "deterministic-local-fallback")
        };
        async Task<string?> ForVersion(Guid id)
        {
            using var scope = rig.Pipeline.BeginRun(id.ToString());
            var result = await rig.Selector.SelectAsync(id, "flood",
                (version, provider, model, _) => Task.FromResult(indexed.Contains((version, provider, model))), default);
            return result?.Provider;
        }

        Assert.Equal("gemini", await ForVersion(a));
        Assert.Equal("ollama", await ForVersion(b));
        Assert.Null(await ForVersion(c));
        Assert.Null(await ForVersion(d));
        Assert.Equal(2, rig.Calls.Count);
        Assert.Equal(new[] { a.ToString(), b.ToString() }, rig.Records.Select(r => r.RunId));
    }

    [Theory]
    [InlineData(AiPipeline.Gemini)]
    [InlineData(AiPipeline.Ollama)]
    public async Task ValidateWholeBatchBeforeSendingAndCheckReturnedDimensions(AiPipeline provider)
    {
        using var rig = new ProviderRig();
        await rig.Forwarder.StartAsync(default);
        using var scope = rig.Pipeline.BeginRun("batch");
        var leaf = rig.Embeddings.Get(provider);
        await Assert.ThrowsAsync<ArgumentException>(() => leaf.EmbedBatchAsync(["ok", " "], default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => leaf.EmbedBatchAsync(["ok"], new CancellationToken(true)));
        Assert.Empty(rig.Calls);
        var batch = await leaf.EmbedBatchAsync(["first", "second"], default);
        Assert.Equal(2, batch.Length);
        Assert.All(batch, x => Assert.Equal(768, x.Vector.Length));
        rig.Respond = (_, _) => ProviderRig.Text(provider == AiPipeline.Gemini
            ? """{"embedding":{"values":[1,2]}}""" : """{"embedding":[]}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => leaf.EmbedAsync("bad", default));
        Assert.Equal(3, rig.Calls.Count);
        Assert.Equal(3, rig.Records.Count);
    }

    [Fact]
    public async Task CancellingTheEmbeddingCallDoesNotSelectAnotherProvider()
    {
        using var rig = new ProviderRig();
        using var scope = rig.Pipeline.BeginRun();
        using var cts = new CancellationTokenSource();
        rig.Respond = (_, _) => { cts.Cancel(); throw new OperationCanceledException(cts.Token); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Selector.SelectAsync(
            Guid.NewGuid(), "fire", (_, _, _, _) => Task.FromResult(true), cts.Token));
        Assert.Single(rig.Calls);
        Assert.Equal(AiPipeline.Gemini, rig.Pipeline.Current);
    }
}
