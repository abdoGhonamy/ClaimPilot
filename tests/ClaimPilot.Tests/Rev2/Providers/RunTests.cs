using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

using ClaimPilot.Application.Interfaces.AI;
using ClaimPilot.Application.Interfaces.Retrieval;
using ClaimPilot.Application.Services;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Exceptions;
using ClaimPilot.Domain.Services;
using ClaimPilot.Infrastructure.Services;

namespace ClaimPilot.Tests.Rev2.Providers;

public sealed class RunTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task NoDateUsesClockAndIgnoresDraftRetiredAndFuture()
    {
        var trap = TestCorpus.BuildAutoVersionTrap();
        var retrieval = new FakeRetrievalService([]);
        var clock = new Clock(new DateTimeOffset(2023, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var service = new AskService(retrieval, new FakeLLMProvider(), new FakePolicyRepository(trap.Policy),
            new FakeTraceService(), new FakeUsageTracker(), new AiPipelineContext(), NullLogger<AskService>.Instance, clock);
        await service.AskAsync("fire", trap.Policy.PolicyNumber, null, default);
        Assert.Equal(trap.V1.Id, retrieval.LastQuery!.PolicyVersionId);
        trap.V2.EffectiveDate = trap.V1.EffectiveDate;
        Assert.Same(trap.V2, ApplicableVersionRule.Select(trap.Policy.Versions, trap.V1.EffectiveDate));
        trap.V2.Status = PolicyVersionStatus.Draft;
        Assert.Same(trap.V1, ApplicableVersionRule.Select(trap.Policy.Versions, null, clock));
        trap.V1.Status = PolicyVersionStatus.Retired;
        await Assert.ThrowsAsync<PolicyVersionNotFoundException>(
            () => service.AskAsync("fire", trap.Policy.PolicyNumber, null, default));
        Assert.Equal(1, retrieval.RetrieveCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenerationFailureFetchesNewEvidenceOnOriginalVersionOnce(bool secondFails)
    {
        using var rig = new ProviderRig();
        await rig.Forwarder.StartAsync(default);
        var trap = TestCorpus.BuildAutoVersionTrap();
        var retrieval = new Evidence(rig.Pipeline);
        rig.Respond = (leaf, body) =>
        {
            // A concurrent policy change must not cause the restart to resolve again.
            trap.Policy.Versions.Clear();
            return leaf.StartsWith("Gemini") || secondFails
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : ProviderRig.Success(leaf, body);
        };
        var service = new AskService(retrieval, rig.Chat, new FakePolicyRepository(trap.Policy),
            new FakeTraceService(), new FakeUsageTracker(), rig.Pipeline, NullLogger<AskService>.Instance);
        var result = await service.AskAsync("fire", trap.Policy.PolicyNumber, new DateTime(2023, 1, 1), default);

        Assert.Equal(secondFails, result.Refused);
        Assert.Equal(new[] { trap.V1.Id, trap.V1.Id }, retrieval.Versions);
        Assert.Collection(rig.Calls,
            first => Assert.Contains("Gemini evidence", first.Body),
            second =>
            {
                Assert.Contains("Ollama evidence", second.Body);
                Assert.DoesNotContain("Gemini evidence", second.Body);
            });
        Assert.Equal(2, rig.Records.Count);
        Assert.All(rig.Records, r => Assert.Equal(result.RunId, r.RunId));
        Assert.Null(rig.Pipeline.RunId);
        Assert.Equal(AiPipeline.Gemini, rig.Pipeline.Current);
    }

    private sealed class Evidence(IAiPipelineContext pipeline) : IRetrievalService
    {
        public List<Guid> Versions { get; } = [];
        public async Task<RetrievalResult> RetrieveAsync(RetrievalQuery query, CancellationToken ct)
        {
            await Task.Yield();
            Versions.Add(query.PolicyVersionId);
            return new RetrievalResult
            {
                Chunks = [Chunk.Make(new DateTime(2022, 1, 1), 1, "Limits", $"Fire {pipeline.Current} evidence")],
                RetrievalTraceId = pipeline.RunId!, Sufficient = true
            };
        }

        public Task<AskResult> AskAsync(string question, string policyNumber, DateTime? incidentDate, CancellationToken ct)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task ConcurrentRunsIsolateFallbackAndCountEachAttemptOnce()
    {
        using var rig = new ProviderRig();
        await rig.Forwarder.StartAsync(default);
        await rig.Forwarder.StartAsync(default);
        rig.Respond = (leaf, body) => leaf == nameof(GeminiEmbeddingProvider) && body.Contains("offline")
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : ProviderRig.Success(leaf, body);
        using var outer = rig.Pipeline.BeginRun("parent", "parent-correlation");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Run(string id, AiPipeline expected)
        {
            using var scope = rig.Pipeline.BeginRun(id, "correlation-" + id);
            await ready.Task;
            var vector = await rig.Selector.SelectAsync(Guid.NewGuid(), id, (_, _, _, _) => Task.FromResult(true), default);
            Assert.Equal(expected, rig.Pipeline.Current);
            var result = await rig.Chat.CompleteAsync("system", "prompt", null, default);
            Assert.Equal(vector!.Provider, result.Provider);
            Assert.Equal(id, rig.Pipeline.RunId);
        }
        var offline = Run("offline", AiPipeline.Ollama);
        var online = Run("online", AiPipeline.Gemini);
        ready.SetResult();
        await Task.WhenAll(offline, online);

        Assert.Equal("parent", rig.Pipeline.RunId);
        Assert.Equal(AiPipeline.Gemini, rig.Pipeline.Current);
        Assert.Equal(5, rig.Calls.Count);
        Assert.Equal(5, rig.Records.Count);
        Assert.Equal(3, rig.Records.Count(r => r.RunId == "offline"));
        Assert.Equal(2, rig.Records.Count(r => r.RunId == "online"));
        Assert.All(rig.Records, r => Assert.Equal("correlation-" + r.RunId, r.CorrelationId));
        Assert.Contains(rig.Records, r => r.RunId == "online" && r.InputTokens == 4 && r.OutputTokens == 2 && r.TotalTokens == 9);
        Assert.Contains(rig.Records, r => r.RunId == "offline" && r.TotalTokens == 8);
    }

    [Fact]
    public async Task SelectedOllamaBypassesGeminiForBothEntryPoints()
    {
        using var rig = new ProviderRig("Ollama");
        await rig.Forwarder.StartAsync(default);
        using var scope = rig.Pipeline.BeginRun("selected");
        await rig.Chat.CompleteAsync("system", "prompt", null, default);
        var text = "";
        await foreach (var part in rig.Chat.StreamCompleteAsync("system", "prompt", null, default)) text += part.Text;
        Assert.Equal("Fire [source: Limits/C.1]", text);
        Assert.Equal(2, rig.Calls.Count);
        Assert.All(rig.Calls, x => Assert.Equal(nameof(OllamaLLMProvider), x.Leaf));
        Assert.Equal(2, rig.Records.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StreamMayOnlySwitchBeforeFirstOutput(bool interrupted)
    {
        using var rig = new ProviderRig();
        await rig.Forwarder.StartAsync(default);
        using var scope = rig.Pipeline.BeginRun("stream");
        rig.Respond = (leaf, body) => leaf.StartsWith("Gemini")
            ? ProviderRig.Text((interrupted ? "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"first\"}]}}]}\n" : "") + "data: {broken}\n")
            : ProviderRig.Success(leaf, body);
        var text = "";
        async Task Read()
        {
            await foreach (var part in rig.Chat.StreamCompleteAsync("system", "prompt", null, default))
                text += part.Text;
        }
        if (interrupted) await Assert.ThrowsAnyAsync<JsonException>(Read);
        else await Read();
        Assert.Equal(interrupted ? "first" : "Fire [source: Limits/C.1]", text);
        Assert.Equal(interrupted ? 1 : 2, rig.Calls.Count);
        Assert.Equal(rig.Calls.Count, rig.Records.Count);
    }

    [Fact]
    public async Task DisposingStreamAfterOneFragmentRecordsUsageOnceWithoutReplay()
    {
        using var rig = new ProviderRig();
        await rig.Forwarder.StartAsync(default);
        using var scope = rig.Pipeline.BeginRun("partial");
        rig.Respond = (_, _) => ProviderRig.Text(
            """data: {"candidates":[{"content":{"parts":[{"text":"first"}]}}],"usageMetadata":{"totalTokenCount":7}}""" + "\ndata: {broken}\n");
        await foreach (var part in rig.Chat.StreamCompleteAsync("system", "prompt", null, default))
        {
            Assert.Equal("first", part.Text);
            break;
        }
        Assert.Single(rig.Calls);
        var row = Assert.Single(rig.Records);
        Assert.Equal("partial", row.RunId);
        Assert.Equal(7, row.TotalTokens);
    }

    [Fact]
    public async Task CallerCancellationDuringGenerationNeverTriggersAnotherProvider()
    {
        using var rig = new ProviderRig();
        using var cancel = new CancellationTokenSource();
        rig.Respond = (_, _) => { cancel.Cancel(); throw new OperationCanceledException(cancel.Token); };
        var trap = TestCorpus.BuildAutoVersionTrap();
        var service = new AskService(new Evidence(rig.Pipeline), rig.Chat, new FakePolicyRepository(trap.Policy),
            new FakeTraceService(), new FakeUsageTracker(), rig.Pipeline, NullLogger<AskService>.Instance);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.AskAsync("fire", trap.Policy.PolicyNumber, new DateTime(2023, 1, 1), cancel.Token));
        Assert.Single(rig.Calls);
    }

    [Fact]
    public async Task DeterministicModeUsesNoNetwork()
    {
        using var rig = new ProviderRig("Deterministic");
        await rig.Forwarder.StartAsync(default);
        using var scope = rig.Pipeline.BeginRun("offline");
        Assert.Null(await rig.Selector.SelectAsync(Guid.NewGuid(), "fire", (_, _, _, _) => throw new Exception(), default));
        var result = await rig.Chat.CompleteAsync("", "", null, default);
        Assert.Equal("deterministic", result.Provider);
        Assert.Empty(rig.Calls);
        Assert.Equal("offline", Assert.Single(rig.Records).RunId);
    }
}
