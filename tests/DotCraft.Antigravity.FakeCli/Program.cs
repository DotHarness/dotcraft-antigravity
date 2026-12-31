using System.Text;
using System.Text.Json;

Console.OutputEncoding = new UTF8Encoding(false);
Console.InputEncoding = Encoding.UTF8;

var cwd = Environment.CurrentDirectory;
var runDir = Directory.GetParent(cwd)!.FullName;
var root = Directory.GetParent(runDir)!.FullName;
var home = Environment.GetEnvironmentVariable("HOME")!;
if (args.SequenceEqual(["--version"]))
{
    if (File.Exists(Path.Combine(root, "fake-version-fail")))
        return 1;
    var versionPath = Path.Combine(root, "fake-version.txt");
    Console.WriteLine(File.Exists(versionPath) ? await File.ReadAllTextAsync(versionPath) : "1.5.25");
    return 0;
}

Directory.CreateDirectory(root);

var pid = Environment.ProcessId;
var startTicks = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;
var accountPath = Path.Combine(Path.GetDirectoryName(home)!, "fake-account.json");
await File.WriteAllTextAsync(Path.Combine(root, $"started-{pid}.json"), JsonSerializer.Serialize(new
{
    pid, startTicks, home, args,
    userProfile = Environment.GetEnvironmentVariable("USERPROFILE"),
    forceFile = Environment.GetEnvironmentVariable("AGY_CLI_FORCE_FILE_TOKEN_STORAGE"),
    hasExternalConfig = Environment.GetEnvironmentVariable("ANTIGRAVITY_CONFIG_DIR") is not null
}));

bool IsAuthenticated()
{
    if (!File.Exists(accountPath)) return true;
    using var doc = JsonDocument.Parse(File.ReadAllText(accountPath));
    return !doc.RootElement.TryGetProperty("authenticated", out var prop) || prop.GetBoolean();
}

if (args.FirstOrDefault() == "models")
{
    if (File.Exists(Path.Combine(root, "fake-model-probe-hangs")))
    {
        await File.WriteAllTextAsync(Path.Combine(root, "fake-model-probe-entered"), "1");
        await Task.Delay(Timeout.InfiniteTimeSpan);
    }
    if (File.Exists(Path.Combine(root, "fake-suspended")))
    {
        await Console.Error.WriteLineAsync("403 PERMISSION_DENIED: This service has been disabled in this account for violation of Terms of Service.");
        return 1;
    }
    if (!IsAuthenticated())
    {
        await Console.Error.WriteLineAsync("Error: authentication required. Run `agy` to sign in.");
        return 1;
    }

    var unavailable = Path.Combine(root, "fake-models-unavailable");
    if (File.Exists(unavailable))
    {
        if (File.ReadAllText(unavailable) == "once")
            File.Delete(unavailable);
        await Console.Error.WriteLineAsync("Model listing is temporarily unavailable.");
        return 2;
    }

    var modelsFile = Path.Combine(root, "fake-models.txt");
    if (File.Exists(modelsFile))
    {
        Console.WriteLine(await File.ReadAllTextAsync(modelsFile));
        return 0;
    }

    Console.WriteLine("""
        gemini-4-neon-xhigh          Gemini 4 Neon (XHigh)
        gemini-4-neon-high           Gemini 4 Neon (High)
        gemini-4-neon-medium         Gemini 4 Neon (Medium)
        gemini-4-neon-low            Gemini 4 Neon (Low)
        gemini-3.8-flash-high        Gemini 3.8 Flash (High)
        gemini-3.8-flash-medium      Gemini 3.8 Flash (Medium)
        claude-sonnet-4-6            Claude Sonnet 4.6
        gpt-oss-120b-medium          GPT-OSS 120B (Medium)
        """);
    return 0;
}

if (args.Length >= 2 && args[0] == "acp" && args.Contains("--login"))
{
    await File.WriteAllTextAsync(
        Path.Combine(root, $"login-{pid}.json"),
        JsonSerializer.Serialize(new { browser = Environment.GetEnvironmentVariable("BROWSER") }));
    var callbackMode = File.Exists(Path.Combine(root, "fake-login-callback"));
    if (callbackMode)
    {
        await Console.Error.WriteLineAsync("Visit: https://accounts.google.com/o/oauth2/auth?client=agy&mode=callback");
        await Console.Error.FlushAsync();
        await Task.Delay(150);
        await File.WriteAllTextAsync(accountPath, "{\"authenticated\":true}");
        Console.WriteLine("Sign-in complete.");
        return 0;
    }

    Console.WriteLine("Opening browser to sign in...");
    Console.WriteLine("If the browser did not open, visit: https://accounts.google.com/o/oauth2/auth?client=agy");
    Console.Out.Flush();
    while (true)
    {
        var code = await Console.In.ReadLineAsync();
        if (code is null) return 1;
        if (code.Trim() == "good-code") break;
        Console.WriteLine("Invalid code. Try again.");
        Console.Out.Flush();
    }
    Console.WriteLine("Sign-in complete.");
    await File.WriteAllTextAsync(accountPath, "{\"authenticated\":true}");
    return 0;
}

if (args.SequenceEqual(["usage", "--json"]))
{
    var delayPath = Path.Combine(root, "fake-usage-delay-ms.txt");
    if (File.Exists(delayPath) && int.TryParse((await File.ReadAllTextAsync(delayPath)).Trim(), out var delayMs) && delayMs > 0)
        await Task.Delay(delayMs);
    if (!IsAuthenticated() || File.Exists(Path.Combine(root, "fake-usage-fail"))) return 1;
    Console.WriteLine("""
        {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[
          {"name":"Gemini Models","buckets":[
            {"id":"gemini-5h","window":"5h","remaining_fraction":0.8,"reset_time":"2099-01-01T05:00:00Z"},
            {"id":"gemini-weekly","window":"weekly","remaining_fraction":0.6,"reset_time":"2099-01-08T00:00:00Z"}]},
          {"name":"Claude and GPT models","buckets":[
            {"id":"3p-5h","window":"5h","remaining_fraction":0.4,"reset_time":"2099-01-01T06:00:00Z"}]}
        ]}}}
        """);
    return 0;
}

return args.FirstOrDefault() == "acp"
    ? await new FakeAcp(args, root, cwd, IsAuthenticated,
        () => File.WriteAllTextAsync(accountPath, "{\"authenticated\":false}")).RunAsync()
    : 2;
