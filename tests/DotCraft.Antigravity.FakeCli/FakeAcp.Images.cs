using System.Text;

internal sealed partial class FakeAcp
{
    private bool IsImageAgent => args.Contains("dotcraft-imagegen");

    private async Task RunImageAsync(Prompt prompt, string text)
    {
        var references = text.Split('\n').Where(line => line.StartsWith("- ", StringComparison.Ordinal))
            .Select(line => line[2..].Trim()).ToArray();
        var agentPath = Path.Combine(cwd, ".agents", "agents", "dotcraft-imagegen", "agent.md");
        Save($"image-{_pid}.json", new
        {
            prompt = text,
            agentMarkdown = File.Exists(agentPath) ? File.ReadAllText(agentPath) : null,
            references = references.Select(path => new
            {
                insideRun = path.StartsWith(cwd, StringComparison.OrdinalIgnoreCase),
                data = File.Exists(path) ? Convert.ToBase64String(File.ReadAllBytes(path)) : null
            })
        });

        if (text.Contains("no-image", StringComparison.Ordinal))
        {
            Text("I cannot draw that.");
            Finish(prompt, "end_turn");
            return;
        }

        var name = text.Contains("other-tool", StringComparison.Ordinal) ? "read_file" : "generate_image";
        var paths = text.Contains("outside-path", StringComparison.Ordinal) ? [Path.Combine(root, "secret.png")] : references;
        object input = paths.Length == 0
            ? new { Prompt = text, ImageName = "fake" }
            : new { Prompt = text, ImageName = "fake", ImagePaths = paths };
        if (text.Contains("ask-permission", StringComparison.Ordinal) && !await AskImagePermissionAsync(prompt, name, input))
        {
            Text("The tool was not allowed.");
            Finish(prompt, "end_turn");
            return;
        }
        Update(new { sessionUpdate = "tool_call", toolCallId = "image-1", name, args = input, status = "in_progress",
            kind = "other", title = $"Run {name}", rawInput = input });

        var brain = Path.Combine(GeminiDir, "brain", _conversation);
        Directory.CreateDirectory(brain);
        await File.WriteAllBytesAsync(Path.Combine(brain, "fake_1.jpg"), Encoding.UTF8.GetBytes("fake-image:" + _conversation));
        Update(new { sessionUpdate = "tool_call_update", toolCallId = "image-1", name, args = input, status = "completed",
            kind = "other", title = $"Run {name}", rawInput = input });
        Text("Here is the image.");
        Finish(prompt, "end_turn");
    }

    private async Task<bool> AskImagePermissionAsync(Prompt prompt, string name, object input)
    {
        const string permissionId = "image-permission";
        var decision = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _permissions[permissionId] = decision;
        Emit(new { jsonrpc = "2.0", id = permissionId, method = "session/request_permission",
            @params = new
            {
                sessionId = _conversation,
                toolCall = new { toolCallId = "image-1", title = $"Run {name}", kind = "other", status = "pending", rawInput = input },
                options = new[]
                {
                    new { optionId = "allow", name = "Allow once", kind = "allow_once" },
                    new { optionId = "reject", name = "Reject", kind = "reject_once" }
                }
            } });
        var selected = await decision.Task.WaitAsync(prompt.Stop.Token);
        Save($"image-permission-{_pid}.json", new { selected });
        return selected == "allow";
    }
}
