using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace HotLyric.Win32.Utils.LyricFiles
{
    public class ClassicLyricDocument : ILyricDocument
    {
        // 增强 LRC 的逐字时间标签：<mm:ss.xxx> / <mm:ss.xx> / <mm:ss.xxx 的 . 或 : 分隔>（与 AMLyrics 的逐字歌词格式兼容）
        private static readonly Regex EnhancedTagRegex = new Regex(@"<(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?>", RegexOptions.Compiled);
        private static readonly Regex LeadingTimeTagRegex = new Regex(@"^\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled);

        private ClassicLyricDocument(IEnumerable<ClassicLyricLine> lines)
        {
            AllLines = lines.ToArray();
        }

        public IReadOnlyList<ILyricLine> AllLines { get; }

        public ILyricLine? GetCurrentLine(TimeSpan time, bool skipEmpty)
        {
            if (AllLines.Count > 0 && time > AllLines[^1].EndTime)
            {
                return AllLines[^1];
            }

            for (int i = 0; i < AllLines.Count; i++)
            {
                var line = AllLines[i];
                if (line.EndTime > time)
                {
                    if (skipEmpty)
                    {
                        if (!string.IsNullOrEmpty(line.Text))
                        {
                            return line;
                        }
                    }
                    else if (line.StartTime <= time)
                    {
                        return line;
                    }
                }
            }
            return null;
        }

        public ILyricLine? GetNextLine(TimeSpan time, bool skipEmpty)
        {
            if (AllLines.Count > 0 && time > AllLines[^1].EndTime)
            {
                return null;
            }

            ILyricLine? curLine = null;

            for (int i = 0; i < AllLines.Count; i++)
            {
                var line = AllLines[i];

                if (line.EndTime > time)
                {
                    if (curLine == null)
                    {
                        if (skipEmpty && !string.IsNullOrEmpty(line.Text))
                        {
                            curLine = line;
                        }
                        else if (line.StartTime <= time)
                        {
                            curLine = line;
                        }
                    }
                    else
                    {
                        if (skipEmpty)
                        {
                            if (!string.IsNullOrEmpty(line.Text))
                            {
                                return line;
                            }
                        }
                        else
                        {
                            return line;
                        }
                    }
                }
            }
            return null;
        }

        public ILyricLine? GetPreviousLine(TimeSpan time, bool skipEmpty)
        {
            for (int i = AllLines.Count - 1; i >= 0; i--)
            {
                var line = AllLines[i];
                if (line.EndTime <= time)
                {
                    if (skipEmpty)
                    {
                        if (!string.IsNullOrEmpty(line.Text))
                        {
                            return line;
                        }
                    }
                    else
                    {
                        return line;
                    }
                }
            }
            return null;
        }

        public ILyricLine? GetCurrentOrNextLine(TimeSpan time, bool skipEmpty)
        {
            return GetCurrentLine(time, skipEmpty) ?? GetNextLine(time, skipEmpty);
        }

        public static ILyricDocument? Create(string lyricContent)
        {
            if (string.IsNullOrEmpty(lyricContent)) return null;

            // 增强 LRC（逐字时间标签）：每行解析为多个带独立起止时间的逐字 span（AMLyrics 逐字歌词的显示基础）
            if (lyricContent.IndexOf('<') >= 0 && EnhancedTagRegex.IsMatch(lyricContent))
            {
                var enhanced = CreateFromEnhancedLrc(lyricContent);
                if (enhanced != null && enhanced.AllLines.Count > 0)
                {
                    return enhanced;
                }
            }

            var lrcFile = Lyricify.Lyrics.Helpers.ParseHelper.ParseLyrics(lyricContent, Lyricify.Lyrics.Models.LyricsRawTypes.Lrc);
            if (lrcFile?.Lines != null)
            {
                var list = new List<ClassicLyricLine>();

                for (int i = 0; i < lrcFile.Lines.Count; i++)
                {
                    var line = lrcFile.Lines[i];
                    var nextLine = i + 1 < lrcFile.Lines.Count ? lrcFile.Lines[i + 1] : null;

                    bool isEnd = nextLine == null;

                    var span = new ClassicLyricLineSpan(
                        TimeSpan.FromMilliseconds(line.StartTime ?? 0),
                        nextLine?.StartTime is not null ? TimeSpan.FromMilliseconds((double)nextLine?.StartTime!) : TimeSpan.FromDays(100),
                        line.Text,
                        0,
                        line.Text.Length,
                        isEnd);

                    list.Add(new ClassicLyricLine(span));
                }

                return new ClassicLyricDocument(list);
            }

            return null;
        }

        private sealed class LineEvent
        {
            public TimeSpan Time { get; set; }

            public string Text { get; set; } = string.Empty;
        }

        private static TimeSpan ParseTimeTag(Match match)
        {
            var minutes = int.Parse(match.Groups[1].Value);
            var seconds = int.Parse(match.Groups[2].Value);
            var fraction = match.Groups[3].Success ? match.Groups[3].Value : "0";
            var millis = int.Parse(fraction.PadRight(3, '0').Substring(0, 3));
            return new TimeSpan(0, 0, minutes, seconds, millis);
        }

        private static void TrimEvents(List<LineEvent> events)
        {
            for (int i = 0; i < events.Count; i++)
            {
                if (events[i].Text.Length == 0) continue;
                var trimmed = events[i].Text.TrimStart();
                events[i].Text = trimmed;
                if (trimmed.Length > 0) break;
            }
            for (int i = events.Count - 1; i >= 0; i--)
            {
                if (events[i].Text.Length == 0) continue;
                var trimmed = events[i].Text.TrimEnd();
                events[i].Text = trimmed;
                if (trimmed.Length > 0) break;
            }
        }

        private static ClassicLyricDocument? CreateFromEnhancedLrc(string lyricContent)
        {
            var descriptors = new List<(TimeSpan Start, bool Enhanced, List<LineEvent>? Events, string PlainText)>();

            foreach (var raw in lyricContent.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;

                // 行首时间标签（支持一行多个时间戳）
                var times = new List<TimeSpan>();
                while (true)
                {
                    var timeMatch = LeadingTimeTagRegex.Match(line);
                    if (!timeMatch.Success) break;
                    times.Add(ParseTimeTag(timeMatch));
                    line = line.Substring(timeMatch.Length);
                }
                if (times.Count == 0) continue;

                var tagMatches = EnhancedTagRegex.Matches(line);
                if (tagMatches.Count > 0)
                {
                    var events = new List<LineEvent>();

                    var firstIndex = tagMatches[0].Index;
                    if (firstIndex > 0)
                    {
                        // 首个逐字标签之前的前奏文本，归到行开始时间
                        events.Add(new LineEvent { Time = times[0], Text = line.Substring(0, firstIndex) });
                    }

                    for (int i = 0; i < tagMatches.Count; i++)
                    {
                        var start = ParseTimeTag(tagMatches[i]);
                        var textStart = tagMatches[i].Index + tagMatches[i].Length;
                        var textEnd = i + 1 < tagMatches.Count ? tagMatches[i + 1].Index : line.Length;
                        events.Add(new LineEvent { Time = start, Text = line.Substring(textStart, textEnd - textStart) });
                    }

                    TrimEvents(events);

                    var plainText = string.Concat(events.Select(e => e.Text));
                    if (plainText.Length == 0) continue;

                    foreach (var time in times)
                    {
                        descriptors.Add((time, true, events, plainText));
                    }
                }
                else
                {
                    var text = line.Trim();
                    if (text.Length == 0) continue;

                    foreach (var time in times)
                    {
                        descriptors.Add((time, false, null, text));
                    }
                }
            }

            if (descriptors.Count == 0) return null;

            descriptors.Sort((a, b) => a.Start.CompareTo(b.Start));

            var list = new List<ClassicLyricLine>();

            for (int i = 0; i < descriptors.Count; i++)
            {
                var descriptor = descriptors[i];
                var nextStart = i + 1 < descriptors.Count ? descriptors[i + 1].Start : (TimeSpan?)null;
                var lineEnd = nextStart ?? TimeSpan.FromDays(100);
                var isEnd = nextStart == null;

                if (descriptor.Enhanced && descriptor.Events != null)
                {
                    var spans = new List<ClassicLyricLineSpan>();
                    var charIndex = 0;

                    for (int j = 0; j < descriptor.Events.Count; j++)
                    {
                        var ev = descriptor.Events[j];
                        var segStart = ev.Time;
                        var segEnd = j + 1 < descriptor.Events.Count ? descriptor.Events[j + 1].Time : lineEnd;
                        if (segEnd < segStart) segEnd = segStart;

                        if (ev.Text.Length > 0)
                        {
                            spans.Add(new ClassicLyricLineSpan(
                                segStart,
                                segEnd,
                                ev.Text,
                                charIndex,
                                ev.Text.Length,
                                isEnd && j == descriptor.Events.Count - 1));
                            charIndex += ev.Text.Length;
                        }
                    }

                    if (spans.Count == 0) continue;

                    list.Add(new ClassicLyricLine(spans, descriptor.Start, lineEnd, isEnd, descriptor.PlainText));
                }
                else
                {
                    var span = new ClassicLyricLineSpan(
                        descriptor.Start,
                        lineEnd,
                        descriptor.PlainText,
                        0,
                        descriptor.PlainText.Length,
                        isEnd);

                    list.Add(new ClassicLyricLine(span));
                }
            }

            return new ClassicLyricDocument(list);
        }

        private class ClassicLyricLine : ILyricLine
        {
            public ClassicLyricLine(ClassicLyricLineSpan span)
                : this(new ILyricLineSpan[] { span }, span.StartTime, span.EndTime, span.IsEndSpan, span.Text)
            {
            }

            public ClassicLyricLine(IReadOnlyList<ILyricLineSpan> spans, TimeSpan startTime, TimeSpan endTime, bool isEndLine, string text)
            {
                AllSpans = spans;

                StartTime = startTime;
                EndTime = endTime;

                IsEndLine = isEndLine;
                Text = text;
            }

            public TimeSpan StartTime { get; }

            public TimeSpan EndTime { get; }

            public bool IsEndLine { get; }

            public IReadOnlyList<ILyricLineSpan> AllSpans { get; }

            public string Text { get; }

            public ILyricLineSpan? GetCurrentSpan(TimeSpan time)
            {
                return AllSpans.FirstOrDefault(c => c.StartTime <= time && c.EndTime > time);
            }

            public ILyricLineSpan? GetNextSpan(TimeSpan time)
            {
                return AllSpans.FirstOrDefault(c => c.StartTime > time);
            }

            public ILyricLineSpan? GetCurrentOrNextSpan(TimeSpan time)
            {
                return GetCurrentSpan(time) ?? GetNextSpan(time);
            }
        }

        private class ClassicLyricLineSpan : ILyricLineSpan
        {
            public ClassicLyricLineSpan(TimeSpan startTime, TimeSpan endTime, string text, int charIndex, int charLength, bool isEndSpan)
            {
                StartTime = startTime;
                EndTime = endTime;
                Text = text;
                CharacterIndex = charIndex;
                CharacterLength = charLength;
                IsEndSpan = isEndSpan;
            }

            public TimeSpan StartTime { get; }

            public TimeSpan EndTime { get; }

            public string Text { get; }

            public int CharacterIndex { get; }

            public int CharacterLength { get; }

            public bool IsEndSpan { get; }
        }
    }
}
