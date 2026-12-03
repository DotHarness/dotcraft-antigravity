using ModelContextProtocol.Protocol;

internal sealed partial class FakeAcp
{
    private string? _permissionScenario;
    private int _permissionFeedbacks;

    private async Task RunDeniedToolAsync(Prompt prompt, string scenario, string? feedback, string fixtureRoot)
    {
        if (scenario.StartsWith("native-tool-permission-", StringComparison.Ordinal))
        {
            await ReportPermissionSequenceAsync(prompt, scenario);
            Text("permission fixture completed");
            Finish(prompt, "end_turn", Usage(40, 5, 0));
            return;
        }

        var foreign = scenario.Contains("foreign-mcp", StringComparison.Ordinal);
        var wrapped = scenario.Contains("foreign-mcp-wrapped", StringComparison.Ordinal);
        var name = wrapped ? "call_mcp_tool" : foreign ? "mcp_other_probe"
            : scenario.Contains("native-tool-completed", StringComparison.Ordinal) ? "run_command" : "read_file";

        if (feedback is not null)
        {
            _permissionFeedbacks++;
            if (scenario.Contains("stop-feedback", StringComparison.Ordinal))
            {
                _permissionScenario = null;
                Text("feedback received");
                await Task.Delay(Timeout.InfiniteTimeSpan, prompt.Stop.Token);
                return;
            }

            if (_permissionFeedbacks >= 2 || !scenario.Contains("recover-repeated", StringComparison.Ordinal))
            {
                var result = await ToolAsync(0, feedback, prompt.Stop.Token);
                var content = result.Content.OfType<TextContentBlock>().First().Text;
                _permissionScenario = null;
                Text($"recovered:{content}");
                Finish(prompt, "end_turn", Usage(30, 10, 20));
                return;
            }
        }

        var toolCallId = $"undeclared-{prompt.Number}";
        object rawInput = name == "read_file"
            ? new { Path = Path.Combine(fixtureRoot, "unauthorized.txt") }
            : foreign
                ? new { ServerName = "other", ToolName = _tools[0].Name }
                : new { CommandLine = "fixture-command" };
        var kind = name == "read_file" ? "read" : foreign ? "other" : "execute";
        var title = $"Run {name}";

        if (scenario.Contains("-completed", StringComparison.Ordinal)
            && !scenario.Contains("denied-completed", StringComparison.Ordinal))
        {
            Update(new { sessionUpdate = "tool_call", toolCallId, title, name, status = "completed", kind, rawInput });
        }
        else
        {
            if (feedback is null && scenario.Contains("recover-parallel", StringComparison.Ordinal))
            {
                var commandId = $"undeclared-cmd-{prompt.Number}";
                Update(new { sessionUpdate = "tool_call", toolCallId = commandId, title = "Run run_command", name = "run_command",
                    status = "in_progress", kind = "execute", rawInput = new { CommandLine = "fixture-command" } });
                Update(new { sessionUpdate = "tool_call_update", toolCallId = commandId, name = "run_command", status = "failed" });
            }

            Update(new { sessionUpdate = "tool_call", toolCallId, title, name, status = "pending", kind, rawInput });
            if (await RequestToolPermissionAsync(prompt, toolCallId, title, name, kind, rawInput) != "deny")
                throw new InvalidOperationException("An unauthorized fixture tool was not rejected.");

            if (scenario.Contains("denied-completed", StringComparison.Ordinal))
            {
                Update(new { sessionUpdate = "tool_call_update", toolCallId, status = "completed" });
            }
            else
            {
                Update(new { sessionUpdate = "tool_call_update", toolCallId, name, status = "failed" });
                if (scenario.Contains("continues", StringComparison.Ordinal))
                {
                    _permissionScenario = null;
                    Text("continued after denial");
                }

                Finish(prompt, "end_turn", Usage(40, 5, 0));
                return;
            }
        }

        Text("finished after unauthorized completion");
        Finish(prompt, "end_turn", Usage(40, 5, 0));
    }

    private async Task ReportPermissionSequenceAsync(Prompt prompt, string scenario)
    {
        const string toolCallId = "fixture-acp-call";
        const string name = "call_mcp_tool";
        const string kind = "other";
        const string title = "Run call_mcp_tool";
        if (scenario.EndsWith("-incomplete", StringComparison.Ordinal))
        {
            Update(new { sessionUpdate = "tool_call_update", toolCallId, name, status = "completed" });
            return;
        }

        var rawInput = new { ServerName = "dotcraft", ToolName = _tools[0].Name };
        if (scenario.EndsWith("-reuse-allowed", StringComparison.Ordinal))
        {
            Update(new { sessionUpdate = "tool_call", toolCallId, title, name, kind, status = "completed", rawInput });
            return;
        }
        if (scenario.EndsWith("-reuse-denied", StringComparison.Ordinal))
        {
            var foreign = rawInput with { ServerName = "other" };
            Update(new { sessionUpdate = "tool_call", toolCallId, title, name, kind, status = "pending", rawInput = foreign });
            if (await RequestToolPermissionAsync(prompt, toolCallId, title, name, kind, foreign, idOnly: true) != "deny")
                throw new InvalidOperationException("A foreign tool was not rejected.");
            Update(new { sessionUpdate = "tool_call_update", toolCallId, status = "failed" });
            return;
        }

        Update(new { sessionUpdate = "tool_call", toolCallId, title, name, kind, status = "pending", rawInput });
        Update(new { sessionUpdate = "tool_call", toolCallId = "unrelated-acp-call", title = "Run read_file",
            name = "read_file", kind = "read", status = "pending" });
        if (await RequestToolPermissionAsync(prompt, toolCallId, title, name, kind, rawInput, idOnly: true) != "once")
            throw new InvalidOperationException("The ID-only permission request lost the tool details.");

        object completion = scenario.EndsWith("-changed", StringComparison.Ordinal)
            ? new { sessionUpdate = "tool_call_update", toolCallId, status = "completed",
                args = rawInput with { ServerName = "other" } }
            : scenario.EndsWith("-null", StringComparison.Ordinal)
                ? new { sessionUpdate = "tool_call_update", toolCallId, status = "completed",
                    name = (string?)null, rawInput = (object?)null }
                : new { sessionUpdate = "tool_call_update", toolCallId, status = "completed" };
        Update(completion);
    }

    private async Task<string?> RequestToolPermissionAsync(
        Prompt prompt, string toolCallId, string title, string name, string kind, object rawInput, bool idOnly = false)
    {
        var permissionId = $"permission-{toolCallId}";
        var permission = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _permissions[permissionId] = permission;
        Emit(new { jsonrpc = "2.0", id = permissionId, method = "session/request_permission",
            @params = new
            {
                sessionId = _conversation,
                toolCall = idOnly ? (object)new { toolCallId } : new { toolCallId, title, name, status = "pending", kind, rawInput },
                options = new[]
                {
                    new { optionId = "once", name = "Allow once", kind = "allow_once" },
                    new { optionId = "deny", name = "Reject once", kind = "reject_once" }
                }
            } });
        try
        {
            return await permission.Task.WaitAsync(prompt.Stop.Token);
        }
        finally { _permissions.TryRemove(permissionId, out _); }
    }
}
