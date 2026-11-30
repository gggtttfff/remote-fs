using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace RemoteFs.RegressionTests;

/// <summary>真实 SSH 回归仅连接本机隔离的临时 sshd，不读取用户主机配置。</summary>
internal sealed class SshTestEnvironment : IDisposable
{
    private readonly string _directory;
    private readonly Process _server;
    private readonly Dictionary<string, string?> _previous = new();
    private readonly List<string> _errors = new();

    private SshTestEnvironment(string directory, Process server)
    {
        _directory = directory;
        _server = server;
    }

    public static SshTestEnvironment? Start(string selected)
    {
        if (!OperatingSystem.IsLinux()
            || selected is not ("all" or "connections" or "job-registry" or "job-fixes")
            || Environment.GetEnvironmentVariable("REMOTE_FS_TEST_SSH_PORT") is not null)
        {
            return null;
        }

        var directory = Path.Combine(Path.GetTempPath(), "remote-fs-sshd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        Process? server = null;
        try
        {
            var identity = Path.Combine(directory, "identity");
            var keyGeneration = new ProcessStartInfo("ssh-keygen") { UseShellExecute = false };
            foreach (var argument in new[] { "-q", "-t", "rsa", "-b", "2048", "-m", "PEM", "-N", "", "-f", identity })
            {
                keyGeneration.ArgumentList.Add(argument);
            }

            using (var generation = Process.Start(keyGeneration) ?? throw new Exception("无法生成测试 SSH 密钥"))
            {
                if (!generation.WaitForExit(5000) || generation.ExitCode != 0)
                {
                    if (!generation.HasExited)
                    {
                        generation.Kill(entireProcessTree: true);
                    }

                    throw new Exception("生成测试 SSH 密钥失败");
                }
            }

            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var configurationPath = Path.Combine(directory, "sshd_config");
            File.WriteAllText(configurationPath, string.Join('\n',
                $"Port {port}",
                "ListenAddress 127.0.0.1",
                $"HostKey {identity}",
                $"AuthorizedKeysFile {identity}.pub",
                $"PidFile {Path.Combine(directory, "sshd.pid")}",
                $"AllowUsers {Environment.UserName}",
                $"SetEnv HOME={Environment.GetEnvironmentVariable("HOME")}",
                "PasswordAuthentication no",
                "KbdInteractiveAuthentication no",
                "UsePAM no",
                "StrictModes no",
                "PermitRootLogin no",
                "PrintMotd no",
                "LogLevel ERROR",
                "Subsystem sftp internal-sftp", ""));
            var start = new ProcessStartInfo("/usr/sbin/sshd")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            start.ArgumentList.Add("-D");
            start.ArgumentList.Add("-e");
            start.ArgumentList.Add("-f");
            start.ArgumentList.Add(configurationPath);
            server = Process.Start(start) ?? throw new Exception("无法启动测试 sshd");
            var fixture = new SshTestEnvironment(directory, server);
            server.ErrorDataReceived += (_, arguments) =>
            {
                if (arguments.Data is not null)
                {
                    lock (fixture._errors)
                    {
                        if (fixture._errors.Count < 40)
                        {
                            fixture._errors.Add(arguments.Data);
                        }
                    }
                }
            };
            server.BeginErrorReadLine();
            server.BeginOutputReadLine();
            fixture.SetEnvironment("REMOTE_FS_TEST_SSH_PORT", port.ToString());
            fixture.SetEnvironment("REMOTE_FS_TEST_SSH_KEY", identity);
            fixture.SetEnvironment("REMOTE_FS_TEST_SSH_USER", Environment.UserName);
            fixture.SetEnvironment("REMOTE_FS_HOME", Path.Combine(directory, "config"));
            try
            {
                var watch = Stopwatch.StartNew();
                while (watch.Elapsed < TimeSpan.FromSeconds(3))
                {
                    if (server.HasExited)
                    {
                        server.WaitForExit();
                        throw new Exception("临时 sshd 退出: " + string.Join("; ", fixture._errors));
                    }

                    try
                    {
                        using var client = new TcpClient();
                        client.Connect(IPAddress.Loopback, port);
                        Console.WriteLine($"SETUP 隔离 SSH 回归服务器 127.0.0.1:{port}");
                        return fixture;
                    }
                    catch (SocketException)
                    {
                        Thread.Sleep(25);
                    }
                }

                throw new Exception("临时 sshd 未能启动");
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }
        catch
        {
            if (server is null)
            {
                Directory.Delete(directory, recursive: true);
            }

            throw;
        }
    }

    private void SetEnvironment(string name, string value)
    {
        _previous[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose()
    {
        foreach (var item in _previous)
        {
            Environment.SetEnvironmentVariable(item.Key, item.Value);
        }

        try
        {
            if (!_server.HasExited)
            {
                _server.Kill(entireProcessTree: true);
                _server.WaitForExit(2000);
            }
        }
        finally
        {
            _server.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
