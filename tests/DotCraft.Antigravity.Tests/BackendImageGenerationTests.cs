using System.Text;
using DotCraft.Agents;
using Xunit;

namespace DotCraft.Antigravity.Tests;

public sealed class BackendImageGenerationTests
{
    private static readonly byte[] Reference = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];
    private static readonly string ReferenceUrl = "data:image/png;base64," + Convert.ToBase64String(Reference);

    [Fact]
    public async Task GeneratesWithReferencesWrittenIntoThePrivateRun()
    {
        await using var fixture = new BackendFixture();

        var result = await GenerateAsync(fixture, "a red boat", ReferenceUrl, ReferenceUrl);

        Assert.StartsWith("fake-image:", Encoding.UTF8.GetString(result.Image), StringComparison.Ordinal);
        var capture = Assert.Single(fixture.Files("image-*.json"));
        Assert.Contains("tools: [generate_image]", capture.GetProperty("agentMarkdown").GetString(), StringComparison.Ordinal);
        var references = capture.GetProperty("references").EnumerateArray().ToArray();
        Assert.Equal(2, references.Length);
        Assert.All(references, reference =>
        {
            Assert.True(reference.GetProperty("insideRun").GetBoolean());
            Assert.Equal(Reference, Convert.FromBase64String(reference.GetProperty("data").GetString()!));
        });
        Assert.Empty(Directory.GetDirectories(fixture.Root, "run-*"));
    }

    [Fact]
    public async Task AllowsAGenerateImagePermissionRequestLimitedToTheReferences()
    {
        await using var fixture = new BackendFixture();

        var result = await GenerateAsync(fixture, "ask-permission", ReferenceUrl);

        Assert.StartsWith("fake-image:", Encoding.UTF8.GetString(result.Image), StringComparison.Ordinal);
        Assert.Equal("allow", Assert.Single(fixture.Files("image-permission-*.json")).GetProperty("selected").GetString());
    }

    [Theory]
    [InlineData("ask-permission outside-path", "not one of the reference images")]
    [InlineData("ask-permission other-tool", "read_file")]
    public async Task RejectsAPermissionRequestOutsideTheRequest(string scenario, string reason)
    {
        await using var fixture = new BackendFixture();

        var error = await Assert.ThrowsAsync<ProviderImageException>(() => GenerateAsync(fixture, scenario, ReferenceUrl));

        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        Assert.Empty(fixture.Files("image-permission-*.json").Where(file => file.GetProperty("selected").GetString() == "allow"));
    }

    [Fact]
    public async Task TurnWithoutAnImageFailsWithTheAgentReply()
    {
        await using var fixture = new BackendFixture();

        var error = await Assert.ThrowsAsync<ProviderImageException>(() => GenerateAsync(fixture, "no-image"));

        Assert.Contains("I cannot draw that.", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("outside-path", "not one of the reference images")]
    [InlineData("other-tool", "read_file")]
    public async Task ToolUseOutsideTheRequestFailsWithoutAnImage(string scenario, string reason)
    {
        await using var fixture = new BackendFixture();

        var error = await Assert.ThrowsAsync<ProviderImageException>(() => GenerateAsync(fixture, scenario, ReferenceUrl));

        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetDirectories(fixture.Root, "run-*"));
    }

    [Fact]
    public async Task QuotaFailureBlocksTheNextRequestWithoutStartingTheCli()
    {
        await using var fixture = new BackendFixture();
        await Assert.ThrowsAsync<ProviderImageException>(() => GenerateAsync(fixture, "quota-error"));
        var started = fixture.Files("started-*.json").Length;

        await Assert.ThrowsAsync<ProviderImageException>(() => GenerateAsync(fixture, "a red boat"));

        Assert.Equal(started, fixture.Files("started-*.json").Length);
    }

    private static IProviderImageGeneration Images(BackendFixture fixture) =>
        Assert.IsAssignableFrom<IProviderImageGeneration>(fixture.Provider.GetService(typeof(IProviderImageGeneration)));

    private static Task<ProviderImageResult> GenerateAsync(BackendFixture fixture, string prompt, params string[] references) =>
        Images(fixture).GenerateImageAsync(
            fixture.Runtime,
            new ProviderImageRequest("", prompt, false, references, null),
            CancellationToken.None);
}
