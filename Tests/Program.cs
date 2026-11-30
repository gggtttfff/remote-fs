namespace RemoteFs.RegressionTests;

internal static class Program
{
    [STAThread]
    private static int Main(string[] arguments)
    {
        if (arguments is ["--mcp-child"])
        {
            return RemoteFs.Program.Main(["serve"]).GetAwaiter().GetResult();
        }

        try
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            RemoteFs.Common.TextEncodingResolver.EnsureProviderRegistered();
            var selected = arguments.Length == 0 ? "all" : arguments[0];
            using var configuration = new TestConfiguration();
            using var sshEnvironment = SshTestEnvironment.Start(selected);
            var cases = new (string Name, Func<Task> Run)[]
            {
                ("agent-execution", AgentExecutionRegression.RunAsync),
                ("job-registry", JobRegistryRegression.RunAsync),
                ("connections", ConnectionPoolRegression.RunAsync),
                ("gui", GuiResourceRegression.RunAsync),
                ("listener", AgentListenerRegression.RunAsync),
                ("mcp", McpResourceRegression.RunAsync),
                ("agent-timeout", AgentTimeoutRegression.RunAsync),
                ("job-fixes", JobLifecycleFixRegression.RunAsync),
                ("log-fixes", GuiResourceRegression.RunReviewedFixesAsync)
            };
            if (selected != "all" && !cases.Any(item => item.Name == selected))
            {
                throw new ArgumentException($"未知回归分组: {selected}");
            }

            foreach (var item in cases)
            {
                if (selected == "all" || selected == item.Name)
                {
                    item.Run().GetAwaiter().GetResult();
                }
            }

            Console.WriteLine("PASS 所选资源生命周期回归");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }
}
