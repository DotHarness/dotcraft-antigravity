using System.Text;
using DotHarness.Acp.Transport;

namespace DotCraft.Antigravity;

internal sealed class AntigravityAcpTransport(StreamReader output, Stream input) : IAcpTransport
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly byte[] Newline = [(byte)'\n'];

    public async ValueTask<ReadOnlyMemory<byte>?> ReadMessageAsync(CancellationToken ct = default)
    {
        while (await output.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (line.AsSpan().TrimStart() is not ['{', ..])
                continue;
            return Utf8NoBom.GetBytes(line);
        }

        return null;
    }

    public async ValueTask WriteMessageAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default)
    {
        await input.WriteAsync(message, ct).ConfigureAwait(false);
        await input.WriteAsync(Newline, ct).ConfigureAwait(false);
        await input.FlushAsync(ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
