using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteFs.Logging;

/// <summary>
/// 日志条目，序列化成 JSONL 的一行
/// </summary>
public sealed class LogEntry
{
    public string Timestamp { get; init; } = string.Empty;

    public string Level { get; init; } = "Info";

    public int ProcessId { get; init; }

    /// <summary>事件类型：tool_call / tool_timing / event / error</summary>
    public string Event { get; init; } = "event";

    public string? Message { get; init; }

    public string? Tool { get; init; }

    public string? Host { get; init; }

    public long? ElapsedMilliseconds { get; init; }

    public bool? Success { get; init; }

    /// <summary>入参原文（JSON 字符串）</summary>
    public string? Arguments { get; init; }

    /// <summary>显示预览单独保留的短元数据，不写回磁盘日志。</summary>
    [JsonIgnore]
    internal string? ArgumentsMetadata { get; set; }

    /// <summary>出参原文</summary>
    public string? Response { get; init; }

    /// <summary>错误信息与堆栈</summary>
    public string? Error { get; init; }

    /// <summary>序列化成 JSONL 的一行</summary>
    public string ToJsonLine()
    {
        return JsonSerializer.Serialize(this, JsonOptions);
    }

    /// <summary>
    /// 从 JSONL 的一行反序列化，解析失败返回 null
    /// </summary>
    public static LogEntry? FromJsonLine(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<LogEntry>(line, JsonOptions);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}

/// <summary>逐字符扫描入参；只保留短顶层元数据和有界正文预览。</summary>
internal sealed class LogArgumentPreview
{
    private const int OriginalLimit = 16 * 1024;
    private const int PreviewLimit = 2048;
    private const int ScalarLimit = 256;
    private readonly StringBuilder _original = new();
    private readonly StringBuilder _token = new();
    private readonly Dictionary<string, string> _metadata = new(StringComparer.Ordinal);
    private int _depth;
    private bool _rootObject;
    private bool _started;
    private bool _insideString;
    private bool _propertyToken;
    private bool _expectProperty;
    private bool _captureToken;
    private bool _escaped;
    private int _unicodeRemaining;
    private int _unicodeValue;
    private bool _primitive;
    private bool _truncated;
    private string? _propertyName;

    public void Append(char character)
    {
        if (_original.Length < OriginalLimit && !_truncated)
        {
            _original.Append(character);
        }
        else
        {
            _truncated = true;
        }

        if (_insideString)
        {
            if (_unicodeRemaining > 0)
            {
                _unicodeValue = (_unicodeValue << 4) | HexValue(character);
                if (--_unicodeRemaining == 0)
                {
                    AppendToken((char)_unicodeValue);
                }
            }
            else if (_escaped)
            {
                _escaped = false;
                if (character == 'u')
                {
                    _unicodeRemaining = 4;
                    _unicodeValue = 0;
                }
                else
                {
                    AppendToken(DecodeEscape(character));
                }
            }
            else if (character == '\\')
            {
                _escaped = true;
            }
            else if (character == '"')
            {
                _insideString = false;
                if (_propertyToken)
                {
                    _propertyName = _token.ToString();
                }
                else if (_depth == 1)
                {
                    SaveScalar();
                }
            }
            else
            {
                AppendToken(character);
            }

            return;
        }

        if (_primitive)
        {
            if (character is not (',' or '}' or ']') && !char.IsWhiteSpace(character))
            {
                AppendToken(character);
                return;
            }

            SaveScalar();
            _primitive = false;
        }

        if (!_started && !char.IsWhiteSpace(character))
        {
            _started = true;
            _rootObject = character == '{';
        }

        switch (character)
        {
            case '"':
                _insideString = true;
                _propertyToken = _rootObject && _depth == 1 && _expectProperty;
                _captureToken = _propertyToken || (_rootObject && _depth == 1 && IsMetadata(_propertyName));
                _token.Clear();
                break;
            case '{':
            case '[':
                _depth++;
                if (_rootObject && _depth == 1)
                {
                    _expectProperty = true;
                }
                break;
            case '}':
            case ']':
                _depth--;
                break;
            case ':':
                if (_depth == 1) _expectProperty = false;
                break;
            case ',':
                if (_depth == 1)
                {
                    _expectProperty = true;
                    _propertyName = null;
                }
                break;
            default:
                if (_rootObject && _depth == 1 && !_expectProperty && !char.IsWhiteSpace(character))
                {
                    _primitive = true;
                    _captureToken = IsMetadata(_propertyName);
                    _token.Clear();
                    AppendToken(character);
                }
                break;
        }
    }

    public (string Text, string? Metadata) Complete()
    {
        if (!_truncated)
        {
            return (_original.ToString(), null);
        }

        var length = char.IsHighSurrogate(_original[PreviewLimit - 1]) ? PreviewLimit - 1 : PreviewLimit;
        var text = JsonSerializer.Serialize(new
        {
            preview = _original.ToString(0, length),
            note = "… 已截断，完整内容在日志文件中。"
        }, PreviewJson);
        return (text, JsonSerializer.Serialize(_metadata, PreviewJson));
    }

    public static (string Text, string? Metadata) Bound(string text)
    {
        if (text.Length <= OriginalLimit) return (text, null);
        var preview = new LogArgumentPreview();
        foreach (var character in text) preview.Append(character);
        return preview.Complete();
    }

    private void AppendToken(char character)
    {
        if (_captureToken && _token.Length < ScalarLimit) _token.Append(character);
    }

    private void SaveScalar()
    {
        if (!_captureToken || !IsMetadata(_propertyName)) return;
        if (_primitive && !long.TryParse(_token.ToString(), System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out _)) return;
        if (_token.Length > 0 && char.IsHighSurrogate(_token[^1])) _token.Length--;
        _metadata[_propertyName!] = _token.ToString();
    }

    // 沿用列表已有的通用字段，不按工具维护另一套摘要规则。
    private static bool IsMetadata(string? name) => name is "host" or "path" or "command"
        or "pattern" or "filePattern" or "source" or "destination" or "localPath" or "remotePath"
        or "target" or "linkPath" or "jobId" or "startLine" or "endLine";

    internal static char DecodeEscape(char character) => character switch
    {
        'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', _ => character
    };

    internal static int HexValue(char character) => character switch
    {
        >= '0' and <= '9' => character - '0',
        >= 'a' and <= 'f' => character - 'a' + 10,
        >= 'A' and <= 'F' => character - 'A' + 10,
        _ => 0
    };

    private static readonly JsonSerializerOptions PreviewJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
