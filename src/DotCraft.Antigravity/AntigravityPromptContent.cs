using System.Security.Cryptography;
using System.Text;
using DotHarness.Acp.V1;
using Microsoft.Extensions.AI;
using TextContent = Microsoft.Extensions.AI.TextContent;

namespace DotCraft.Antigravity;

internal sealed class UnsupportedAttachmentException(string reason)
    : InvalidOperationException($"Antigravity.UnsupportedAttachment: {reason}");

internal static class AntigravityPromptContent
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static ContentBlock[] Encode(IReadOnlyList<AIContent> parts, PromptCapabilities? capabilities)
    {
        var blocks = new ContentBlock[parts.Count];
        for (var i = 0; i < parts.Count; i++)
        {
            blocks[i] = parts[i] switch
            {
                TextContent text => ContentBlock.FromText(text.Text),
                DataContent data => EncodeData(data, capabilities),
                UriContent uri when IsTextReference(uri) => ContentBlock.FromText(uri.Uri.OriginalString),
                UriContent => throw new UnsupportedAttachmentException("An attachment link requires supported inline content."),
                _ => throw new UnsupportedAttachmentException("This attachment content type is not supported.")
            };
        }
        return blocks;
    }

    private static ContentBlock EncodeData(DataContent data, PromptCapabilities? capabilities)
    {
        var mediaType = AntigravityContent.CleanMediaType(data.MediaType).ToLowerInvariant();
        return mediaType switch
        {
            "image/png" or "image/jpeg" or "image/jpg" or "image/webp" or "image/gif" or "image/bmp" =>
                capabilities?.Image.GetValueOrDefault() == true
                    ? ContentBlock.FromImage(Convert.ToBase64String(data.Data.Span),
                        mediaType == "image/jpg" ? "image/jpeg" : mediaType)
                    : throw new UnsupportedAttachmentException("The CLI does not support image prompts."),
            "audio/mpeg" or "audio/mp3" or "audio/wav" or "audio/x-wav" or "audio/ogg" or
                "audio/flac" or "audio/mp4" or "audio/aac" =>
                capabilities?.Audio.GetValueOrDefault() == true
                    ? ContentBlock.FromAudio(Convert.ToBase64String(data.Data.Span), mediaType)
                    : throw new UnsupportedAttachmentException("The CLI does not support audio prompts."),
            _ when IsTextMediaType(mediaType) =>
                capabilities?.EmbeddedContext.GetValueOrDefault() == true
                    ? EncodeTextResource(data, mediaType)
                    : throw new UnsupportedAttachmentException("The CLI does not support embedded context."),
            _ => throw new UnsupportedAttachmentException("This attachment format is not supported.")
        };
    }

    private static ContentBlock EncodeTextResource(DataContent data, string mediaType)
    {
        string contents;
        try
        {
            contents = StrictUtf8.GetString(data.Data.Span);
        }
        catch (DecoderFallbackException)
        {
            throw new UnsupportedAttachmentException("Embedded text attachments must contain UTF-8 text.");
        }

        if (contents.Contains('\0'))
            throw new UnsupportedAttachmentException("Embedded text attachments must not contain binary data.");

        var id = Convert.ToHexStringLower(SHA256.HashData(data.Data.Span));
        return ContentBlock.FromTextResource($"urn:dotcraft:attachment:{id}", contents, mediaType);
    }

    private static bool IsTextReference(UriContent content) =>
        content.Uri.IsAbsoluteUri && content.Uri.Scheme is ("https" or "http")
        && IsTextMediaType(AntigravityContent.CleanMediaType(content.MediaType).ToLowerInvariant());

    private static bool IsTextMediaType(string mediaType) =>
        mediaType.StartsWith("text/", StringComparison.Ordinal) || mediaType is "application/json" or "application/xml";
}
