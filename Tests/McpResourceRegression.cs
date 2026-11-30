using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace RemoteFs.RegressionTests;

internal static class McpResourceRegression
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "remote-fs-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "hosts.json"), "[]");
        File.WriteAllText(Path.Combine(directory, "config.json"), "{\"auditLogEnabled\":false}");
        var executable = Environment.ProcessPath ?? throw new Exception("无法取得回归程序路径");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        }

        start.ArgumentList.Add("--mcp-child");
        start.Environment["REMOTE_FS_HOME"] = directory;
        start.Environment["REMOTE_FS_PARENT_WATCH"] = "0";
        using var child = Process.Start(start) ?? throw new Exception("无法启动 MCP 子进程");
        var errors = child.StandardError.ReadToEndAsync();
        try
        {
            child.StandardInput.AutoFlush = true;
            await child.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\",\"capabilities\":{},\"clientInfo\":{\"name\":\"resource-regression\",\"version\":\"1\"}}}");
            var initialized = await ReadResponseAsync(child);
            if (initialized?["id"]?.GetValue<int>() != 1 || initialized["result"]?["protocolVersion"] is null)
            {
                throw new Exception("真实 MCP 初始化未返回有效协议响应");
            }

            await child.StandardInput.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{}}");
            var listed = await ReadResponseAsync(child);
            var tools = listed?["result"]?["tools"] as JsonArray;
            if (listed?["id"]?.GetValue<int>() != 2
                || tools?.Any(tool => tool?["name"]?.GetValue<string>() == "remote_exec") != true)
            {
                throw new Exception("真实 MCP 工具列表缺少命令接口");
            }

            child.StandardInput.Close();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await child.WaitForExitAsync(timeout.Token);
            if (child.ExitCode != 0)
            {
                throw new Exception("MCP EOF 退出失败: " + await errors);
            }

            Console.WriteLine("PASS 真实 MCP 初始化、工具列表和 stdin EOF 资源收尾");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit(2000);
            }

            await errors;
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<JsonObject?> ReadResponseAsync(Process child)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var line = await child.StandardOutput.ReadLineAsync(timeout.Token);
        return JsonNode.Parse(line ?? throw new Exception("MCP 提前关闭 stdout")) as JsonObject;
    }
}
