namespace RemoteFs.RegressionTests;

internal sealed class TestConfiguration : IDisposable
{
    private readonly string? _previousHome = Environment.GetEnvironmentVariable("REMOTE_FS_HOME");
    private readonly string? _previousUserHome = Environment.GetEnvironmentVariable("HOME");
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "remote-fs-config-" + Guid.NewGuid().ToString("N"));

    public TestConfiguration()
    {
        Directory.CreateDirectory(_directory);
        if (OperatingSystem.IsLinux())
        {
            var userHome = Path.Combine(_directory, "home");
            Directory.CreateDirectory(userHome);
            Environment.SetEnvironmentVariable("HOME", userHome);
        }
        File.WriteAllText(Path.Combine(_directory, "hosts.json"), "[]");
        File.WriteAllText(Path.Combine(_directory, "config.json"), "{}");
        Environment.SetEnvironmentVariable("REMOTE_FS_HOME", _directory);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("REMOTE_FS_HOME", _previousHome);
        if (OperatingSystem.IsLinux())
        {
            Environment.SetEnvironmentVariable("HOME", _previousUserHome);
        }
        Directory.Delete(_directory, recursive: true);
    }
}
