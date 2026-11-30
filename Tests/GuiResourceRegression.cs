using System.Text;
using System.Text.Json;
using RemoteFs.Logging;
#if WINDOWS_GUI
using System.Diagnostics;
using System.Windows.Forms;
using RemoteFs.Config;
using RemoteFs.Gui;
#endif

namespace RemoteFs.RegressionTests;

internal static class GuiResourceRegression
{
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "remote-fs-gui-regression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            CheckBatchAndHalfLines(Path.Combine(directory, "batches.log"));
            CheckLongUnterminatedLine(Path.Combine(directory, "long.log"));
#if WINDOWS_GUI
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    CheckInitialLoad(Path.Combine(directory, "initial.log"));
                    CheckControls(Path.Combine(directory, "controls.log"));
                    completion.SetResult();
                }
                catch (Exception exception)
                {
                    completion.SetException(exception);
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            await completion.Task;
#else
            await Task.CompletedTask;
#endif
            Console.WriteLine("PASS GUI log reading budgets and resource ownership");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    public static async Task RunReviewedFixesAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "remote-fs-log-fixes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var content = new string('x', 1100 * 1024) + "\"\\\n中文🙂";
            var expectedPath = "/tmp/中文\"quoted\\folder🙂.txt";
            var expectedCommand = "printf \"中文🙂\"\\n";
            var relaxedJson = new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            foreach (var contentFirst in new[] { true, false })
            {
                var arguments = contentFirst
                    ? new { content, path = expectedPath, host = "argument-host", command = expectedCommand }
                    : (object)new { path = expectedPath, host = "argument-host", command = expectedCommand, content };
                var argumentJson = JsonSerializer.Serialize(arguments, relaxedJson);
                var original = new LogEntry { Event = "tool_call", Tool = "remote_write", Arguments = argumentJson };
                var path = Path.Combine(directory, contentFirst ? "before.log" : "after.log");
                var diskText = original.ToJsonLine() + "\n" + new LogEntry { Message = "next" }.ToJsonLine() + "\n";
                File.WriteAllText(path, diskText, new UTF8Encoding(false));
                var reader = new LogFileReader(path);
                Require(reader.ReadNew().Count == 0, "大入参跨批次时越过 1 MiB 读取预算");
                var entries = new List<LogEntry>();
                for (var index = 0; index < 4; index++)
                {
                    entries.AddRange(reader.ReadNew());
                }

                Require(entries.Count == 2 && entries[1].Message == "next", "大入参破坏了批次状态或后续日志");
                var bounded = entries[0];
                Require(bounded.Arguments is { Length: < 20_000 }, "入参预览没有保持有界");
                using (JsonDocument.Parse(bounded.Arguments!)) { }
                using (var metadata = JsonDocument.Parse(bounded.ArgumentsMetadata!))
                {
                    Require(metadata.RootElement.GetProperty("path").GetString() == expectedPath
                        && metadata.RootElement.GetProperty("host").GetString() == "argument-host"
                        && metadata.RootElement.GetProperty("command").GetString() == expectedCommand,
                        "读取器未保留正文前后元数据或解码转义失败");
                }
                Require(bounded.Arguments!.Contains("已截断", StringComparison.Ordinal), "入参详情缺少截断说明");
                Require(File.ReadAllText(path) == diskText, "读取器改变了磁盘原文");
#if WINDOWS_GUI
                CheckArgumentRow(LogDisplayRow.Create(bounded), expectedPath, expectedCommand);
                var direct = LogDisplayRow.Create(original);
                CheckArgumentRow(direct, expectedPath, expectedCommand);
                using (JsonDocument.Parse(direct.Entry.Arguments!)) { }
                Require(direct.EstimatedBytes < 200_000, "直接 Create 保留了完整正文");
#endif
            }

            // 嵌套对象、数组及转义不能冒充顶层元数据。
            var nestedJson = "{\"content\":{\"items\":[\"" + new string('z', 20_000)
                + "\",{\"host\":\"wrong\",\"path\":\"wrong\"}]},\"host\":\"argument-host\",\"path\":"
                + JsonSerializer.Serialize(expectedPath) + ",\"command\":" + JsonSerializer.Serialize(expectedCommand) + "}";
            var nestedPath = Path.Combine(directory, "nested.log");
            var nestedEntry = new LogEntry { Event = "tool_call", Arguments = nestedJson };
            File.WriteAllText(nestedPath, nestedEntry.ToJsonLine() + "\n", new UTF8Encoding(false));
            var nested = new LogFileReader(nestedPath).ReadNew().Single();
            using (JsonDocument.Parse(nested.Arguments!)) { }
            using (var metadata = JsonDocument.Parse(nested.ArgumentsMetadata!))
            {
                Require(metadata.RootElement.GetProperty("host").GetString() == "argument-host"
                    && metadata.RootElement.GetProperty("path").GetString() == expectedPath,
                    "嵌套对象或数组污染顶层元数据");
            }

            var halfPath = Path.Combine(directory, "half-argument.log");
            var halfArguments = "{\"content\":\"" + new string('q', 20_000)
                + "\",\"host\":\"argument-host\",\"path\":\"/tmp/中文🙂\"}";
            var halfBytes = Encoding.UTF8.GetBytes(new LogEntry { Arguments = halfArguments }.ToJsonLine() + "\n");
            var split = halfBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes("中")) + 1;
            Require(split > 20_000, "半字符测试没有跨过入参正文");
            using (var stream = File.Create(halfPath)) stream.Write(halfBytes.AsSpan(0, split));
            var halfReader = new LogFileReader(halfPath);
            Require(halfReader.ReadNew().Count == 0, "半行入参提前入列");
            using (var stream = new FileStream(halfPath, FileMode.Append)) stream.Write(halfBytes.AsSpan(split));
            var half = halfReader.ReadNew().Single();
            using (var metadata = JsonDocument.Parse(half.ArgumentsMetadata!))
            {
                Require(metadata.RootElement.GetProperty("path").GetString() == "/tmp/中文🙂", "入参 UTF-8 半字符衔接损坏");
            }
#if WINDOWS_GUI
            CheckArgumentRow(LogDisplayRow.Create(nested), expectedPath, expectedCommand);
            CheckArgumentRow(LogDisplayRow.Create(nestedEntry), expectedPath, expectedCommand);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    CheckReviewedControls(nestedPath, expectedPath);
                    completion.SetResult();
                }
                catch (Exception exception)
                {
                    completion.SetException(exception);
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            await completion.Task;
#else
            await Task.CompletedTask;
#endif
            Console.WriteLine("PASS reviewed structured argument previews and metadata");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

#if WINDOWS_GUI
    private static void CheckArgumentRow(LogDisplayRow row, string expectedPath, string expectedCommand)
    {
        Require(row.HostText == "argument-host", "缺省主机未从超长入参恢复");
        Require(row.Target?.Contains(expectedPath, StringComparison.Ordinal) == true
            && row.Target.Contains(expectedCommand, StringComparison.Ordinal), "对象元数据或 JSON 转义丢失");
        Require(row.Summary.Contains(expectedPath, StringComparison.Ordinal)
            && row.SearchText.Contains(expectedPath, StringComparison.Ordinal)
            && row.SearchText.Contains("argument-host", StringComparison.Ordinal)
            && row.SearchText.Contains(expectedCommand, StringComparison.Ordinal), "摘要或搜索丢失尾部元数据");
        Require(row.BuildDetail().Contains("已截断", StringComparison.Ordinal), "详情无法辨认正文已截断");
    }

    private static void CheckReviewedControls(string path, string expectedPath)
    {
        var controlPath = Path.Combine(Path.GetDirectoryName(path)!, "controls.log");
        File.WriteAllText(controlPath, string.Empty);
        using var window = new Form { Text = "RemoteFs 日志修复验收", Width = 1100, Height = 750 };
        using var page = new LogViewTab(new ConfigStore(), controlPath, 512 * 1024);
        window.Controls.Add(page);
        window.Show();
        File.AppendAllText(controlPath, File.ReadAllText(path)
            + new LogEntry { Event = "tool_call", Tool = "unrelated", Arguments = "{\"path\":\"/tmp/other\"}" }.ToJsonLine() + "\n");
        var list = Descendants(page).OfType<ListView>().Single();
        PumpUntil(() => list.VirtualListSize == 2);
        Require(Enumerable.Range(0, list.VirtualListSize).Any(index => list.Items[index].SubItems.Cast<ListViewItem.ListViewSubItem>()
            .Any(cell => cell.Text.Contains(expectedPath, StringComparison.Ordinal))), "真实列表未显示入参对象");
        var search = Descendants(page).OfType<TextBox>().Single(box => !box.Multiline);
        foreach (var query in new[] { "argument-host", "quoted", "printf" })
        {
            search.Text = "no-matching-log-fixture";
            PumpUntil(() => list.VirtualListSize == 0);
            search.Text = query;
            PumpUntil(() => list.VirtualListSize == 1);
            Require(list.Items[0].SubItems.Cast<ListViewItem.ListViewSubItem>()
                .Any(cell => cell.Text.Contains(expectedPath, StringComparison.Ordinal)), "真实搜索未命中保留的入参元数据");
        }

        list.SelectedIndices.Add(0);
        PumpUntil(() => Descendants(page).OfType<TextBox>().Any(box => box.Multiline
            && box.Text.Contains(expectedPath, StringComparison.Ordinal)
            && box.Text.Contains("已截断", StringComparison.Ordinal)));
        Require(page.RetainedLogBytes <= 512 * 1024, "结构化预览绕过日志总字节预算");
        if (Environment.GetEnvironmentVariable("REMOTE_FS_TEST_GUI_OBSERVE") == "1")
        {
            Application.Run(window);
        }
    }
#endif

    private static void CheckBatchAndHalfLines(string path)
    {
        using (var writer = new StreamWriter(path, append: false, new UTF8Encoding(false)))
        {
            for (var index = 0; index < 1_100; index++)
            {
                writer.WriteLine(new LogEntry { Message = index.ToString() }.ToJsonLine());
            }
        }

        var reader = new LogFileReader(path);
        var batch = reader.ReadTail(1024 * 1024);
        Require(batch.Count is > 0 and <= 512, "首次读取没有遵守每批行数预算");
        var seen = 0;
        while (batch.Count > 0)
        {
            Require(batch.Count <= 512, "增量读取没有遵守每批行数预算");
            foreach (var entry in batch)
            {
                Require(entry.Message == seen.ToString(), "批次边界丢失或重复日志");
                seen++;
            }

            batch = reader.ReadNew();
        }

        Require(seen == 1_100, "历史批次没有完整衔接到增量读取");
        var line = Encoding.UTF8.GetBytes("{\"message\":\"中文🙂末尾\"}");
        var emoji = Encoding.UTF8.GetBytes("🙂");
        var emojiStart = line.AsSpan().IndexOf(emoji);
        Require(emojiStart >= 0, "测试行缺少 UTF-8 多字节字符");
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write))
        {
            stream.Write(line.AsSpan(0, emojiStart + 1));
        }

        Require(reader.ReadNew().Count == 0, "未换行日志不应提前入列");
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write))
        {
            stream.Write(line.AsSpan(emojiStart + 1));
            stream.WriteByte((byte)'\n');
        }

        var completed = reader.ReadNew();
        Require(completed.Count == 1 && completed[0].Message == "中文🙂末尾", "UTF-8 半字符或半行衔接损坏");
        File.WriteAllText(path, new LogEntry { Message = "轮转后" }.ToJsonLine() + "\n", new UTF8Encoding(false));
        Require(reader.ReadNew().Single().Message == "轮转后", "截短轮转后未重新从头读取");
    }

    private static void CheckLongUnterminatedLine(string path)
    {
        File.WriteAllText(path, "{\"timestamp\":\"2026-01-01 00:00:00\",\"level\":\"Error\",\"event\":\"tool_call\",\"tool\":\"remote_exec\",\"host\":\"fixture\",\"response\":\"", new UTF8Encoding(false));
        var reader = new LogFileReader(path);
        Require(reader.ReadNew().Count == 0, "半行提前解析");
        var chunk = new string('x', 256 * 1024);
        long allocated = 0;
        for (var index = 0; index < 24; index++)
        {
            File.AppendAllText(path, chunk, new UTF8Encoding(false));
            var before = GC.GetAllocatedBytesForCurrentThread();
            Require(reader.ReadNew().Count == 0, "超长半行提前解析");
            allocated += GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Require(allocated < 4 * 1024 * 1024, "超长未换行日志持续累计正文，读取分配超过预算");
        File.AppendAllText(path, "\",\"success\":false,\"error\":\"failure after huge payload\"}\n" + new LogEntry { Message = "following log" }.ToJsonLine() + "\n", new UTF8Encoding(false));
        var entries = reader.ReadNew();
        Require(entries.Count == 2, "超长单条日志被丢弃或阻塞后续日志");
        var oversized = entries[0];
        Require(oversized.Tool == "remote_exec" && oversized.Host == "fixture" && oversized.Success == false
            && oversized.Error == "failure after huge payload", "截断丢失了工具、主机或尾部错误信息");
        Require(oversized.Response is { Length: < 20_000 } && oversized.Response.Contains("已截断", StringComparison.Ordinal), "超长日志未保留可识别的截断说明");
        Require(entries[1].Message == "following log", "超长行后面的日志丢失");
        Require(new FileInfo(path).Length > 6 * 1024 * 1024, "读取器改变了磁盘上的完整日志");
        var catchUp = new LogFileReader(path);
        Require(catchUp.ReadNew().Count == 0, "单批读取跨过了 1 MiB 字节预算");
        var caughtUpEntries = new List<LogEntry>();
        for (var index = 0; index < 8; index++)
        {
            caughtUpEntries.AddRange(catchUp.ReadNew());
        }

        Require(caughtUpEntries.Count == 2 && caughtUpEntries[0].Error == "failure after huge payload", "字节预算边界损坏了超长行的偏移或解析状态");

        var tail = new LogFileReader(path);
        var tailEntries = tail.ReadTail(512 * 1024);
        Require(tailEntries.Any(entry => entry.Message?.Contains("完整内容在日志文件中", StringComparison.Ordinal) == true), "尾部窗口切中超长行时没有可见说明");
        Require(tailEntries.Any(entry => entry.Message == "following log"), "尾部截断影响后续完整日志");
        File.WriteAllText(path, "{\"message\":\"" + new string('a', 16 * 1024 - 6)
            + "\\uD83D\\uDE00tail\",\"success\":false,\"error\":\"escaped boundary\"}\n", new UTF8Encoding(false));
        var escapedBoundary = new LogFileReader(path).ReadNew();
        Require(escapedBoundary.Count == 1 && escapedBoundary[0].Error == "escaped boundary"
            && escapedBoundary[0].Message?.Contains("已截断", StringComparison.Ordinal) == true,
            "截断拆开了 JSON 转义的 UTF-16 代理项");
    }

#if WINDOWS_GUI
    /// <summary>首屏必须显示打开时已经存在的历史日志，不能只等增量追加。</summary>
    private static void CheckInitialLoad(string path)
    {
        using (var writer = new StreamWriter(path, append: false, new UTF8Encoding(false)))
        {
            for (var index = 0; index < 3; index++)
            {
                writer.WriteLine(new LogEntry
                {
                    Event = "tool_call",
                    Tool = "initial",
                    Message = "initial-" + index
                }.ToJsonLine());
            }
        }

        using var window = new Form { Width = 900, Height = 600 };
        using var page = new LogViewTab(new ConfigStore(), path, 512 * 1024);
        window.Controls.Add(page);
        window.Show();
        var list = Descendants(page).OfType<ListView>().Single();
        PumpUntil(() => list.VirtualListSize == 3);
        Require(Enumerable.Range(0, list.VirtualListSize).Any(index => list.Items[index].SubItems
            .Cast<ListViewItem.ListViewSubItem>()
            .Any(cell => cell.Text.Contains("initial-2", StringComparison.Ordinal))), "首屏没有加载已有历史日志");
        if (Environment.GetEnvironmentVariable("REMOTE_FS_TEST_GUI_OBSERVE") == "1")
        {
            Application.Run(window);
        }
    }

    private static void CheckControls(string path)
    {
        File.WriteAllText(path, string.Empty);
        using var window = new Form { Width = 900, Height = 600 };
        var page = new LogViewTab(new ConfigStore(), path, 512 * 1024);
        window.Controls.Add(page);
        window.Show();
        Application.DoEvents();
        var list = Descendants(page).OfType<ListView>().Single();
        var menu = list.ContextMenuStrip ?? throw new InvalidOperationException("日志列表没有上下文菜单");
        using (var writer = new StreamWriter(path, append: true, new UTF8Encoding(false)))
        {
            for (var index = 0; index < 80; index++)
            {
                writer.WriteLine(new LogEntry
                {
                    Event = "tool_call",
                    Tool = "fixture",
                    Response = new string('r', 8 * 1024),
                    Message = "budget-" + index
                }.ToJsonLine());
            }
        }

        PumpUntil(() => list.VirtualListSize > 0);
        Require(page.RetainedLogBytes <= 512 * 1024, "真实日志列表超过总字节预算");
        Require(list.VirtualListSize is > 0 and < 80, "真实日志列表未淘汰旧正文或误删全部日志");
        var last = list.Items[list.VirtualListSize - 1];
        Require(last.SubItems.Cast<ListViewItem.ListViewSubItem>().Any(item => item.Text.Contains("budget-79", StringComparison.Ordinal)), "预算淘汰未保留最新日志");
        list.SelectedIndices.Add(list.VirtualListSize - 1);
        Application.DoEvents();
        Require(Descendants(page).OfType<TextBox>().Any(box => box.Multiline && box.Text.Contains("budget-79", StringComparison.Ordinal)), "预算内条目无法展示详情");
        page.Dispose();
        Require(menu.IsDisposed && page.RetainedLogBytes == 0, "日志控件释放后仍持有菜单或日志缓存");
        using var editor = new HostEditorForm();
        editor.CreateControl();
        var trayMenu = editor.TrayContextMenu;
        editor.Dispose();
        Require(trayMenu.IsDisposed, "直接 Dispose 主机编辑窗口未释放托盘菜单");
    }

    private static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            Application.DoEvents();
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(4))
            {
                throw new InvalidOperationException("日志控件未在定时器周期内更新");
            }

            Thread.Sleep(10);
        }
    }
#endif

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
