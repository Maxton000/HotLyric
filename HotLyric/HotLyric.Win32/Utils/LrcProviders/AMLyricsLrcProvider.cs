using HotLyric.Win32.Utils.LyricFiles;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Windows.Media.Control;

namespace HotLyric.Win32.Utils.LrcProviders
{
    /// <summary>
    /// AMLyrics 多源歌词信息源（新增信息源；HotLyric 原有的 NetEase / QQMusic 两个源保持原样）。
    ///
    /// 移植自 AMLyrics Windows 版（electron/lyric-provider.cjs、fetch-pipeline.cjs、song-info-provider.cjs、ttml-builder.cjs）：
    ///   1. 与 AMLyrics 相同的四源降级顺序：ncm（网易云）→ qq_music（QQ 音乐）→ kugou（酷狗）→ amll_ttml（AMLL 逐字库）；
    ///   2. 与 AMLyrics 相同的匹配规则：括号/标点规范化后歌名互相包含、候选歌手包含系统歌手、时长差 ≤ 2s；
    ///   3. 与 AMLyrics 相同的重试策略：每个源最多尝试 3 次，全部失败才切换下一个源；
    ///   4. 与 AMLyrics 相同的取数方式：
    ///        网易云  /api/search/get → /api/song/lyric?yv=-1（YRC + ytlrc / LRC + tlyric）
    ///        QQ音乐  client_search_cp → fcg_query_lyric_new（base64 LRC + trans）
    ///        酷狗    song_search_v2 → krcs/search → lyrics/download（base64 LRC）
    ///        AMLL    search-lyrics → raw-lyrics（TTML，含 x-translation 翻译）
    ///   5. 与 AMLyrics 的 SmtcBridge 相同的 Windows SMTC 读取方式：GlobalSystemMediaTransportControlsSessionManager，
    ///      优先网易云会话，读取 TimelineProperties 的时长作为匹配条件与 AMLL 时长校验。
    ///
    /// HotLyric 的经典歌词文档只消费「LRC 正文 + LRC 翻译」，因此本文件把各源结果统一整理为
    /// 行级 LRC 与按行对齐的翻译 LRC；网易云 YRC 与 AMLL TTML 由本文件内的解析器转换为行级 LRC。
    /// </summary>
    public class AMLyricsLrcProvider : ILrcProvider
    {
        public string Name => "AMLyrics";

        #region 常量

        /// <summary>与 AMLyrics ALL_SOURCES / 默认优先级一致</summary>
        private static readonly string[] SourceOrder = { "ncm", "qq_music", "kugou", "amll_ttml" };

        /// <summary>与 AMLyrics fetch-pipeline.cjs 的 MAX_ATTEMPTS_PER_SOURCE 一致</summary>
        private const int MaxAttemptsPerSource = 3;

        /// <summary>与 AMLyrics 每源/每请求 8s 超时一致</summary>
        private const int RequestTimeoutMs = 8000;

        private const int SearchLimit = 5;
        private const int TranslationToleranceMs = 1000;

        private const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36";

        private const string NcmReferer = "https://music.163.com";
        private const string NcmSearchUrl = "https://music.163.com/api/search/get";
        private const string NcmLyricUrl = "https://music.163.com/api/song/lyric";

        private const string QqReferer = "https://y.qq.com";
        private const string QqSearchUrl = "https://c.y.qq.com/soso/fcgi-bin/client_search_cp";
        private const string QqLyricUrl = "https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg";

        private const string KgReferer = "https://www.kugou.com/";
        private const string KgSearchUrl = "https://songsearch.kugou.com/song_search_v2";
        private const string KgLyricSearchUrl = "https://krcs.kugou.com/search";
        private const string KgLyricDownloadUrl = "https://lyrics.kugou.com/download";

        // 2026-12 起 lyrics.amzcd.top 已 307 迁到 api.amllhub.bikonoo.com：
        //   搜索  POST /api/v1/search-lyrics   （返回数组，条目含 id / title / artists / file）
        //   原文  GET  /api/v1/lyrics/raw-lyrics/{file}
        private const string AmllSearchUrl = "https://api.amllhub.bikonoo.com/api/v1/search-lyrics";
        private const string AmllRawBase = "https://api.amllhub.bikonoo.com/api/v1/lyrics/raw-lyrics";
        private const string AmllOrigin = "https://lyrics.amzcd.top";

        private static readonly Regex StripBracketsRegex = new Regex(
            @"\([^)]*\)|\[[^\]]*\]|\{[^}]*\}|（[^）]*）|【[^】]*】|《[^》]*》", RegexOptions.Compiled);
        private static readonly Regex StripPunctuationRegex = new Regex(
            @"[\s\-_&/.,，。、!！?？:：;；'""·‘’“”]", RegexOptions.Compiled);

        private static readonly Regex LrcTimeRegex = new Regex(
            @"^\[((?:\d+:)*\d+(?:\.\d+)?)\]", RegexOptions.Compiled);
        private static readonly Regex LrcTagRegex = new Regex(
            @"^\[[a-z]+:[^\]]+\]$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex MetaLineRegex = new Regex(
            @"^(作词|作曲|制作人|编曲)\s*[:：]", RegexOptions.Compiled);

        private static readonly Regex YrcLineHeadRegex = new Regex(@"^\[(\d+),(\d+)\]", RegexOptions.Compiled);
        private static readonly Regex YrcWordRegex = new Regex(@"^([\s\S]*?)\((\d+),(\d+),\d+\)", RegexOptions.Compiled);
        private static readonly Regex TtmlTimeAttrRegex = new Regex("(?:begin|end)=\"([^\"]+)\"", RegexOptions.Compiled);
        private static readonly Regex HtmlTagRegex = new Regex(@"<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex TrailingCloseParenRegex = new Regex(@"[）)](\s*)$", RegexOptions.Compiled);

        #endregion

        #region 待交付结果（GetIdAsync → GetByIdAsync）

        /// <summary>逐字歌词中的一个词/字及其起止时间（来自网易云 YRC 或 AMLL TTML）</summary>
        private sealed record LrcWord(long StartMs, long EndMs, string Text);

        private sealed record LrcLine(long TimeMs, string Text, IReadOnlyList<LrcWord>? Words = null);

        private sealed record SourceResult(string LrcContent, string? TranslationContent, string Source);

        private sealed record PendingResult(SourceResult Result, DateTime CreatedAt);

        private static readonly ConcurrentDictionary<string, PendingResult> Pending = new ConcurrentDictionary<string, PendingResult>();

        #endregion

        #region ILrcProvider

        public async Task<object?> GetIdAsync(string name, string? artists, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;

            var artist = artists ?? string.Empty;
            var durationMs = await TryGetSmtcDurationMsAsync(cancellationToken).ConfigureAwait(false);

            // 与 AMLyrics fetchCoverAndLyrics 相同：按源顺序依次尝试，每个源最多 3 次，命中即返回
            foreach (var source in SourceOrder)
            {
                for (int attempt = 1; attempt <= MaxAttemptsPerSource; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    SourceResult? result = null;
                    try
                    {
                        result = source switch
                        {
                            "ncm" => await FetchNcmAsync(name, artist, durationMs, cancellationToken).ConfigureAwait(false),
                            "qq_music" => await FetchQqAsync(name, artist, durationMs, cancellationToken).ConfigureAwait(false),
                            "kugou" => await FetchKugouAsync(name, artist, durationMs, cancellationToken).ConfigureAwait(false),
                            "amll_ttml" => await FetchAmllTtmlAsync(name, artist, durationMs, cancellationToken).ConfigureAwait(false),
                            _ => null
                        };
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        HotLyric.Win32.Utils.LogHelper.LogError(ex);
                    }

                    if (result != null && result.LrcContent.Length > 0)
                    {
                        var key = Guid.NewGuid().ToString("N");
                        PrunePending();
                        Pending[key] = new PendingResult(result, DateTime.UtcNow);
                        return key;
                    }
                }
            }

            return null;
        }

        public Task<Lyric?> GetByIdAsync(string songName, string? artists, object id, CancellationToken cancellationToken)
        {
            if (id is string key && Pending.TryRemove(key, out var pending))
            {
                var result = pending.Result;
                var lyric = Lyric.CreateClassicLyric(result.LrcContent, result.TranslationContent, songName, artists);
                return Task.FromResult(lyric);
            }
            return Task.FromResult<Lyric?>(null);
        }

        private static void PrunePending()
        {
            var now = DateTime.UtcNow;
            foreach (var pair in Pending)
            {
                if ((now - pair.Value.CreatedAt).TotalMinutes > 2)
                {
                    Pending.TryRemove(pair.Key, out _);
                }
            }
        }

        #endregion

        #region Windows SMTC 时长（与 AMLyrics SmtcBridge 选会话方式一致）

        /// <summary>
        /// 读取当前 Windows SMTC 会话的时长（毫秒）。读取失败返回 0（此时匹配规则跳过时长校验，与 AMLyrics duration<=0 行为一致）。
        /// 会话选择顺序与 AMLyrics SmtcBridge.SelectSession 相同：网易云优先（并优先正在播放）→ 当前且正在播放 → 任一正在播放 → 当前 → 第一个。
        /// </summary>
        private static async Task<long> TryGetSmtcDurationMsAsync(CancellationToken cancellationToken)
        {
            try
            {
                var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(cancellationToken).ConfigureAwait(false);
                var session = SelectSmtcSession(manager);
                if (session == null) return 0;

                var timeline = session.GetTimelineProperties();
                if (timeline == null) return 0;

                var start = timeline.StartTime;
                var position = timeline.Position;
                var end = timeline.EndTime;
                var duration = (end - start).TotalMilliseconds;
                if (duration <= 0)
                {
                    // 个别播放器只给出 Position，没有 EndTime：用 position + 剩余未知不猜，直接 0
                    return 0;
                }
                return (long)Math.Max(0, duration);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return 0;
            }
        }

        private static GlobalSystemMediaTransportControlsSession? SelectSmtcSession(GlobalSystemMediaTransportControlsSessionManager manager)
        {
            IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions;
            try
            {
                sessions = manager.GetSessions();
            }
            catch
            {
                return null;
            }
            if (sessions == null || sessions.Count == 0) return null;

            // 优先网易云音乐（与 AMLyrics SmtcBridge 一致：云音乐会话优先，再按是否正在播放排序）
            var preferred = sessions
                .Where(s => IsNetEase(s.SourceAppUserModelId))
                .OrderByDescending(s => IsSmtcPlaying(s) ? 1 : 0)
                .FirstOrDefault();
            if (preferred != null) return preferred;

            var current = manager.GetCurrentSession();
            if (current != null && IsSmtcPlaying(current)) return current;

            var playing = sessions.FirstOrDefault(IsSmtcPlaying);
            if (playing != null) return playing;

            return current ?? sessions[0];
        }

        private static bool IsNetEase(string? appId)
        {
            if (string.IsNullOrWhiteSpace(appId)) return false;
            var s = appId.ToLowerInvariant();
            return s.Contains("cloudmusic") || s.Contains("netease") || s.Contains("网易云");
        }

        private static bool IsSmtcPlaying(GlobalSystemMediaTransportControlsSession session)
        {
            try
            {
                var info = session.GetPlaybackInfo();
                return info != null && info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            }
            catch
            {
                return false;
            }
        }

        #endregion

        #region 匹配规则（逐条移植自 AMLyrics lyric-provider.cjs）

        private static string NormalizeMatchText(string? text)
        {
            var s = StripBracketsRegex.Replace(text ?? string.Empty, string.Empty).ToLowerInvariant();
            return StripPunctuationRegex.Replace(s, string.Empty);
        }

        private static bool IsTextMatch(string? a, string? b)
        {
            var na = NormalizeMatchText(a);
            var nb = NormalizeMatchText(b);
            if (na.Length == 0 || nb.Length == 0) return true;
            return na.Contains(nb, StringComparison.Ordinal) || nb.Contains(na, StringComparison.Ordinal);
        }

        private static bool IsArtistMatch(string? sysArtist, string? candArtist)
        {
            var na = NormalizeMatchText(sysArtist);
            var nb = NormalizeMatchText(candArtist);
            if (na.Length == 0 || nb.Length == 0) return true;
            return nb.Contains(na, StringComparison.Ordinal);
        }

        private static bool IsSongMatch(string? sysTitle, string? sysArtist, long sysDurationMs, string? candTitle, string? candArtist, long candDurationMs)
        {
            if (sysDurationMs > 0 && candDurationMs > 0 && Math.Abs(candDurationMs - sysDurationMs) > 2000) return false;
            if (!string.IsNullOrEmpty(candTitle) && !IsTextMatch(sysTitle, candTitle)) return false;
            if (!string.IsNullOrEmpty(candArtist) && !IsArtistMatch(sysArtist, candArtist)) return false;
            return true;
        }

        #endregion

        #region HTTP

        private static async Task<string?> HttpGetAsync(string url, string? referer, string? userAgent, CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(RequestTimeoutMs);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrEmpty(referer) && Uri.TryCreate(referer, UriKind.Absolute, out var refererUri))
                {
                    request.Headers.Referrer = refererUri;
                }
                request.Headers.TryAddWithoutValidation("User-Agent", userAgent ?? DefaultUserAgent);

                // 与 HotLyric 既有 LrcProviderHelper 相同：经 HttpClientManager 创建（遵循应用的代理设置）
                var client = HttpClientManager.CreateClient();
                using var response = await client.SendAsync(request, cts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;
                return await response.Content.ReadAsStringAsync().WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private static async Task<string?> HttpPostJsonAsync(string url, string jsonBody, string? referer, string? origin, CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(RequestTimeoutMs);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                if (!string.IsNullOrEmpty(referer) && Uri.TryCreate(referer, UriKind.Absolute, out var refererUri))
                {
                    request.Headers.Referrer = refererUri;
                }
                if (!string.IsNullOrEmpty(origin))
                {
                    request.Headers.TryAddWithoutValidation("Origin", origin);
                }
                request.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);

                var client = HttpClientManager.CreateClient();
                using var response = await client.SendAsync(request, cts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return null;
                return await response.Content.ReadAsStringAsync().WaitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private static JToken? ParseJson(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            try
            {
                return JToken.Parse(text.Trim());
            }
            catch
            {
                return null;
            }
        }

        private static async Task<JToken?> GetJsonAsync(string url, string? referer, string? userAgent, CancellationToken cancellationToken)
        {
            return ParseJson(await HttpGetAsync(url, referer, userAgent, cancellationToken).ConfigureAwait(false));
        }

        private static JToken? Prop(JToken? token, string name)
        {
            if (token is JObject obj && obj.TryGetValue(name, out var value)) return value;
            return null;
        }

        private static string ToStr(JToken? token)
        {
            if (token == null) return string.Empty;
            if (token.Type == JTokenType.String) return token.Value<string>() ?? string.Empty;
            if (token.Type == JTokenType.Null || token.Type == JTokenType.Undefined) return string.Empty;
            return token.ToString();
        }

        private static long ToLong(JToken? token)
        {
            if (token == null) return 0;
            switch (token.Type)
            {
                case JTokenType.Integer: return token.Value<long>();
                case JTokenType.Float: return (long)token.Value<double>();
                case JTokenType.String:
                    return long.TryParse(token.Value<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
                default: return 0;
            }
        }

        private static string JoinArtistNames(JArray? artists)
        {
            if (artists == null) return string.Empty;
            return string.Join("/", artists
                .Select(a => a is JObject o ? ToStr(Prop(o, "name")) : ToStr(a))
                .Where(n => !string.IsNullOrEmpty(n)));
        }

        private static string DecodeBase64(string? base64)
        {
            if (string.IsNullOrWhiteSpace(base64)) return string.Empty;
            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(base64.Trim()));
            }
            catch
            {
                return string.Empty;
            }
        }

        #endregion

        #region 各歌词源（逐条移植自 AMLyrics lyric-provider.cjs）

        /// <summary>网易云：search → id → /api/song/lyric?yv=-1 → 逐字 YRC + ytlrc（优先）或 LRC + tlyric</summary>
        private static async Task<SourceResult?> FetchNcmAsync(string title, string artist, long durationMs, CancellationToken cancellationToken)
        {
            try
            {
                var query = $"{title} {artist}".Trim();
                var url = $"{NcmSearchUrl}?s={Uri.EscapeDataString(query)}&type=1&offset=0&limit={SearchLimit}";
                var search = await GetJsonAsync(url, NcmReferer, null, cancellationToken).ConfigureAwait(false);
                var songs = Prop(Prop(search, "result"), "songs") as JArray;
                if (songs == null || songs.Count == 0) return null;

                long songId = 0;
                foreach (var song in songs.OfType<JObject>())
                {
                    var candTitle = ToStr(Prop(song, "name"));
                    var candArtist = JoinArtistNames(Prop(song, "artists") as JArray);
                    var candDuration = ToLong(Prop(song, "duration"));
                    if (!IsSongMatch(title, artist, durationMs, candTitle, candArtist, candDuration)) continue;

                    var id = ToLong(Prop(song, "id"));
                    if (id > 0)
                    {
                        songId = id;
                        break;
                    }
                }
                if (songId <= 0) return null;

                // yv=-1 才返回 yrc / ytlrc 字段（与 AMLyrics 一致）
                var lyricUrl = $"{NcmLyricUrl}?id={songId}&lv=-1&kv=-1&tv=-1&yv=-1";
                var resp = await GetJsonAsync(lyricUrl, NcmReferer, null, cancellationToken).ConfigureAwait(false);
                if (resp == null) return null;

                var yrc = ToStr(Prop(Prop(resp, "yrc"), "lyric"));
                var ytlrc = ToStr(Prop(Prop(resp, "ytlrc"), "lyric"));
                if (yrc.Length > 0 && !yrc.Contains("暂无歌词"))
                {
                    var yrcLines = ParseYrc(yrc);
                    if (yrcLines.Count > 0)
                    {
                        return BuildResult(yrcLines, ParseLrc(ytlrc), "ncm");
                    }
                }

                var lrc = ToStr(Prop(Prop(resp, "lrc"), "lyric"));
                if (lrc.Length > 0 && !lrc.Contains("暂无歌词"))
                {
                    var tlyric = ToStr(Prop(Prop(resp, "tlyric"), "lyric"));
                    return BuildResult(ParseLrc(lrc), ParseLrc(tlyric), "ncm");
                }
                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                HotLyric.Win32.Utils.LogHelper.LogError(ex);
                return null;
            }
        }

        /// <summary>QQ 音乐：search → songmid → fcg_query_lyric_new（base64 LRC + base64 翻译）</summary>
        private static async Task<SourceResult?> FetchQqAsync(string title, string artist, long durationMs, CancellationToken cancellationToken)
        {
            try
            {
                var query = $"{title} {artist}".Trim();
                var searchUrl = $"{QqSearchUrl}?w={Uri.EscapeDataString(query)}&format=json&n={SearchLimit}&cr=1";
                var search = await GetJsonAsync(searchUrl, QqReferer, null, cancellationToken).ConfigureAwait(false);
                var list = Prop(Prop(Prop(search, "data"), "song"), "list") as JArray;
                if (list == null || list.Count == 0) return null;

                var songmid = string.Empty;
                foreach (var item in list.OfType<JObject>())
                {
                    var candTitle = ToStr(Prop(item, "songname"));
                    var candArtist = JoinArtistNames(Prop(item, "singer") as JArray);
                    var interval = ToLong(Prop(item, "interval"));
                    var candDuration = interval > 0 ? interval * 1000 : 0;
                    if (!IsSongMatch(title, artist, durationMs, candTitle, candArtist, candDuration)) continue;

                    var mid = ToStr(Prop(item, "songmid"));
                    if (!string.IsNullOrEmpty(mid))
                    {
                        songmid = mid;
                        break;
                    }
                }
                if (string.IsNullOrEmpty(songmid)) return null;

                var lyricUrl = $"{QqLyricUrl}?songmid={Uri.EscapeDataString(songmid)}&format=json&nobase64=0";
                var resp = await GetJsonAsync(lyricUrl, QqReferer, null, cancellationToken).ConfigureAwait(false);
                if (resp == null) return null;
                if (ToLong(Prop(resp, "retcode")) != 0) return null;

                var decoded = System.Net.WebUtility.HtmlDecode(DecodeBase64(ToStr(Prop(resp, "lyric"))));
                if (string.IsNullOrWhiteSpace(decoded)) return null;

                var transText = System.Net.WebUtility.HtmlDecode(DecodeBase64(ToStr(Prop(resp, "trans"))));
                return BuildResult(ParseLrc(decoded), ParseLrc(transText), "qq_music");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                HotLyric.Win32.Utils.LogHelper.LogError(ex);
                return null;
            }
        }

        /// <summary>酷狗：song_search_v2 → FileHash → krcs/search → lyrics/download（base64 LRC）</summary>
        private static async Task<SourceResult?> FetchKugouAsync(string title, string artist, long durationMs, CancellationToken cancellationToken)
        {
            try
            {
                var query = $"{title} {artist}".Trim();
                var searchUrl = $"{KgSearchUrl}?keyword={Uri.EscapeDataString(query)}&page=1&pagesize={SearchLimit}&platform=WebFilter";
                var search = await GetJsonAsync(searchUrl, KgReferer, null, cancellationToken).ConfigureAwait(false);
                var list = Prop(Prop(search, "data"), "lists") as JArray;
                if (list == null || list.Count == 0) return null;

                JObject? song = null;
                foreach (var item in list.OfType<JObject>())
                {
                    var candTitle = HtmlTagRegex.Replace(ToStr(Prop(item, "SongName")), string.Empty);
                    var candArtist = ToStr(Prop(item, "SingerName"));
                    var seconds = ToLong(Prop(item, "Duration"));
                    var candDuration = seconds > 0 ? seconds * 1000 : 0;
                    if (!IsSongMatch(title, artist, durationMs, candTitle, candArtist, candDuration)) continue;

                    if (!string.IsNullOrEmpty(ToStr(Prop(item, "FileHash"))))
                    {
                        song = item;
                        break;
                    }
                }
                if (song == null) return null;

                var duration = ToLong(Prop(song, "Duration")) * 1000;
                var fileHash = ToStr(Prop(song, "FileHash"));
                var lyricSearchUrl = $"{KgLyricSearchUrl}?ver=1&man=yes&client=mobi&keyword=&duration={duration}&hash={Uri.EscapeDataString(fileHash)}";
                var lyricSearch = await GetJsonAsync(lyricSearchUrl, KgReferer, null, cancellationToken).ConfigureAwait(false);
                var candidate = (Prop(lyricSearch, "candidates") as JArray)?.OfType<JObject>().FirstOrDefault();
                if (candidate == null) return null;

                var id = ToStr(Prop(candidate, "id"));
                var accessKey = ToStr(Prop(candidate, "accesskey"));
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(accessKey)) return null;

                var downloadUrl = $"{KgLyricDownloadUrl}?ver=1&client=pc&id={Uri.EscapeDataString(id)}&accesskey={Uri.EscapeDataString(accessKey)}&fmt=lrc&charset=utf8";
                var resp = await GetJsonAsync(downloadUrl, KgReferer, null, cancellationToken).ConfigureAwait(false);
                var content = DecodeBase64(ToStr(Prop(resp, "content")));
                if (string.IsNullOrWhiteSpace(content)) return null;

                return BuildResult(ParseLrc(content), null, "kugou");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                HotLyric.Win32.Utils.LogHelper.LogError(ex);
                return null;
            }
        }

        /// <summary>AMLL 逐字库：search-lyrics → raw-lyrics TTML → 解析出主歌词行 + x-translation 翻译行</summary>
        private static async Task<SourceResult?> FetchAmllTtmlAsync(string title, string artist, long durationMs, CancellationToken cancellationToken)
        {
            try
            {
                var body = new JObject
                {
                    ["query"] = title,
                    ["type"] = "all"
                }.ToString(Formatting.None);

                var searchText = await HttpPostJsonAsync(AmllSearchUrl, body, AmllOrigin, AmllOrigin, cancellationToken).ConfigureAwait(false);
                var items = ParseJson(searchText) as JArray;
                if (items == null || items.Count == 0) return null;

                foreach (var entry in items.OfType<JObject>())
                {
                    var candTitle = ToStr(Prop(entry, "title"));
                    var candArtist = Prop(entry, "artists") is JArray arr ? JoinArtistNames(arr) : ToStr(Prop(entry, "artist"));
                    if (!IsTextMatch(title, candTitle) || !IsArtistMatch(artist, candArtist)) continue;

                    // 新接口条目给出 file（TTML 文件名），旧接口使用 id：优先 file，回退 id
                    var key = ToStr(Prop(entry, "file"));
                    if (string.IsNullOrEmpty(key)) key = ToStr(Prop(entry, "id"));
                    if (string.IsNullOrEmpty(key)) continue;

                    var ttml = await HttpGetAsync($"{AmllRawBase}/{Uri.EscapeDataString(key)}", null, null, cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(ttml)) continue;

                    return ParseTtml(ttml, durationMs);
                }
                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                HotLyric.Win32.Utils.LogHelper.LogError(ex);
                return null;
            }
        }

        /// <summary>与 AMLyrics fetchAmllTtml 的时长校验一致：歌词最大时间戳超过系统时长 + 2s 视为音源不一致，跳过</summary>
        private static bool IsTtmlDurationCompatible(string ttml, long durationMs)
        {
            if (durationMs <= 0) return true;
            long? max = null;
            foreach (Match match in TtmlTimeAttrRegex.Matches(ttml))
            {
                var ms = ParseTtmlTimeToMs(match.Groups[1].Value);
                if (ms.HasValue && (!max.HasValue || ms.Value > max.Value)) max = ms;
            }
            if (!max.HasValue) return true;
            return max.Value <= durationMs + 2000;
        }

        #endregion

        #region LRC / YRC / TTML 解析

        private static long ParseLrcTimeToMs(string time)
        {
            var totalSeconds = 0.0;
            foreach (var part in time.Split(':'))
            {
                if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return -1;
                totalSeconds = totalSeconds * 60 + value;
            }
            return (long)Math.Round(totalSeconds * 1000);
        }

        private static List<LrcLine> ParseLrc(string? text)
        {
            var result = new List<LrcLine>();
            if (string.IsNullOrEmpty(text)) return result;

            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || LrcTagRegex.IsMatch(line)) continue;

                var times = new List<long>();
                while (true)
                {
                    var match = LrcTimeRegex.Match(line);
                    if (!match.Success) break;
                    var timeMs = ParseLrcTimeToMs(match.Groups[1].Value);
                    if (timeMs < 0) break;
                    times.Add(timeMs);
                    line = line.Substring(match.Length);
                }
                if (times.Count == 0) continue;

                var textPart = line.Trim();
                if (textPart.Length == 0) continue;

                foreach (var timeMs in times) result.Add(new LrcLine(timeMs, textPart));
            }
            result.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
            return result;
        }

        /// <summary>网易云 YRC 逐字 → 行级 LRC 行（解析逻辑移植自 AMLyrics ttml-builder.cjs 的 parseYrc）</summary>
        private static List<LrcLine> ParseYrc(string? yrc)
        {
            var result = new List<LrcLine>();
            if (string.IsNullOrEmpty(yrc)) return result;

            foreach (var raw in yrc.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;

                var head = YrcLineHeadRegex.Match(line);
                if (!head.Success) continue;
                if (!long.TryParse(head.Groups[1].Value, out var startMs)) continue;

                var rest = line.Substring(head.Length).Trim();
                var words = new List<LrcWord>();
                long pendingStart = -1;
                long pendingEnd = -1;

                while (true)
                {
                    var match = YrcWordRegex.Match(rest);
                    if (!match.Success) break;

                    var wordText = match.Groups[1].Value;
                    if (wordText.Length > 0 && pendingStart != -1)
                    {
                        words.Add(new LrcWord(pendingStart, pendingEnd, wordText));
                    }
                    if (!long.TryParse(match.Groups[2].Value, out pendingStart)) pendingStart = -1;
                    var wordDuration = long.TryParse(match.Groups[3].Value, out var dur) ? dur : 0;
                    pendingEnd = pendingStart + wordDuration;
                    rest = rest.Substring(match.Length);
                }
                if (pendingStart != -1 && rest.Length > 0)
                {
                    words.Add(new LrcWord(pendingStart, pendingEnd, rest));
                }
                if (words.Count == 0) continue;

                // 首尾成对括号剥离（与 AMLyrics parseYrc 一致）
                var first = words[0].Text;
                var last = words[words.Count - 1].Text;
                if (first.Length > 0 && last.Length > 0
                    && (first.StartsWith("（", StringComparison.Ordinal) || first.StartsWith("(", StringComparison.Ordinal))
                    && (last.EndsWith("）", StringComparison.Ordinal) || last.EndsWith(")", StringComparison.Ordinal)))
                {
                    words[0] = words[0] with { Text = first.Substring(1) };
                    words[words.Count - 1] = words[words.Count - 1] with { Text = TrailingCloseParenRegex.Replace(last, "$1") };
                }

                words = TrimWordWhitespace(words);

                var text = string.Concat(words.Select(w => w.Text));
                if (text.Length == 0) continue;

                result.Add(new LrcLine(startMs, text, words));
            }
            return result;
        }

        /// <summary>去掉首词前导空白与末词尾随空白（与旧实现 line.Text.Trim() 保持一致），并规范化每个词的时间</summary>
        private static List<LrcWord> TrimWordWhitespace(List<LrcWord> words)
        {
            if (words.Count == 0) return words;

            var first = words[0];
            var firstTrimmed = first.Text.TrimStart();
            if (firstTrimmed.Length != first.Text.Length)
            {
                words[0] = first with { Text = firstTrimmed };
            }

            var last = words[words.Count - 1];
            var lastTrimmed = last.Text.TrimEnd();
            if (lastTrimmed.Length != last.Text.Length)
            {
                words[words.Count - 1] = last with { Text = lastTrimmed };
            }

            var list = new List<LrcWord>(words.Count);
            long lastEnd = 0;
            foreach (var word in words)
            {
                if (word.Text.Length == 0) continue;
                var start = Math.Max(0, word.StartMs);
                var end = Math.Max(start, word.EndMs);
                if (start < lastEnd) start = lastEnd; // 保证时间单调
                start = Math.Max(start, 0);
                end = Math.Max(end, start);
                lastEnd = end;
                list.Add(new LrcWord(start, end, word.Text));
            }
            return list;
        }

        private static long? ParseTtmlTimeToMs(string? time)
        {
            if (string.IsNullOrWhiteSpace(time)) return null;
            var parts = time.Trim().Split(':');
            if (parts.Length > 3) return null;

            double h = 0, m = 0, s = 0;
            if (!double.TryParse(parts[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out s)) return null;
            if (parts.Length >= 2 && !double.TryParse(parts[^2], NumberStyles.Float, CultureInfo.InvariantCulture, out m)) return null;
            if (parts.Length >= 3 && !double.TryParse(parts[^3], NumberStyles.Float, CultureInfo.InvariantCulture, out h)) return null;

            return (long)Math.Round((h * 3600 + m * 60 + s) * 1000);
        }

        private static string? GetRole(XElement? element)
        {
            return element?.Attributes().FirstOrDefault(a => a.Name.LocalName == "role")?.Value;
        }

        private static string? FindEnclosingRole(XElement? element, XElement stopAt)
        {
            for (var e = element; e != null && e != stopAt; e = e.Parent)
            {
                var role = GetRole(e);
                if (!string.IsNullOrEmpty(role)) return role;
            }
            return null;
        }

        /// <summary>AMLL TTML → 主歌词行 + 翻译行（x-translation）</summary>
        private static SourceResult? ParseTtml(string ttml, long durationMs)
        {
            if (!IsTtmlDurationCompatible(ttml, durationMs)) return null;

            XDocument doc;
            try
            {
                doc = XDocument.Parse(ttml);
            }
            catch
            {
                return null;
            }

            var mainLines = new List<LrcLine>();
            var transLines = new List<LrcLine>();

            foreach (var p in doc.Descendants().Where(e => e.Name.LocalName == "p"))
            {
                var begin = ParseTtmlTimeToMs(p.Attributes().FirstOrDefault(a => a.Name.LocalName == "begin")?.Value);
                if (!begin.HasValue) continue;

                // 主歌词逐字时间：取 p 内带 begin/end 的主歌词 span（跳过 x-translation / x-roman / x-bg）
                var words = new List<LrcWord>();
                foreach (var span in p.Descendants().Where(e => e.Name.LocalName == "span"))
                {
                    var spanRole = FindEnclosingRole(span, p);
                    if (string.Equals(spanRole, "x-translation", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(spanRole, "x-roman", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(spanRole, "x-bg", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var spanBegin = ParseTtmlTimeToMs(span.Attributes().FirstOrDefault(a => a.Name.LocalName == "begin")?.Value);
                    if (!spanBegin.HasValue) continue;
                    var spanEnd = ParseTtmlTimeToMs(span.Attributes().FirstOrDefault(a => a.Name.LocalName == "end")?.Value);

                    var wordSb = new StringBuilder();
                    foreach (var textNode in span.DescendantNodes().OfType<XText>())
                    {
                        var role = FindEnclosingRole(textNode.Parent as XElement, p);
                        if (string.Equals(role, "x-translation", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(role, "x-roman", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(role, "x-bg", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        wordSb.Append(textNode.Value);
                    }
                    if (wordSb.Length == 0) continue;

                    words.Add(new LrcWord(spanBegin.Value, spanEnd ?? spanBegin.Value, wordSb.ToString()));
                }
                words = TrimWordWhitespace(words);

                string lineText;
                if (words.Count > 0)
                {
                    lineText = string.Concat(words.Select(w => w.Text));
                }
                else
                {
                    // 回退：p 内的文本节点，跳过 x-translation / x-roman / x-bg 内的文本
                    var sb = new StringBuilder();
                    foreach (var textNode in p.DescendantNodes().OfType<XText>())
                    {
                        var role = FindEnclosingRole(textNode.Parent as XElement, p);
                        if (string.Equals(role, "x-translation", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(role, "x-roman", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(role, "x-bg", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        sb.Append(textNode.Value);
                    }
                    lineText = sb.ToString().Trim();
                }
                if (lineText.Length == 0) continue;

                mainLines.Add(new LrcLine(begin.Value, lineText, words.Count > 0 ? words : null));

                // 翻译：取首个非空 x-translation；若有多个语种，优先中文
                var translation = string.Empty;
                foreach (var el in p.Descendants())
                {
                    if (!string.Equals(GetRole(el), "x-translation", StringComparison.OrdinalIgnoreCase)) continue;
                    if (FindEnclosingRole(el.Parent, p) is string parentRole && string.Equals(parentRole, "x-bg", StringComparison.OrdinalIgnoreCase)) continue;

                    var text = el.Value.Trim();
                    if (text.Length == 0) continue;

                    var lang = el.Attributes().FirstOrDefault(a => a.Name.LocalName == "lang")?.Value ?? string.Empty;
                    if (translation.Length == 0 || lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                    {
                        translation = text;
                        if (lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) break;
                    }
                }
                if (translation.Length > 0)
                {
                    transLines.Add(new LrcLine(begin.Value, translation));
                }
            }

            if (mainLines.Count == 0) return null;
            return BuildResult(mainLines, transLines, "amll_ttml");
        }

        private static string FormatLrcTime(long ms)
        {
            if (ms < 0) ms = 0;
            var minutes = ms / 60000;
            var seconds = (ms / 1000) % 60;
            var millis = ms % 1000;
            return $"[{minutes:00}:{seconds:00}.{millis:000}]";
        }

        /// <summary>逐字时间标签：与 Enhanced LRC 一致的 &lt;mm:ss.fff&gt; 形式（&lt;TagTime&gt;Text 表示从该时刻开始唱这段 Text）</summary>
        private static string FormatEnhancedTag(long ms)
        {
            if (ms < 0) ms = 0;
            var minutes = ms / 60000;
            var seconds = (ms / 1000) % 60;
            var millis = ms % 1000;
            return $"<{minutes:00}:{seconds:00}.{millis:000}>";
        }

        /// <summary>翻译匹配：时间戳精确相等优先，其次 |Δ| ≤ 1s 内取最近邻（与 AMLyrics matchTranslation 一致）</summary>
        private static string MatchTranslation(List<LrcLine>? translations, long timeMs)
        {
            if (translations == null || translations.Count == 0) return string.Empty;
            var bestIndex = -1;
            var bestDelta = long.MaxValue;
            for (int i = 0; i < translations.Count; i++)
            {
                var delta = Math.Abs(translations[i].TimeMs - timeMs);
                if (delta == 0) return translations[i].Text;
                if (delta <= TranslationToleranceMs && delta < bestDelta)
                {
                    bestDelta = delta;
                    bestIndex = i;
                }
            }
            return bestIndex >= 0 ? translations[bestIndex].Text : string.Empty;
        }

        /// <summary>把行级歌词与翻译整理成 HotLyric 可消费的 LRC 正文 + 逐行对齐的翻译 LRC</summary>
        private static SourceResult? BuildResult(List<LrcLine> lines, List<LrcLine>? translations, string source)
        {
            // 与 AMLyrics ttml-builder 一致：过滤「作词/作曲/制作人/编曲」元信息行
            var filtered = lines.Where(l => !MetaLineRegex.IsMatch(l.Text)).ToList();
            if (filtered.Count == 0) return null;

            var lrc = new StringBuilder();
            var trans = new StringBuilder();
            var hasTranslation = false;

            foreach (var line in filtered)
            {
                lrc.Append(FormatLrcTime(line.TimeMs));
                if (line.Words != null && line.Words.Count > 0)
                {
                    // 逐字歌词：保留每个词/字的起止时间，形如
                    //   [00:17.780]<00:17.780>真夏<00:18.400>の<00:18.700>太陽<00:19.900>
                    // 词尾时间早于下一词开始时，用空文本的结束标签把当前词在该时刻收尾（停顿间隙不会被匀速填满）。
                    for (int i = 0; i < line.Words.Count; i++)
                    {
                        var word = line.Words[i];
                        lrc.Append(FormatEnhancedTag(word.StartMs)).Append(word.Text);

                        var nextStart = i + 1 < line.Words.Count ? line.Words[i + 1].StartMs : long.MaxValue;
                        if (word.EndMs > word.StartMs && (nextStart == long.MaxValue || word.EndMs < nextStart - 5))
                        {
                            lrc.Append(FormatEnhancedTag(word.EndMs));
                        }
                    }
                }
                else
                {
                    lrc.Append(line.Text);
                }
                lrc.Append('\n');

                var translation = MatchTranslation(translations, line.TimeMs);
                if (translation.Length > 0)
                {
                    trans.Append(FormatLrcTime(line.TimeMs)).Append(translation).Append('\n');
                    hasTranslation = true;
                }
            }

            return new SourceResult(
                lrc.ToString().TrimEnd('\n'),
                hasTranslation ? trans.ToString().TrimEnd('\n') : null,
                source);
        }

        #endregion
    }
}
