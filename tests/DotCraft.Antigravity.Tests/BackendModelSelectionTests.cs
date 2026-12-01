using System.Text.Json;
using DotCraft.Agents;
using Microsoft.Extensions.AI;
using Xunit;

namespace DotCraft.Antigravity.Tests;

public sealed class BackendModelSelectionTests
{
    [Fact]
    public async Task CatalogRefreshWhileWaitingForToolsKeepsSessionAndPreservesExplicitEffort()
    {
        await using var fixture = new BackendFixture();
        using var scope = BackendFixture.Conversation();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var options = BackendSamplingTests.Options();
        var history = new List<ChatMessage> { new(ChatRole.User, "parallel") };
        var model = fixture.Runtime.Model;
        var first = await SampleAsync(fixture, model, "Medium", history, options, deadline.Token);
        var id = Assert.IsType<string>(first.ResponseId);
        var pid = Assert.Single(fixture.ChatPids);
        AssertSelection(fixture.Capture, model, "medium");

        await RefreshBareCatalogAsync(fixture, deadline.Token);
        AddToolResults(history, first);

        var final = await SampleAsync(fixture, model, "Medium", history, options, deadline.Token);

        Assert.Equal("A-result|B-result", final.Text);
        Assert.Equal(id, final.ResponseId);
        Assert.Equal(model, final.ModelId);
        Assert.Single(fixture.Files("prompt-*.json"));

        history.AddRange(final.Messages);
        history.Add(new(ChatRole.User, "next question"));
        using var nextScope = BackendFixture.Conversation(turn: "next");
        var next = await SampleAsync(fixture, model, "High", history, options, deadline.Token);

        Assert.Equal(id, next.ResponseId);
        var prompt = Assert.Single(fixture.Files($"prompt-{pid}-2.json"));
        AssertSelection(prompt, model, "high");
        Assert.Equal("next question", PromptText(prompt));
    }

    [Fact]
    public async Task ModelAndEffortChangeWhileWaitingForToolsAppliesToNextPromptInSameSession()
    {
        await using var fixture = new BackendFixture();
        using var scope = BackendFixture.Conversation();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var options = BackendSamplingTests.Options();
        var history = new List<ChatMessage> { new(ChatRole.User, "parallel") };
        var first = await SampleAsync(fixture, fixture.Runtime.Model, "High", history, options, deadline.Token);
        var id = Assert.IsType<string>(first.ResponseId);
        var pid = Assert.Single(fixture.ChatPids);
        AddToolResults(history, first);

        const string newModel = "gemini-3.8-flash";
        var final = await SampleAsync(fixture, newModel, "Medium", history, options, deadline.Token);

        Assert.Equal("A-result|B-result", final.Text);
        Assert.Equal(id, final.ResponseId);
        Assert.Equal(fixture.Runtime.Model, final.ModelId);
        Assert.Single(fixture.Files("prompt-*.json"));
        Assert.Empty(fixture.Files("config-while-active-*.json"));

        history.AddRange(final.Messages);
        history.Add(new(ChatRole.User, "next question"));
        using var nextScope = BackendFixture.Conversation(turn: "next");
        var next = await SampleAsync(fixture, newModel, "Medium", history, options, deadline.Token);

        Assert.Equal(id, next.ResponseId);
        Assert.Equal(newModel, next.ModelId);
        Assert.Single(fixture.Files("session-*.json"));
        var prompt = Assert.Single(fixture.Files($"prompt-{pid}-2.json"));
        AssertSelection(prompt, newModel, "medium");
        Assert.Equal("next question", PromptText(prompt));
    }

    [Fact]
    public async Task EffortUsesAdvertisedAcpVariantWhenOnlyDiscoveryListsBaseModel()
    {
        await using var fixture = new BackendFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-acp-model-variants"), "", deadline.Token);
        await RefreshBareCatalogAsync(fixture, deadline.Token);

        var response = await SampleAsync(fixture, fixture.Runtime.Model, "High",
            [new(ChatRole.User, "hello")], null, deadline.Token);

        Assert.Equal(fixture.Runtime.Model, response.ModelId);
        Assert.Equal("gemini-4-neon-high", fixture.Capture.GetProperty("model").GetString());
    }

    private static async Task<ChatResponse> SampleAsync(BackendFixture fixture, string model, string effort,
        IEnumerable<ChatMessage> history, ChatOptions? options, CancellationToken ct)
    {
        var runtime = fixture.Runtime with { Model = model };
        using var pipeline = ProviderPipelineOptionsScope.Push(new(runtime, effort, null, true, "standard", false, null));
        using var client = fixture.Provider.CreateChatClient(runtime);
        return await client.GetResponseAsync(history, options, ct);
    }

    private static async Task RefreshBareCatalogAsync(BackendFixture fixture, CancellationToken ct)
    {
        await File.WriteAllTextAsync(Path.Combine(fixture.Root, "fake-models.txt"), "gemini-4-neon Gemini 4 Neon", ct);
        var catalog = Assert.IsAssignableFrom<IModelCatalogProvider>(fixture.Provider);
        Assert.True((await catalog.FetchModelsAsync(fixture.Runtime, ct)).Success);
    }

    private static void AddToolResults(List<ChatMessage> history, ChatResponse first)
    {
        Assert.Equal(ChatFinishReason.ToolCalls, first.FinishReason);
        var calls = first.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToArray();
        history.AddRange(first.Messages);
        history.Add(new(ChatRole.Tool,
        [
            new FunctionResultContent(calls.Single(c => c.Name == "Echo.One").CallId, "A-result"),
            new FunctionResultContent(calls.Single(c => c.Name == "Echo-Two").CallId, "B-result")
        ]));
    }

    private static void AssertSelection(JsonElement prompt, string model, string effort)
    {
        Assert.Equal(model, prompt.GetProperty("model").GetString());
        Assert.Equal(effort, prompt.GetProperty("effort").GetString());
    }

    private static string? PromptText(JsonElement prompt) =>
        prompt.GetProperty("input").GetProperty("message").GetProperty("content").GetString();
}
