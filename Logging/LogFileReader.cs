using System.Text;
using System.Text.Json;
using RemoteFs.Common;

namespace RemoteFs.Logging;

/// <summary>
/// 有界读取 JSONL；偏移始终以字节计算，半行和 UTF-8 解码状态留给下次读取。
/// </summary>
public sealed class LogFileReader
{
    private const int BatchBytes = 1024 * 1024;
    private const int BatchLines = 512;
    private const int StringCharacters = 16 * 1024;
    private const int LineCharacters = 256 * 1024;
    private const string TruncationNote = "… 已截断，完整内容在日志文件中。";

    private readonly string _activeFilePath;
    private readonly byte[] _buffer = new byte[64 * 1024];
    private readonly char[] _characters = new char[Encoding.UTF8.GetMaxCharCount(64 * 1024)];
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _line = new();
    private long _position;
    private bool _skipFirstLine;
    private bool _insideString;
    private bool _escaped;
    private int _unicodeRemaining;
    private bool _lastEscapedHighSurrogate;
    private int _stringCharacters;
    private bool _clippingString;
    private bool _lineOverflow;
    private int _stringStart;
    private bool _lastStringIsArguments;
    private bool _argumentsPending;
    private LogArgumentPreview? _argumentPreview;
    private string? _argumentsMetadata;
    private int _argumentUnicodeValue;

    public LogFileReader(string activeFilePath)
    {
        _activeFilePath = activeFilePath;
    }

    /// <summary>
    /// 从指定尾部窗口开始读取一批；剩余历史与后续追加内容由 ReadNew 继续读取。
    /// </summary>
    public List<LogEntry> ReadTail(long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        ResetLine();
        _position = 0;
        _skipFirstLine = false;
        try
        {
            if (!File.Exists(_activeFilePath))
            {
                return new List<LogEntry>();
            }

            using var stream = OpenFile();
            _position = Math.Max(0, stream.Length - maxBytes);
            if (_position > 0 && _position < stream.Length)
            {
                stream.Position = _position - 1;
                _skipFirstLine = stream.ReadByte() != '\n';
            }

            stream.Position = _position;
            return ReadBatch(stream);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AuditLogger.Warn($"日志尾部读取失败: {exception.Message}");
            return new List<LogEntry>();
        }
    }

    /// <summary>
    /// 每次最多扫描 1 MiB / 512 行，超长字符串在解码过程中截断，不缓存整行正文。
    /// </summary>
    public List<LogEntry> ReadNew()
    {
        try
        {
            if (!File.Exists(_activeFilePath))
            {
                Reset();
                return new List<LogEntry>();
            }

            using var stream = OpenFile();
            if (stream.Length < _position)
            {
                Reset();
            }

            stream.Position = _position;
            return ReadBatch(stream);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AuditLogger.Warn($"日志增量读取失败: {exception.Message}");
            return new List<LogEntry>();
        }
    }

    private FileStream OpenFile() => new(
        _activeFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private List<LogEntry> ReadBatch(FileStream stream)
    {
        var entries = new List<LogEntry>();
        var remainingBytes = BatchBytes;
        var lines = 0;
        while (remainingBytes > 0 && lines < BatchLines)
        {
            var read = stream.Read(_buffer, 0, Math.Min(_buffer.Length, remainingBytes));
            if (read == 0)
            {
                break;
            }

            var consumed = 0;
            while (consumed < read && lines < BatchLines)
            {
                var newline = Array.IndexOf(_buffer, (byte)'\n', consumed, read - consumed);
                var end = newline < 0 ? read : newline;
                if (!_skipFirstLine)
                {
                    var characterCount = _decoder.GetChars(
                        _buffer, consumed, end - consumed, _characters, 0, flush: newline >= 0);
                    for (var index = 0; index < characterCount; index++)
                    {
                        AppendCharacter(_characters[index]);
                    }
                }

                consumed = newline < 0 ? read : end + 1;
                if (newline >= 0)
                {
                    lines++;
                    if (_skipFirstLine)
                    {
                        entries.Add(TruncatedLine("历史窗口从日志中间开始，首条日志仅部分落在读取窗口内。"));
                        _skipFirstLine = false;
                    }
                    else
                    {
                        var entry = _lineOverflow
                            ? TruncatedLine("单条日志结构超出显示预算。")
                            : LogEntry.FromJsonLine(_line.ToString());
                        if (entry is not null)
                        {
                            entry.ArgumentsMetadata = _argumentsMetadata;
                            entries.Add(entry);
                        }
                    }

                    ResetLine();
                }
            }

            // 读缓冲可能已预取下一批的字节；只提交真正消费的偏移。
            _position += consumed;
            remainingBytes -= consumed;
        }

        return entries;
    }

    private static LogEntry TruncatedLine(string reason) => new()
    {
        Level = nameof(LogLevel.Warn),
        Event = "event",
        Message = $"{reason} {TruncationNote}"
    };

    private void AppendCharacter(char character)
    {
        if (_lineOverflow)
        {
            return;
        }

        if (_line.Length >= LineCharacters - 64)
        {
            _lineOverflow = true;
            return;
        }

        if (_argumentPreview is not null)
        {
            AppendArgumentCharacter(character);
            return;
        }

        if (!_insideString)
        {
            if (character == '"')
            {
                _insideString = true;
                _stringCharacters = 0;
                _clippingString = false;
                _stringStart = _line.Length;
                if (_argumentsPending)
                {
                    _argumentsPending = false;
                    _argumentPreview = new LogArgumentPreview();
                    return;
                }
            }
            else if (character == ':')
            {
                _argumentsPending = _lastStringIsArguments;
            }
            else if (!char.IsWhiteSpace(character))
            {
                _argumentsPending = false;
            }

            _line.Append(character);
            return;
        }

        if (_escaped || _unicodeRemaining > 0)
        {
            if (!_clippingString)
            {
                _line.Append(character);
                _stringCharacters++;
            }

            if (_escaped)
            {
                _escaped = false;
                _lastEscapedHighSurrogate = false;
                _unicodeRemaining = character == 'u' ? 4 : 0;
            }
            else
            {
                _unicodeRemaining--;
                if (_unicodeRemaining == 0 && !_clippingString)
                {
                    _lastEscapedHighSurrogate = _line.Length >= 6
                        && _line[^4] is 'D' or 'd'
                        && _line[^3] is '8' or '9' or 'A' or 'a' or 'B' or 'b';
                }
            }

            return;
        }

        if (character == '"')
        {
            _lastStringIsArguments = !_clippingString && _line.Length - _stringStart == 10
                && _line.ToString(_stringStart + 1, 9).Equals("arguments", StringComparison.OrdinalIgnoreCase);
            if (_clippingString)
            {
                _line.Append(TruncationNote);
            }

            _line.Append(character);
            _insideString = false;
            return;
        }

        if (!_clippingString && _stringCharacters >= StringCharacters)
        {
            _clippingString = true;
            if (_lastEscapedHighSurrogate)
            {
                _line.Length -= 6;
            }
            else if (_line.Length > 0 && char.IsHighSurrogate(_line[^1]))
            {
                _line.Length--;
            }
        }

        if (!_clippingString)
        {
            _line.Append(character);
            _stringCharacters++;
        }

        _lastEscapedHighSurrogate = false;
        _escaped = character == '\\';
    }

    private void AppendArgumentCharacter(char character)
    {
        if (_unicodeRemaining > 0)
        {
            _argumentUnicodeValue = (_argumentUnicodeValue << 4) | LogArgumentPreview.HexValue(character);
            if (--_unicodeRemaining == 0) _argumentPreview!.Append((char)_argumentUnicodeValue);
        }
        else if (_escaped)
        {
            _escaped = false;
            if (character == 'u')
            {
                _unicodeRemaining = 4;
                _argumentUnicodeValue = 0;
            }
            else
            {
                _argumentPreview!.Append(LogArgumentPreview.DecodeEscape(character));
            }
        }
        else if (character == '\\')
        {
            _escaped = true;
        }
        else if (character == '"')
        {
            var preview = _argumentPreview!.Complete();
            _line.Append(JsonSerializer.Serialize(preview.Text));
            _argumentsMetadata = preview.Metadata;
            _argumentPreview = null;
            _insideString = false;
            _lastStringIsArguments = false;
        }
        else
        {
            _argumentPreview!.Append(character);
        }
    }

    private void Reset()
    {
        _position = 0;
        _skipFirstLine = false;
        ResetLine();
    }

    private void ResetLine()
    {
        _decoder.Reset();
        _line.Clear();
        _insideString = false;
        _escaped = false;
        _unicodeRemaining = 0;
        _lastEscapedHighSurrogate = false;
        _stringCharacters = 0;
        _clippingString = false;
        _lineOverflow = false;
        _stringStart = 0;
        _lastStringIsArguments = false;
        _argumentsPending = false;
        _argumentPreview = null;
        _argumentsMetadata = null;
        _argumentUnicodeValue = 0;
    }
}
