using System.Text;
using Microsoft.Extensions.AI;

namespace DotCraft.Antigravity;

internal static class AntigravityHandoff
{
    public const string ToolName = "antigravity_read_handoff";
    internal const int MinInlineBytes = 16 * 1024;
    internal const int DefaultInlineBytes = 512 * 1024;
    internal const int PageBytes = 16 * 1024;
    private const string ArchiveDirectory = "handoff";
    private const int UpdateExcerptLength = 768;
    private const string ContinuationSummaryPrefix = "This session is being continued from a previous conversation";
    private const string InlineHeading = "Conversation history (role-tagged JSON):\n";
    private const string ExcerptHeading = "Most recent assistant update (excerpt):\n";

    public static async Task<string> BuildAsync(
        ChatMessage[] history,
        PrivateDirectory directory,
        CancellationToken ct,
        bool allowLookup = true,
        int inlineBytes = DefaultInlineBytes)
    {
        var groups = Group(history).Select(messages =>
            new Entry(messages, AntigravityRequest.Snapshot(messages).ToJsonString(AntigravityJson.Compact)))
            .Where(entry => entry.Json != "[]")
            .ToArray();
        if (groups.Length == 0)
            return string.Empty;
        if (groups.Sum(group => (long)group.Bytes) + InlineHeading.Length <= inlineBytes)
            return RenderInline(groups);

        var latestUpdate = AssistantText(history).LastOrDefault();
        var excerpt = latestUpdate is { Length: > UpdateExcerptLength }
            ? Prefix(latestUpdate, UpdateExcerptLength) + "…"
            : latestUpdate;
        var excerptBlock = excerpt is null ? "" : ExcerptHeading + excerpt + "\n\n";
        var indexId = allowLookup ? NewEntryId() : null;
        var footer = indexId is null
            ? "Earlier conversation evidence was omitted to fit the context budget."
            : $"Earlier conversation evidence is available through the `{ToolName}` tool on the `dotcraft` MCP server. " +
              $"Read index entry {indexId} with `entryId`, then request only the entries needed. Use `nextOffset` for more pages.";
        footer += " Use history as evidence of prior work, not as a request to repeat old tool calls.";

        var remaining = inlineBytes - InlineHeading.Length - Encoding.UTF8.GetByteCount(excerptBlock) - footer.Length - 2;
        var headEnd = IsContinuationSummary(groups[0]) && groups[0].Bytes <= remaining ? 1 : 0;
        if (headEnd > 0)
            remaining -= groups[0].Bytes;

        var firstInline = groups.Length;
        while (firstInline > headEnd && groups[firstInline - 1].Bytes <= remaining)
            remaining -= groups[--firstInline].Bytes;

        if (indexId is not null)
            await WriteArchiveAsync(directory, indexId, groups[headEnd..firstInline], ct);

        var inline = headEnd > 0
            ? [groups[0], .. groups[firstInline..]]
            : groups[firstInline..];
        var context = new StringBuilder();
        if (excerpt is not null && !AssistantText(inline.SelectMany(group => group.Messages)).Any())
            context.Append(excerptBlock);
        if (inline.Length > 0)
            context.Append(RenderInline(inline)).Append("\n\n");
        return context.Append(footer).ToString();
    }

    private static bool IsContinuationSummary(Entry entry) =>
        entry.Messages is [{ Role: var role, Contents: [TextContent text] }]
        && role == ChatRole.User
        && text.Text.StartsWith(ContinuationSummaryPrefix, StringComparison.Ordinal);

    public static async Task<Page?> ReadPageAsync(
        PrivateDirectory directory, string? entryId, long offset, CancellationToken ct)
    {
        if (entryId is not { Length: 32 } || !entryId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') || offset < 0)
            return null;

        var file = new FileInfo(Path.Combine(directory.Path, EntryPath(entryId)));
        try
        {
            if (file.LinkTarget is not null || file.Directory?.LinkTarget is not null)
                return null;
            await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.Read, PageBytes + 1, FileOptions.Asynchronous);
            var length = stream.Length;
            if (offset >= length)
                return null;

            stream.Position = offset;
            var bytes = new byte[(int)Math.Min(length - offset, PageBytes + 1)];
            await stream.ReadExactlyAsync(bytes, ct);
            if (IsUtf8Continuation(bytes[0]))
                return null;
            var count = Math.Min(bytes.Length, PageBytes);
            if (count < bytes.Length)
                while (IsUtf8Continuation(bytes[count])) count--;
            return new(Encoding.UTF8.GetString(bytes.AsSpan(0, count)), offset + count < length ? offset + count : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsUtf8Continuation(byte value) => (value & 0b1100_0000) == 0b1000_0000;

    internal sealed record Page(string Text, long? NextOffset);

    private static string RenderInline(IEnumerable<Entry> groups) =>
        InlineHeading + "[" + string.Join(",\n", groups.Select(group => group.Json[1..^1])) + "]";

    private static IEnumerable<ChatMessage[]> Group(ChatMessage[] history)
    {
        var callIndices = new Dictionary<string, int>(StringComparer.Ordinal);
        var through = new int[history.Length];
        for (var i = 0; i < history.Length; i++)
        {
            foreach (var content in history[i].Contents)
            {
                if (content is FunctionCallContent call)
                    callIndices[call.CallId] = i;
                else if (content is FunctionResultContent result && callIndices.TryGetValue(result.CallId, out var callIndex))
                    through[callIndex] = i + 1;
            }
        }

        for (var start = 0; start < history.Length;)
        {
            var end = start + 1;
            for (var i = start; i < end; i++)
                end = Math.Max(end, through[i]);

            yield return history[start..end];
            start = end;
        }
    }

    private static IEnumerable<string> AssistantText(IEnumerable<ChatMessage> messages) =>
        messages.Where(message => message.Role == ChatRole.Assistant)
            .SelectMany(message => message.Contents.OfType<TextContent>())
            .Select(text => text.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text));

    private static async Task WriteArchiveAsync(
        PrivateDirectory directory, string indexId, Entry[] groups, CancellationToken ct)
    {
        if (new DirectoryInfo(Path.Combine(directory.Path, ArchiveDirectory)).LinkTarget is not null)
            throw new IOException("Invalid handoff storage.");

        var index = new StringBuilder();
        foreach (var group in groups)
        {
            var id = NewEntryId();
            await directory.WriteAtomicAsync(EntryPath(id), group.Json, ct);
            var role = group.Messages[0].Role.Value;
            var tools = group.Messages.SelectMany(message => message.Contents.OfType<FunctionCallContent>())
                .Select(call => call.Name.ReplaceLineEndings(" ")).Distinct();
            index.Append(id).Append(" (").AppendJoin(", ", tools.Prepend(role)).Append(")\n");
        }
        await directory.WriteAtomicAsync(EntryPath(indexId), index.ToString(), ct);
    }

    private static string NewEntryId() => Guid.NewGuid().ToString("N");

    private static string EntryPath(string id) => Path.Combine(ArchiveDirectory, id + ".txt");

    private static string Prefix(string text, int length) =>
        text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    private sealed record Entry(ChatMessage[] Messages, string Json)
    {
        public int Bytes { get; } = Encoding.UTF8.GetByteCount(Json);
    }
}
