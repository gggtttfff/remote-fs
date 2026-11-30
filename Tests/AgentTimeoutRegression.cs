using System.Text.Json.Nodes;
using RemoteFs.Agent;
using RemoteFs.Config;

namespace RemoteFs.RegressionTests;

internal static class AgentTimeoutRegression
{
    public static Task RunAsync()
    {
        CheckForegroundDeadline(60_000, 120_000, 120_000, 245_000);
        CheckForegroundDeadline(90_000, null, 90_000, 215_000);
        CheckForegroundDeadline(60_000, int.MaxValue, 3_600_000, 3_725_000);
        CheckForegroundDeadline(60_000, -1, 1_000, 126_000);

        var profile = new HostProfile { CommandTimeoutMilliseconds = 60_000 };
        var background = AgentConnectionPool.PrepareRequest(profile, "remote_exec", new JsonObject
        {
            ["command"] = "sleep 90",
            ["background"] = true,
            ["timeout"] = 120_000
        });
        Require(background.Timeout == TimeSpan.FromSeconds(60),
            "后台提交回执不能等待整个命令执行期限");
        Console.WriteLine("PASS Agent execution deadline, host defaults, bounds and response allowance");
        return Task.CompletedTask;
    }

    private static void CheckForegroundDeadline(
        int hostMilliseconds, int? requestedMilliseconds, int expectedExecutionMilliseconds, int minimumWaitMilliseconds)
    {
        var profile = new HostProfile { CommandTimeoutMilliseconds = hostMilliseconds };
        var arguments = new JsonObject { ["command"] = "sleep 90" };
        if (requestedMilliseconds is not null)
        {
            arguments["timeout"] = requestedMilliseconds.Value;
        }
        var original = arguments.ToJsonString();
        var prepared = AgentConnectionPool.PrepareRequest(profile, "remote_exec", arguments);
        var forwarded = JsonNode.Parse(prepared.Json)!["arguments"]!;
        Require(forwarded["timeout"]!.GetValue<int>() == expectedExecutionMilliseconds,
            "下发执行期限未遵循本次 timeout、主机默认值及服务端上下界");
        Require(prepared.Timeout >= TimeSpan.FromMilliseconds(minimumWaitMilliseconds),
            "客户端会在服务端执行、清理或回包期限之前断开");
        Require(arguments.ToJsonString() == original, "构造备用请求修改了调用者持有的原始入参");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
