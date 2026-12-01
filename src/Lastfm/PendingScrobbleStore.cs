using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Logging;

namespace Emby.Plugins.Lastfm.Lastfm
{
    /// <summary>
    /// 一条提交失败、等待补交的听歌记录。保存的是「库内原始值」，
    /// 补交时会重新走艺术家解析与字形决定，保证与正常提交一致。
    /// </summary>
    internal sealed class PendingScrobble
    {
        public string Artist { get; set; }

        public string Track { get; set; }

        public string Album { get; set; }

        /// <summary>开始播放的 Unix 时间（秒），即提交给 Last.fm 的 timestamp。</summary>
        public long Timestamp { get; set; }

        public int Duration { get; set; }

        public int Attempts { get; set; }

        /// <summary>入队时间（Unix 秒），用于展示与上限丢弃顺序。</summary>
        public long AddedAt { get; set; }

        /// <summary>去重键：(artist, track, timestamp)。</summary>
        internal bool Matches(PendingScrobble other)
        {
            return other != null
                && string.Equals(Artist ?? string.Empty, other.Artist ?? string.Empty, StringComparison.Ordinal)
                && string.Equals(Track ?? string.Empty, other.Track ?? string.Empty, StringComparison.Ordinal)
                && Timestamp == other.Timestamp;
        }
    }

    /// <summary>
    /// 持久化的待补交队列：文件 {PluginConfigurationsPath}/EmbyLastfmPendingScrobbles.json，
    /// 上限 500 条，超出丢弃最旧的。所有 IO/解析异常都被吞掉，绝不抛到播放链路。
    /// 不使用 System.Text.Json：读写由本类的纯函数完成，便于自测。
    /// </summary>
    internal sealed class PendingScrobbleStore
    {
        internal const int MaxItems = 500;
        internal const string FileName = "EmbyLastfmPendingScrobbles.json";
        private const string LogPrefix = "[LastFM] ";

        private readonly ILogger _logger;
        private readonly string _path;
        private readonly object _lock = new object();
        private List<PendingScrobble> _items;

        public PendingScrobbleStore(ILogger logger, IApplicationPaths applicationPaths)
        {
            _logger = logger;
            try
            {
                _path = Path.Combine(applicationPaths.PluginConfigurationsPath, FileName);
            }
            catch (Exception ex)
            {
                // 路径都拿不到时退化为内存队列，绝不抛出。
                _path = null;
                _logger?.ErrorException(LogPrefix + "Pending scrobble store has no usable path.", ex);
            }
        }

        /// <summary>同一 (artist, track, timestamp) 已存在则不重复添加。</summary>
        public void Add(PendingScrobble item)
        {
            if (item == null)
            {
                return;
            }

            try
            {
                lock (_lock)
                {
                    var items = EnsureLoadedLocked();
                    PendingScrobble dropped;
                    if (!AddCore(items, item, MaxItems, out dropped))
                    {
                        return;
                    }

                    if (dropped != null)
                    {
                        _logger?.Info(LogPrefix + "Pending scrobble queue exceeded " +
                                      MaxItems.ToString(CultureInfo.InvariantCulture) +
                                      " items; dropped oldest: artist='" + (dropped.Artist ?? string.Empty) +
                                      "', track='" + (dropped.Track ?? string.Empty) +
                                      "', timestamp=" + dropped.Timestamp.ToString(CultureInfo.InvariantCulture) + ".");
                    }

                    SaveLocked(items);
                }
            }
            catch (Exception ex)
            {
                _logger?.ErrorException(LogPrefix + "Could not queue pending scrobble.", ex);
            }
        }

        /// <summary>返回当前队列的副本（按入队顺序）。</summary>
        public IReadOnlyList<PendingScrobble> Snapshot()
        {
            try
            {
                lock (_lock)
                {
                    return new List<PendingScrobble>(EnsureLoadedLocked());
                }
            }
            catch (Exception ex)
            {
                _logger?.ErrorException(LogPrefix + "Could not read pending scrobbles.", ex);
                return Array.Empty<PendingScrobble>();
            }
        }

        /// <summary>按 artist+track+timestamp 匹配删除，成功返回 true。</summary>
        public bool Remove(PendingScrobble item)
        {
            if (item == null)
            {
                return false;
            }

            try
            {
                lock (_lock)
                {
                    var items = EnsureLoadedLocked();
                    if (!RemoveCore(items, item))
                    {
                        return false;
                    }

                    SaveLocked(items);
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logger?.ErrorException(LogPrefix + "Could not remove pending scrobble.", ex);
                return false;
            }
        }

        /// <summary>按 artist+track+timestamp 匹配更新重试次数。</summary>
        public void UpdateAttempts(PendingScrobble item, int attempts)
        {
            if (item == null)
            {
                return;
            }

            try
            {
                lock (_lock)
                {
                    var items = EnsureLoadedLocked();
                    if (!UpdateAttemptsCore(items, item, attempts))
                    {
                        return;
                    }

                    SaveLocked(items);
                }
            }
            catch (Exception ex)
            {
                _logger?.ErrorException(LogPrefix + "Could not update pending scrobble attempts.", ex);
            }
        }

        /// <summary>纯函数：去重 + 追加 + 上限裁剪（丢弃最旧的）。</summary>
        internal static bool AddCore(List<PendingScrobble> items, PendingScrobble item, int maxItems, out PendingScrobble dropped)
        {
            dropped = null;
            if (items == null || item == null)
            {
                return false;
            }

            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] != null && items[i].Matches(item))
                {
                    return false;
                }
            }

            items.Add(item);
            if (maxItems > 0)
            {
                while (items.Count > maxItems)
                {
                    dropped = items[0];
                    items.RemoveAt(0);
                }
            }

            return true;
        }

        /// <summary>纯函数：按 artist+track+timestamp 删除第一条匹配。</summary>
        internal static bool RemoveCore(List<PendingScrobble> items, PendingScrobble item)
        {
            if (items == null || item == null)
            {
                return false;
            }

            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] != null && items[i].Matches(item))
                {
                    items.RemoveAt(i);
                    return true;
                }
            }

            return false;
        }

        /// <summary>纯函数：按 artist+track+timestamp 更新第一条匹配的 attempts。</summary>
        internal static bool UpdateAttemptsCore(List<PendingScrobble> items, PendingScrobble item, int attempts)
        {
            if (items == null || item == null)
            {
                return false;
            }

            for (var i = 0; i < items.Count; i++)
            {
                if (items[i] != null && items[i].Matches(item))
                {
                    items[i].Attempts = attempts < 0 ? 0 : attempts;
                    return true;
                }
            }

            return false;
        }

        /// <summary>纯函数：序列化为 JSON 数组。</summary>
        internal static string Serialize(IList<PendingScrobble> items)
        {
            var builder = new StringBuilder();
            builder.Append('[');
            if (items != null)
            {
                var first = true;
                for (var i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    if (item == null)
                    {
                        continue;
                    }

                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    builder.Append('{');
                    builder.Append("\"artist\":");
                    AppendQuoted(builder, item.Artist);
                    builder.Append(",\"track\":");
                    AppendQuoted(builder, item.Track);
                    builder.Append(",\"album\":");
                    AppendQuoted(builder, item.Album);
                    builder.Append(",\"timestamp\":").Append(item.Timestamp.ToString(CultureInfo.InvariantCulture));
                    builder.Append(",\"duration\":").Append(item.Duration.ToString(CultureInfo.InvariantCulture));
                    builder.Append(",\"attempts\":").Append(item.Attempts.ToString(CultureInfo.InvariantCulture));
                    builder.Append(",\"added_at\":").Append(item.AddedAt.ToString(CultureInfo.InvariantCulture));
                    builder.Append('}');
                }
            }

            builder.Append(']');
            return builder.ToString();
        }

        /// <summary>
        /// 纯函数：解析 JSON 数组。任何格式错误都只保留已成功解析的前缀，
        /// 不抛异常；空/非法输入返回空列表。
        /// </summary>
        internal static List<PendingScrobble> Parse(string json)
        {
            var result = new List<PendingScrobble>();
            if (string.IsNullOrWhiteSpace(json))
            {
                return result;
            }

            try
            {
                var reader = new JsonReader(json);
                reader.SkipWhitespace();
                if (reader.End || reader.Peek != '[')
                {
                    return result;
                }

                reader.Next();
                reader.SkipWhitespace();
                if (!reader.End && reader.Peek == ']')
                {
                    reader.Next();
                    return result;
                }

                while (!reader.End)
                {
                    reader.SkipWhitespace();
                    if (reader.End)
                    {
                        break;
                    }

                    var item = reader.ReadObject();
                    if (item != null)
                    {
                        result.Add(item);
                    }

                    reader.SkipWhitespace();
                    if (reader.End)
                    {
                        break;
                    }

                    if (reader.Peek == ',')
                    {
                        reader.Next();
                        continue;
                    }

                    if (reader.Peek == ']')
                    {
                        reader.Next();
                        break;
                    }

                    // 非法分隔符：停止解析，保留前缀。
                    break;
                }
            }
            catch
            {
                // 解析失败保留已读部分。
            }

            return result;
        }

        private List<PendingScrobble> EnsureLoadedLocked()
        {
            if (_items == null)
            {
                _items = LoadLocked();
            }

            return _items;
        }

        private List<PendingScrobble> LoadLocked()
        {
            try
            {
                if (string.IsNullOrEmpty(_path) || !File.Exists(_path))
                {
                    return new List<PendingScrobble>();
                }

                var json = File.ReadAllText(_path, Encoding.UTF8);
                return Parse(json);
            }
            catch (Exception ex)
            {
                _logger?.ErrorException(LogPrefix + "Could not load pending scrobbles from disk.", ex);
                return new List<PendingScrobble>();
            }
        }

        /// <summary>调用方需持有 _lock。先写 .tmp 再替换，避免半截文件。</summary>
        private void SaveLocked(List<PendingScrobble> items)
        {
            if (string.IsNullOrEmpty(_path))
            {
                return;
            }

            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var tempPath = _path + ".tmp";
            File.WriteAllText(tempPath, Serialize(items), new UTF8Encoding(false));

            try
            {
                if (File.Exists(_path))
                {
                    File.Replace(tempPath, _path, null);
                }
                else
                {
                    File.Move(tempPath, _path);
                }
            }
            catch
            {
                // 某些平台/文件系统不支持 Replace：退化为覆盖 + 清理临时文件。
                File.Copy(tempPath, _path, true);
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // 临时文件清不掉不影响主文件。
                }
            }
        }

        private static void AppendQuoted(StringBuilder builder, string value)
        {
            builder.Append('"');
            if (value != null)
            {
                foreach (var ch in value)
                {
                    switch (ch)
                    {
                        case '"':
                            builder.Append("\\\"");
                            break;
                        case '\\':
                            builder.Append("\\\\");
                            break;
                        case '\b':
                            builder.Append("\\b");
                            break;
                        case '\f':
                            builder.Append("\\f");
                            break;
                        case '\n':
                            builder.Append("\\n");
                            break;
                        case '\r':
                            builder.Append("\\r");
                            break;
                        case '\t':
                            builder.Append("\\t");
                            break;
                        default:
                            if (ch < 0x20)
                            {
                                builder.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                            }
                            else
                            {
                                builder.Append(ch);
                            }

                            break;
                    }
                }
            }

            builder.Append('"');
        }

        /// <summary>够用即可的 JSON 读取器（只处理本文件固定的字段结构）。</summary>
        private sealed class JsonReader
        {
            private readonly string _text;
            private int _index;

            public JsonReader(string text)
            {
                _text = text ?? string.Empty;
                _index = 0;
            }

            public bool End => _index >= _text.Length;

            public char Peek => _text[_index];

            public void Next()
            {
                _index++;
            }

            public void SkipWhitespace()
            {
                while (!End && char.IsWhiteSpace(_text[_index]))
                {
                    _index++;
                }
            }

            public PendingScrobble ReadObject()
            {
                Expect('{');
                var item = new PendingScrobble();
                SkipWhitespace();
                if (!End && Peek == '}')
                {
                    Next();
                    return item;
                }

                while (!End)
                {
                    SkipWhitespace();
                    if (End)
                    {
                        return item;
                    }

                    if (Peek == '}')
                    {
                        Next();
                        return item;
                    }

                    var key = ReadString();
                    SkipWhitespace();
                    Expect(':');
                    SkipWhitespace();

                    switch (key)
                    {
                        case "artist":
                            item.Artist = ReadStringValue();
                            break;
                        case "track":
                            item.Track = ReadStringValue();
                            break;
                        case "album":
                            item.Album = ReadStringValue();
                            break;
                        case "timestamp":
                            item.Timestamp = ReadLong();
                            break;
                        case "duration":
                            item.Duration = ToInt(ReadLong());
                            break;
                        case "attempts":
                            item.Attempts = ToInt(ReadLong());
                            break;
                        case "added_at":
                            item.AddedAt = ReadLong();
                            break;
                        default:
                            SkipValue();
                            break;
                    }

                    SkipWhitespace();
                    if (End)
                    {
                        return item;
                    }

                    if (Peek == ',')
                    {
                        Next();
                        continue;
                    }

                    if (Peek == '}')
                    {
                        Next();
                        return item;
                    }

                    throw new FormatException("Unexpected character in pending scrobble object.");
                }

                return item;
            }

            private static int ToInt(long value)
            {
                if (value > int.MaxValue)
                {
                    return int.MaxValue;
                }

                if (value < int.MinValue)
                {
                    return int.MinValue;
                }

                return (int)value;
            }

            private string ReadStringValue()
            {
                SkipWhitespace();
                if (End)
                {
                    return null;
                }

                if (Peek == '"')
                {
                    return ReadString();
                }

                var token = ReadToken();
                return string.Equals(token, "null", StringComparison.Ordinal) ? null : token;
            }

            private long ReadLong()
            {
                var token = ReadToken();
                long parsed;
                return long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : 0;
            }

            private string ReadString()
            {
                Expect('"');
                var builder = new StringBuilder();
                while (!End)
                {
                    var ch = _text[_index];
                    Next();
                    if (ch == '"')
                    {
                        return builder.ToString();
                    }

                    if (ch != '\\')
                    {
                        builder.Append(ch);
                        continue;
                    }

                    if (End)
                    {
                        break;
                    }

                    var escape = _text[_index];
                    Next();
                    switch (escape)
                    {
                        case '"':
                            builder.Append('"');
                            break;
                        case '\\':
                            builder.Append('\\');
                            break;
                        case '/':
                            builder.Append('/');
                            break;
                        case 'b':
                            builder.Append('\b');
                            break;
                        case 'f':
                            builder.Append('\f');
                            break;
                        case 'n':
                            builder.Append('\n');
                            break;
                        case 'r':
                            builder.Append('\r');
                            break;
                        case 't':
                            builder.Append('\t');
                            break;
                        case 'u':
                            builder.Append(ReadUnicodeEscape());
                            break;
                        default:
                            builder.Append(escape);
                            break;
                    }
                }

                throw new FormatException("Unterminated string in pending scrobble JSON.");
            }

            private char ReadUnicodeEscape()
            {
                if (_index + 4 > _text.Length)
                {
                    throw new FormatException("Truncated unicode escape.");
                }

                int code;
                if (!int.TryParse(_text.Substring(_index, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                {
                    throw new FormatException("Invalid unicode escape.");
                }

                _index += 4;
                return (char)code;
            }

            private string ReadToken()
            {
                var start = _index;
                while (!End)
                {
                    var ch = _text[_index];
                    if (char.IsWhiteSpace(ch) || ch == ',' || ch == '}' || ch == ']')
                    {
                        break;
                    }

                    _index++;
                }

                return _text.Substring(start, _index - start);
            }

            private void SkipValue()
            {
                SkipWhitespace();
                if (End)
                {
                    return;
                }

                var ch = Peek;
                if (ch == '"')
                {
                    ReadString();
                    return;
                }

                if (ch == '{' || ch == '[')
                {
                    SkipComposite();
                    return;
                }

                ReadToken();
            }

            private void SkipComposite()
            {
                var depth = 0;
                var inString = false;
                while (!End)
                {
                    var ch = _text[_index];
                    if (inString)
                    {
                        if (ch == '\\')
                        {
                            _index += 2;
                            continue;
                        }

                        if (ch == '"')
                        {
                            inString = false;
                        }

                        _index++;
                        continue;
                    }

                    if (ch == '"')
                    {
                        inString = true;
                    }
                    else if (ch == '{' || ch == '[')
                    {
                        depth++;
                    }
                    else if (ch == '}' || ch == ']')
                    {
                        depth--;
                        if (depth <= 0)
                        {
                            _index++;
                            return;
                        }
                    }

                    _index++;
                }
            }

            private void Expect(char expected)
            {
                if (End || Peek != expected)
                {
                    throw new FormatException("Expected '" + expected + "' in pending scrobble JSON.");
                }

                Next();
            }
        }
    }
}
