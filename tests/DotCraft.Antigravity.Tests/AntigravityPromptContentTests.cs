using System.Text;
using DotHarness.Acp.V1;
using Microsoft.Extensions.AI;
using Xunit;

namespace DotCraft.Antigravity.Tests;

public sealed class AntigravityPromptContentTests
{
    [Fact]
    public void RejectsImageWithoutAdvertisedSupport()
    {
        var error = Assert.Throws<UnsupportedAttachmentException>(() =>
            AntigravityPromptContent.Encode([new DataContent(new byte[] { 1 }, "image/png")], new PromptCapabilities()));
        Assert.StartsWith("Antigravity.UnsupportedAttachment:", error.Message);
    }

    [Fact]
    public void EncodesAudioOnlyWithAudioCapability()
    {
        DataContent part = new(new byte[] { 1, 2 }, "audio/wav");
        Assert.Throws<UnsupportedAttachmentException>(() =>
            AntigravityPromptContent.Encode([part], new PromptCapabilities { Image = true, EmbeddedContext = true }));

        var block = Assert.Single(AntigravityPromptContent.Encode([part], new PromptCapabilities { Audio = true }));
        var audio = Assert.IsType<ContentBlock.Audio>(block).Value;
        Assert.Equal("audio/wav", audio.MimeType);
        Assert.Equal(new byte[] { 1, 2 }, Convert.FromBase64String(audio.Data));
    }

    [Fact]
    public void EncodesUtf8TextAsEmbeddedResourceOnlyWhenAdvertised()
    {
        DataContent part = new(Encoding.UTF8.GetBytes("section π"), "text/markdown");
        Assert.Throws<UnsupportedAttachmentException>(() =>
            AntigravityPromptContent.Encode([part], new PromptCapabilities { Image = true }));

        var block = Assert.Single(AntigravityPromptContent.Encode([part], new PromptCapabilities { EmbeddedContext = true }));
        var resource = Assert.IsType<EmbeddedResourceResource.TextResourceContents>(
            Assert.IsType<ContentBlock.Resource>(block).Value.Resource).Value;
        Assert.StartsWith("urn:dotcraft:attachment:", resource.Uri);
        Assert.Equal("section π", resource.Text);
        Assert.Equal("text/markdown", resource.MimeType.GetValueOrDefault());
    }

    [Theory]
    [InlineData("video/mp4", new byte[] { 1, 2 })]
    [InlineData("text/plain", new byte[] { 0xff, 0xfe })]
    [InlineData("text/plain", new byte[] { 0, 1 })]
    public void RejectsUnsupportedAndBinaryAttachmentsEvenWithAllCapabilities(string mediaType, byte[] data)
    {
        Assert.Throws<UnsupportedAttachmentException>(() =>
            AntigravityPromptContent.Encode([new DataContent(data, mediaType)],
                new PromptCapabilities { Image = true, Audio = true, EmbeddedContext = true }));
    }

    [Fact]
    public void KeepsRemoteTextReferenceAsText()
    {
        var uri = "https://example.com/notes.md";
        var block = Assert.Single(AntigravityPromptContent.Encode([new UriContent(uri, "text/markdown")], null));
        Assert.Equal(uri, Assert.IsType<ContentBlock.Text>(block).Value.Text);
    }

    [Theory]
    [InlineData("file:///fixture/notes.txt", "text/plain")]
    [InlineData("notes.txt", "text/plain")]
    [InlineData("https://example.com/image.png", "image/png")]
    public void RejectsFileAndMediaLinksWithoutInlineContent(string uri, string mediaType)
    {
        Assert.Throws<UnsupportedAttachmentException>(() =>
            AntigravityPromptContent.Encode([new UriContent(new Uri(uri, UriKind.RelativeOrAbsolute), mediaType)],
                new PromptCapabilities { Image = true, EmbeddedContext = true }));
    }
}
