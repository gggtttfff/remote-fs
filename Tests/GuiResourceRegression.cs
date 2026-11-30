using System.Text.Json;
                    CheckInitialLoad(Path.Combine(directory, "initial.log"));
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
