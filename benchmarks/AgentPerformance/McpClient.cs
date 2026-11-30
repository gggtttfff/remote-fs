using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AgentPerformance;

internal sealed class McpClient : IDisposable
{
    private int _identifier;
    public Process Process { get; }
    private readonly Task _errorDrain;

    public McpClient(string executable, string configurationDirectory)
    {
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("serve");
        start.Environment["REMOTE_FS_HOME"] = configurationDirectory;
        Process = Process.Start(start) ?? throw new IOException("Could not start MCP process");
        _errorDrain = Process.StandardError.BaseStream.CopyToAsync(Stream.Null);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await RequestAsync("initialize", new
        {
            protocolVersion = "2025-06-18",
            capabilities = new { },
            clientInfo = new { name = "agent-performance", version = "1.0" }
        }, cancellationToken);
        await Process.StandardInput.WriteLineAsync(
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}".AsMemory(), cancellationToken);
        await Process.StandardInput.FlushAsync(cancellationToken);
    }

    public async Task<Reply> CallAsync(string tool, object arguments, CancellationToken cancellationToken)
    {
        var response = await RequestAsync("tools/call", new { name = tool, arguments }, cancellationToken);
        using var document = JsonDocument.Parse(response);
        var result = document.RootElement.GetProperty("result");
        var text = result.GetProperty("content")[0].GetProperty("text").GetString() ?? string.Empty;
        if (result.GetProperty("isError").GetBoolean())
        {
            throw new IOException($"{tool}: {text}");
        }
        return new Reply(text, Encoding.UTF8.GetByteCount(response) + 1);
    }

    private async Task<string> RequestAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        var identifier = ++_identifier;
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = identifier, method, @params = parameters });
        await Process.StandardInput.WriteLineAsync(request.AsMemory(), cancellationToken);
        await Process.StandardInput.FlushAsync(cancellationToken);
        var response = await Process.StandardOutput.ReadLineAsync(cancellationToken)
            ?? throw new IOException("MCP closed stdout before replying");
        using var document = JsonDocument.Parse(response);
        if (document.RootElement.GetProperty("id").GetInt32() != identifier)
        {
            throw new IOException("MCP response identifier mismatch");
        }
        if (document.RootElement.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
        {
            throw new IOException($"MCP JSON-RPC error: {error}");
        }
        return response;
    }

    public void Dispose()
    {
        try
        {
            Process.StandardInput.Close();
            if (!Process.WaitForExit(3_000))
            {
                Process.Kill(entireProcessTree: true);
                Process.WaitForExit();
            }
            _errorDrain.GetAwaiter().GetResult();
        }
        finally
        {
            Process.Dispose();
        }
    }
}
