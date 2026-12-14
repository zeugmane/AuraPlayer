using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AuraPlayer.Engine;

public sealed record QualityOption(
    string Id,
    string Label,
    int Height,
    double Fps,
    string Codec,
    string? VideoUrl,
    string? AudioUrl,
    long? MpvVideoTrackId = null,
    bool IsAudioOnly = false);

public sealed record ResolvedStream(
    string VideoUrl,
    string? AudioUrl,
    string? Title,
    string SourceTag,
    string? Referer,
    string? UserAgent,
    Dictionary<string, string> HttpHeaders,
    List<string> SubtitleUrls,
    List<QualityOption>? Qualities = null,
    string? SelectedQualityId = null);

public sealed class StreamResolver
{
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly HttpClient Http = CreateHttpClient();

    private static readonly string[] DirectMediaExtensions =
    [
        ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".flv", ".ts", ".m2ts",
        ".m3u8", ".m3u", ".mpd", ".mp3", ".aac", ".flac", ".ogg", ".opus", ".wav"
    ];

    private static readonly Regex DirectUrlRegex = new(
        @"https?:\\?/\\?/[^\s""'<>\\]+?\.(?:m3u8|mpd|mp4|webm|mkv|mov)(?:\?[^\s""'<>\\]*)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EscapedUrlRegex = new(
        @"https?:\\/\\/[^\s""'<>]+?\.(?:m3u8|mpd|mp4|webm)(?:\\?[^\s""'<>]*)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VideoTagSrcRegex = new(
        @"<(?:video|source)[^>]+?\bsrc\s*=\s*[""']([^""']+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MetaVideoRegex = new(
        @"<meta[^>]+?(?:property|name)\s*=\s*[""'](?:og:video(?::secure_url|:url)?|twitter:player:stream)[""'][^>]+?\bcontent\s*=\s*[""']([^""']+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex IframeSrcRegex = new(
        @"<iframe[^>]+?\b(?:src|data-src|data-lazy-src|data-litespeed-src)\s*=\s*[""']([^""']+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex JsPackedRegex = new(
        @"eval\(function\(p,a,c,k,e,[dr]\)\{.*?\}\('(.*?)',\s*(\d+),\s*(\d+),\s*'([^']+)'\.split\('\|'\)",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex FilePropertyRegex = new(
        @"(?:file|src|source|hls|streamUrl|videoUrl)\s*[:=]\s*[""'](https?://[^""']+\.(?:m3u8|mpd|mp4|webm)[^""']*)[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Base64UrlRegex = new(
        @"atob\(\s*[""']([A-Za-z0-9+/=]{24,})[""']\s*\)",
        RegexOptions.Compiled);

    private static readonly Regex TitleTagRegex = new(
        @"<title[^>]*>(.*?)</title>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            MaxAutomaticRedirections = 8
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(DefaultUserAgent);
        return client;
    }

    public static bool IsWebUrl(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return false;
        var trimmed = input.Trim().Trim('"');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme is "http" or "https" or "rtmp" or "rtsp" or "mms" or "mmsh";
    }

    public static string NormalizeUrl(string input)
    {
        var trimmed = input.Trim().Trim('"');
        if (!trimmed.Contains("://", StringComparison.Ordinal) &&
            (trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("youtu.be/", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("youtube.com/", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("x.com/", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("twitter.com/", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("twitch.tv/", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("vimeo.com/", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("instagram.com/", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("tiktok.com/", StringComparison.OrdinalIgnoreCase)))
        {
            return "https://" + trimmed;
        }
        return trimmed;
    }

    /// <summary>
    /// Resolves ANY link (YouTube, social media, direct video/HLS, or arbitrary webpage with embedded video)
    /// into a playable media stream with headers and metadata.
    /// </summary>
    public async Task<ResolvedStream> ResolveAsync(
        string rawUrl,
        string ytdlFormat,
        string? cookiesFromBrowser,
        Action<string>? onStatus,
        CancellationToken ct = default)
    {
        var url = NormalizeUrl(rawUrl);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new ArgumentException("Geçersiz URL biçimi.");

        // Stage 1: Direct media URL or RTMP/RTSP stream
        if (uri.Scheme is "rtmp" or "rtsp" or "mms" or "mmsh" || LooksLikeDirectMedia(uri))
        {
            onStatus?.Invoke("Doğrudan akış bağlanıyor...");
            return new ResolvedStream(
                VideoUrl: url,
                AudioUrl: null,
                Title: ExtractFilenameTitle(uri),
                SourceTag: uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ? "HLS" : "Ağ Akışı",
                Referer: null,
                UserAgent: DefaultUserAgent,
                HttpHeaders: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                SubtitleUrls: []);
        }

        // Quick HEAD check for direct video/HLS streams without file extension (e.g. CDN signed URLs)
        var headMedia = await TryProbeDirectContentTypeAsync(url, ct);
        if (headMedia != null)
        {
            onStatus?.Invoke("Doğrudan video akışı bulundu...");
            return headMedia;
        }

        // Stage 2: yt-dlp Universal Extractor (YouTube, Twitch, X, TikTok, Instagram, Vimeo, 1800+ sites & generic HTML5)
        string hostLabel = GetFriendlyHostName(uri);
        onStatus?.Invoke($"{hostLabel} videosu çözülüyor...");

        string? ytdlpError = null;
        var ytdlpResult = await TryResolveWithYtDlpAsync(url, ytdlFormat, cookiesFromBrowser, ct, err => ytdlpError = err);
        if (ytdlpResult != null)
        {
            return ytdlpResult;
        }

        // Stage 3: Deep Webpage & Embedded Iframe Video Sniffer (for arbitrary movie/news/embed web pages)
        onStatus?.Invoke("Sayfadaki video kaynağı taranıyor...");
        var sniffed = await TrySniffWebPageAsync(url, referer: null, depth: 0, ytdlFormat, cookiesFromBrowser, onStatus, ct);
        if (sniffed != null)
        {
            return sniffed;
        }

        // Stage 4: Final fallback — let libmpv attempt direct playback if nothing else matched
        var detail = string.IsNullOrWhiteSpace(ytdlpError)
            ? "Bu bağlantıda oynatılabilir video kaynağı bulunamadı."
            : $"Video çözülemedi: {ytdlpError}";
        throw new InvalidOperationException(detail);
    }

    private static bool LooksLikeDirectMedia(Uri uri)
    {
        var path = uri.AbsolutePath;
        foreach (var ext in DirectMediaExtensions)
        {
            if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static async Task<ResolvedStream?> TryProbeDirectContentTypeAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));

            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            var mediaType = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            if (mediaType.StartsWith("video/") ||
                mediaType.StartsWith("audio/") ||
                mediaType is "application/vnd.apple.mpegurl" or "application/x-mpegurl" or "application/dash+xml")
            {
                var finalUri = resp.RequestMessage?.RequestUri ?? new Uri(url);
                string tag = mediaType.Contains("mpegurl") ? "HLS" : (mediaType.Contains("dash") ? "DASH" : "Ağ Akışı");
                return new ResolvedStream(
                    VideoUrl: finalUri.AbsoluteUri,
                    AudioUrl: null,
                    Title: ExtractFilenameTitle(finalUri),
                    SourceTag: tag,
                    Referer: null,
                    UserAgent: DefaultUserAgent,
                    HttpHeaders: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    SubtitleUrls: []);
            }
        }
        catch
        {
            // Ignore HEAD failures (many servers disallow HEAD)
        }
        return null;
    }

    private static async Task<ResolvedStream?> TryResolveWithYtDlpAsync(
        string url,
        string ytdlFormat,
        string? cookiesFromBrowser,
        CancellationToken ct,
        Action<string>? onError = null)
    {
        var ytDlpExe = Path.Combine(AppContext.BaseDirectory, "yt-dlp.exe");
        if (!File.Exists(ytDlpExe))
            ytDlpExe = "yt-dlp";

        var psi = new ProcessStartInfo
        {
            FileName = ytDlpExe,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--skip-download");
        psi.ArgumentList.Add("-J");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add(string.IsNullOrWhiteSpace(ytdlFormat)
            ? "bestvideo[height<=?2160]+bestaudio/best"
            : ytdlFormat);

        if (!string.IsNullOrWhiteSpace(cookiesFromBrowser))
        {
            psi.ArgumentList.Add("--cookies-from-browser");
            psi.ArgumentList.Add(cookiesFromBrowser);
        }

        psi.ArgumentList.Add(url);

        try
        {
            using var proc = Process.Start(psi);
            if (proc == null) return null;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(28));

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);

            await proc.WaitForExitAsync(cts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                var firstErrLine = stderr
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault(l => l.Contains("ERROR:", StringComparison.OrdinalIgnoreCase))
                    ?? stderr.Trim();
                if (!string.IsNullOrWhiteSpace(firstErrLine))
                {
                    onError?.Invoke(firstErrLine.Replace("ERROR:", "", StringComparison.OrdinalIgnoreCase).Trim());
                }
                return null;
            }

            return ParseYtDlpJson(stdout, url);
        }
        catch (OperationCanceledException)
        {
            onError?.Invoke("Zaman aşımı");
            return null;
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex.Message);
            return null;
        }
    }

    private static ResolvedStream? ParseYtDlpJson(string json, string originalUrl)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // If yt-dlp returned a playlist/multi-entry wrapper, pick the first valid entry
        if (root.TryGetProperty("entries", out var entries) &&
            entries.ValueKind == JsonValueKind.Array &&
            entries.GetArrayLength() > 0)
        {
            root = entries[0];
        }

        string? title = root.TryGetProperty("title", out var tProp) ? tProp.GetString() : null;
        string extractor = root.TryGetProperty("extractor_key", out var eProp)
            ? (eProp.GetString() ?? "")
            : "";

        string? videoUrl = null;
        string? audioUrl = null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Case A: Split video + audio formats (e.g., YouTube 1080p/4K DASH)
        if (root.TryGetProperty("requested_formats", out var reqFormats) &&
            reqFormats.ValueKind == JsonValueKind.Array &&
            reqFormats.GetArrayLength() >= 1)
        {
            foreach (var fmt in reqFormats.EnumerateArray())
            {
                var fUrl = fmt.TryGetProperty("url", out var u) ? u.GetString() : null;
                if (string.IsNullOrWhiteSpace(fUrl)) continue;

                var vcodec = fmt.TryGetProperty("vcodec", out var vc) ? vc.GetString() : null;
                var acodec = fmt.TryGetProperty("acodec", out var ac) ? ac.GetString() : null;
                ReadHttpHeaders(fmt, headers);

                bool hasVideo = !string.IsNullOrEmpty(vcodec) && !vcodec.Equals("none", StringComparison.OrdinalIgnoreCase);
                bool hasAudio = !string.IsNullOrEmpty(acodec) && !acodec.Equals("none", StringComparison.OrdinalIgnoreCase);

                if (hasVideo && videoUrl == null)
                {
                    videoUrl = fUrl;
                }
                else if (hasAudio && audioUrl == null)
                {
                    audioUrl = fUrl;
                }
                else if (videoUrl == null)
                {
                    videoUrl = fUrl;
                }
            }
        }

        // Case B: Single muxed stream URL
        if (string.IsNullOrWhiteSpace(videoUrl) &&
            root.TryGetProperty("url", out var directUrlProp))
        {
            videoUrl = directUrlProp.GetString();
            ReadHttpHeaders(root, headers);
        }

        if (string.IsNullOrWhiteSpace(videoUrl))
            return null;

        // Grab top-level headers if missing
        ReadHttpHeaders(root, headers);

        headers.TryGetValue("Referer", out var referer);
        headers.TryGetValue("User-Agent", out var ua);

        var sourceTag = FormatExtractorBadge(extractor, originalUrl);
        var (qualities, selectedQualityId) = ExtractQualityOptions(root, videoUrl, audioUrl);

        return new ResolvedStream(
            VideoUrl: videoUrl,
            AudioUrl: audioUrl,
            Title: title,
            SourceTag: sourceTag,
            Referer: referer,
            UserAgent: ua ?? DefaultUserAgent,
            HttpHeaders: headers,
            SubtitleUrls: [],
            Qualities: qualities,
            SelectedQualityId: selectedQualityId);
    }

    private static (List<QualityOption> Qualities, string? SelectedId) ExtractQualityOptions(
        JsonElement root,
        string activeVideoUrl,
        string? activeAudioUrl)
    {
        var result = new List<QualityOption>();
        if (!root.TryGetProperty("formats", out var formats) || formats.ValueKind != JsonValueKind.Array)
            return (result, null);

        // Find best audio-only stream to pair with video-only DASH streams
        string? bestAudioUrl = activeAudioUrl;
        double bestAudioBitrate = -1;
        string bestAudioCodec = "";

        var videoCandidates = new List<(int Height, double Fps, double Tbr, string Codec, string Url, bool HasAudio, string FormatId)>();

        foreach (var fmt in formats.EnumerateArray())
        {
            var fUrl = fmt.TryGetProperty("url", out var u) ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(fUrl)) continue;

            var proto = fmt.TryGetProperty("protocol", out var p) ? (p.GetString() ?? "") : "";
            if (proto.Contains("mhtml", StringComparison.OrdinalIgnoreCase)) continue;

            var vcodec = fmt.TryGetProperty("vcodec", out var vc) ? (vc.GetString() ?? "none") : "none";
            var acodec = fmt.TryGetProperty("acodec", out var ac) ? (ac.GetString() ?? "none") : "none";
            bool hasVideo = !string.IsNullOrEmpty(vcodec) && !vcodec.Equals("none", StringComparison.OrdinalIgnoreCase);
            bool hasAudio = !string.IsNullOrEmpty(acodec) && !acodec.Equals("none", StringComparison.OrdinalIgnoreCase);

            double abr = fmt.TryGetProperty("abr", out var abrP) && abrP.ValueKind == JsonValueKind.Number ? abrP.GetDouble() : 0;
            double tbr = fmt.TryGetProperty("tbr", out var tbrP) && tbrP.ValueKind == JsonValueKind.Number ? tbrP.GetDouble() : 0;

            if (!hasVideo && hasAudio)
            {
                double score = abr > 0 ? abr : tbr;
                if (score > bestAudioBitrate)
                {
                    bestAudioBitrate = score;
                    bestAudioUrl = fUrl;
                    bestAudioCodec = ShortCodecName(acodec);
                }
                continue;
            }

            if (hasVideo)
            {
                int height = fmt.TryGetProperty("height", out var hP) && hP.ValueKind == JsonValueKind.Number ? hP.GetInt32() : 0;
                if (height < 144) continue;

                double fps = fmt.TryGetProperty("fps", out var fpsP) && fpsP.ValueKind == JsonValueKind.Number ? fpsP.GetDouble() : 0;
                var formatId = fmt.TryGetProperty("format_id", out var fidP) ? (fidP.GetString() ?? $"{height}p") : $"{height}p";

                videoCandidates.Add((height, fps, tbr, ShortCodecName(vcodec), fUrl, hasAudio, formatId));
            }
        }

        // Group by resolution height and pick the highest-quality stream for each tier
        string? selectedId = null;
        var grouped = videoCandidates
            .GroupBy(v => NormalizeHeightTier(v.Height))
            .OrderByDescending(g => g.Key);

        foreach (var group in grouped)
        {
            // Prefer the currently active URL if it belongs to this tier, otherwise best bitrate/fps
            var picked = group.FirstOrDefault(v => string.Equals(v.Url, activeVideoUrl, StringComparison.Ordinal));
            if (string.IsNullOrEmpty(picked.Url))
            {
                picked = group
                    .OrderByDescending(v => v.Fps >= 50 ? 1 : 0)
                    .ThenByDescending(v => v.HasAudio || !string.IsNullOrEmpty(bestAudioUrl) ? 1 : 0)
                    .ThenByDescending(v => v.Tbr)
                    .First();
            }

            string tierLabel = group.Key switch
            {
                >= 2160 => "2160p (4K)",
                >= 1440 => "1440p (2K)",
                _ => $"{group.Key}p"
            };
            if (picked.Fps >= 50) tierLabel += $"{(int)Math.Round(picked.Fps)}";

            string fullLabel = string.IsNullOrEmpty(picked.Codec) ? tierLabel : $"{tierLabel} · {picked.Codec}";
            string id = $"yt_{group.Key}_{picked.FormatId}";

            if (string.Equals(picked.Url, activeVideoUrl, StringComparison.Ordinal))
            {
                selectedId = id;
            }

            result.Add(new QualityOption(
                Id: id,
                Label: fullLabel,
                Height: group.Key,
                Fps: picked.Fps,
                Codec: picked.Codec,
                VideoUrl: picked.Url,
                AudioUrl: picked.HasAudio ? null : bestAudioUrl));
        }

        // Add Audio-Only option if available
        if (!string.IsNullOrWhiteSpace(bestAudioUrl))
        {
            string audioId = "yt_audio_only";
            if (string.Equals(bestAudioUrl, activeVideoUrl, StringComparison.Ordinal))
                selectedId = audioId;

            result.Add(new QualityOption(
                Id: audioId,
                Label: string.IsNullOrEmpty(bestAudioCodec) ? "Sadece Ses" : $"Sadece Ses · {bestAudioCodec}",
                Height: 0,
                Fps: 0,
                Codec: bestAudioCodec,
                VideoUrl: bestAudioUrl,
                AudioUrl: null,
                IsAudioOnly: true));
        }

        return (result, selectedId ?? result.FirstOrDefault()?.Id);
    }

    private static int NormalizeHeightTier(int h)
    {
        if (h >= 2000) return 2160;
        if (h >= 1350) return 1440;
        if (h >= 980) return 1080;
        if (h >= 680) return 720;
        if (h >= 450) return 480;
        if (h >= 330) return 360;
        if (h >= 220) return 240;
        return 144;
    }

    private static string ShortCodecName(string raw)
    {
        var lower = raw.ToLowerInvariant();
        if (lower.StartsWith("av01") || lower.Contains("av1")) return "AV1";
        if (lower.StartsWith("vp09") || lower.StartsWith("vp9")) return "VP9";
        if (lower.StartsWith("hev") || lower.StartsWith("hvc") || lower.Contains("hevc")) return "HEVC";
        if (lower.StartsWith("avc") || lower.Contains("h264")) return "H.264";
        if (lower.Contains("opus")) return "OPUS";
        if (lower.Contains("mp4a") || lower.Contains("aac")) return "AAC";
        return "";
    }

    private static void ReadHttpHeaders(JsonElement element, Dictionary<string, string> target)
    {
        if (!element.TryGetProperty("http_headers", out var hdrObj) || hdrObj.ValueKind != JsonValueKind.Object)
            return;

        foreach (var prop in hdrObj.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                var val = prop.Value.GetString();
                if (!string.IsNullOrWhiteSpace(val) && !target.ContainsKey(prop.Name))
                {
                    target[prop.Name] = val;
                }
            }
        }
    }

    private static async Task<ResolvedStream?> TrySniffWebPageAsync(
        string pageUrl,
        string? referer,
        int depth,
        string ytdlFormat,
        string? cookiesFromBrowser,
        Action<string>? onStatus,
        CancellationToken ct)
    {
        if (depth > 2) return null;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, pageUrl);
            req.Headers.UserAgent.ParseAdd(DefaultUserAgent);
            req.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            req.Headers.AcceptLanguage.ParseAdd("tr-TR,tr;q=0.9,en-US;q=0.8,en;q=0.7");
            if (!string.IsNullOrWhiteSpace(referer))
            {
                req.Headers.TryAddWithoutValidation("Referer", referer);
            }

            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var finalUri = resp.RequestMessage?.RequestUri ?? new Uri(pageUrl);
            var contentType = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";

            // If redirected directly to a video/HLS stream
            if (contentType.StartsWith("video/") || contentType.Contains("mpegurl") || contentType.Contains("dash+xml"))
            {
                return new ResolvedStream(
                    VideoUrl: finalUri.AbsoluteUri,
                    AudioUrl: null,
                    Title: ExtractFilenameTitle(finalUri),
                    SourceTag: contentType.Contains("mpegurl") ? "HLS" : "Web",
                    Referer: referer ?? pageUrl,
                    UserAgent: DefaultUserAgent,
                    HttpHeaders: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    SubtitleUrls: []);
            }

            if (!contentType.Contains("html") && !contentType.Contains("text") && !contentType.Contains("json"))
                return null;

            var html = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(html)) return null;

            string? pageTitle = ExtractHtmlTitle(html);

            // 1. Check OpenGraph / Twitter meta video tags
            var metaMatch = MetaVideoRegex.Match(html);
            if (metaMatch.Success)
            {
                var candidate = ResolveRelativeUrl(finalUri, WebUtility.HtmlDecode(metaMatch.Groups[1].Value));
                if (candidate != null && LooksLikePlayableCandidate(candidate))
                {
                    return BuildWebStream(candidate, pageTitle, finalUri.AbsoluteUri);
                }
            }

            // 2. Check HTML5 <video src=...> / <source src=...>
            foreach (Match m in VideoTagSrcRegex.Matches(html))
            {
                var candidate = ResolveRelativeUrl(finalUri, WebUtility.HtmlDecode(m.Groups[1].Value));
                if (candidate != null && !candidate.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
                {
                    return BuildWebStream(candidate, pageTitle, finalUri.AbsoluteUri);
                }
            }

            // 3. Unpack Dean Edwards packed JS (common in Vidmoly, Filemoon, Streamwish, Turkish embed players)
            var scanText = html;
            var unpackedChunks = UnpackPackedScripts(html);
            if (!string.IsNullOrEmpty(unpackedChunks))
            {
                scanText = html + "\n" + unpackedChunks;
            }

            // 3a. Scan inline scripts / JSON / unpacked JS for .m3u8 / .mpd / .mp4 URLs
            var foundUrls = new List<string>();
            foreach (Match m in FilePropertyRegex.Matches(scanText))
            {
                var cleaned = CleanExtractedUrl(m.Groups[1].Value);
                if (!string.IsNullOrEmpty(cleaned)) foundUrls.Add(cleaned);
            }
            foreach (Match m in DirectUrlRegex.Matches(scanText))
            {
                var cleaned = CleanExtractedUrl(m.Value);
                if (!string.IsNullOrEmpty(cleaned)) foundUrls.Add(cleaned);
            }
            foreach (Match m in EscapedUrlRegex.Matches(scanText))
            {
                var cleaned = CleanExtractedUrl(m.Value);
                if (!string.IsNullOrEmpty(cleaned)) foundUrls.Add(cleaned);
            }
            foreach (Match m in Base64UrlRegex.Matches(scanText))
            {
                try
                {
                    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups[1].Value));
                    if (LooksLikePlayableCandidate(decoded))
                    {
                        var cleaned = CleanExtractedUrl(decoded);
                        if (!string.IsNullOrEmpty(cleaned)) foundUrls.Add(cleaned);
                    }
                }
                catch { }
            }

            var bestDirect = foundUrls
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(ScoreMediaCandidate)
                .FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(bestDirect))
            {
                return BuildWebStream(bestDirect, pageTitle, finalUri.AbsoluteUri);
            }

            // 4. Inspect embedded <iframe> players (e.g., movie/news sites embedding YouTube, Vimeo, OK.ru, JWPlayer, etc.)
            var iframes = new List<string>();
            foreach (Match m in IframeSrcRegex.Matches(scanText))
            {
                var iframeUrl = ResolveRelativeUrl(finalUri, WebUtility.HtmlDecode(m.Groups[1].Value));
                if (iframeUrl != null && !IsIgnoredIframe(iframeUrl))
                {
                    iframes.Add(iframeUrl);
                }
            }

            foreach (var iframeUrl in iframes.Distinct(StringComparer.OrdinalIgnoreCase).Take(6))
            {
                onStatus?.Invoke("Gömülü oynatıcı çözülüyor...");

                // Try yt-dlp on the iframe first
                var ytIframe = await TryResolveWithYtDlpAsync(iframeUrl, ytdlFormat, cookiesFromBrowser, ct);
                if (ytIframe != null)
                {
                    return ytIframe with
                    {
                        Title = string.IsNullOrWhiteSpace(ytIframe.Title) ? pageTitle : ytIframe.Title,
                        Referer = ytIframe.Referer ?? finalUri.AbsoluteUri
                    };
                }

                // Recurse HTML sniffing on the iframe
                var nested = await TrySniffWebPageAsync(iframeUrl, finalUri.AbsoluteUri, depth + 1, ytdlFormat, cookiesFromBrowser, onStatus, ct);
                if (nested != null)
                {
                    return nested with
                    {
                        Title = string.IsNullOrWhiteSpace(nested.Title) ? pageTitle : nested.Title
                    };
                }
            }
        }
        catch
        {
            // Ignore network/parse errors during sniffing
        }

        return null;
    }

    private static string UnpackPackedScripts(string html)
    {
        var sb = new StringBuilder();
        foreach (Match m in JsPackedRegex.Matches(html))
        {
            try
            {
                string payload = m.Groups[1].Value.Replace("\\'", "'").Replace("\\\\", "\\");
                int radix = int.Parse(m.Groups[2].Value);
                int count = int.Parse(m.Groups[3].Value);
                string[] symtab = m.Groups[4].Value.Split('|');

                if (radix < 2 || radix > 62 || count <= 0 || symtab.Length == 0) continue;

                string unpacked = Regex.Replace(payload, @"\b[0-9a-zA-Z]+\b", tok =>
                {
                    int idx = DecodeBaseN(tok.Value, radix);
                    return idx >= 0 && idx < symtab.Length && !string.IsNullOrEmpty(symtab[idx])
                        ? symtab[idx]
                        : tok.Value;
                });
                sb.AppendLine(unpacked);
            }
            catch { }
        }
        return sb.ToString();
    }

    private static int DecodeBaseN(string s, int radix)
    {
        const string alphabet = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
        int val = 0;
        foreach (char c in s)
        {
            int d = alphabet.IndexOf(c);
            if (d < 0 || d >= radix) return -1;
            val = val * radix + d;
        }
        return val;
    }

    private static ResolvedStream BuildWebStream(string mediaUrl, string? title, string referer)
    {
        string tag = mediaUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
            ? "HLS"
            : (mediaUrl.Contains(".mpd", StringComparison.OrdinalIgnoreCase) ? "DASH" : "Web");

        return new ResolvedStream(
            VideoUrl: mediaUrl,
            AudioUrl: null,
            Title: title,
            SourceTag: tag,
            Referer: referer,
            UserAgent: DefaultUserAgent,
            HttpHeaders: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Referer"] = referer,
                ["User-Agent"] = DefaultUserAgent
            },
            SubtitleUrls: []);
    }

    private static int ScoreMediaCandidate(string url)
    {
        var lower = url.ToLowerInvariant();
        if (lower.Contains("thumb") || lower.Contains("preview") || lower.Contains("sprite") || lower.Contains("ads"))
            return -10;
        if (lower.Contains(".m3u8")) return 100;
        if (lower.Contains(".mpd")) return 90;
        if (lower.Contains("1080") || lower.Contains("hd")) return 80;
        if (lower.Contains(".mp4")) return 70;
        if (lower.Contains(".webm")) return 60;
        return 10;
    }

    private static bool LooksLikePlayableCandidate(string url)
    {
        var lower = url.ToLowerInvariant();
        return lower.Contains(".m3u8") || lower.Contains(".mp4") || lower.Contains(".webm") || lower.Contains(".mpd");
    }

    private static bool IsIgnoredIframe(string url)
    {
        var lower = url.ToLowerInvariant();
        return lower.Contains("googletagmanager") ||
               lower.Contains("doubleclick") ||
               lower.Contains("googlesyndication") ||
               lower.Contains("facebook.com/plugins") ||
               lower.Contains("recaptcha") ||
               lower.Contains("challenges.cloudflare") ||
               lower.Contains("disqus.com") ||
               lower.StartsWith("about:", StringComparison.Ordinal) ||
               lower.StartsWith("javascript:", StringComparison.Ordinal);
    }

    private static string CleanExtractedUrl(string raw)
    {
        var s = raw.Replace("\\/", "/").Replace("\\u0026", "&").Replace("&amp;", "&").Trim();
        s = s.TrimEnd('\\', '"', '\'', ')', ']', ';', ',');
        return Uri.TryCreate(s, UriKind.Absolute, out _) ? s : string.Empty;
    }

    private static string? ResolveRelativeUrl(Uri baseUri, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith("//", StringComparison.Ordinal))
            s = baseUri.Scheme + ":" + s;

        if (Uri.TryCreate(baseUri, s, out var resolved) &&
            (resolved.Scheme == Uri.UriSchemeHttp || resolved.Scheme == Uri.UriSchemeHttps))
        {
            return resolved.AbsoluteUri;
        }
        return null;
    }

    private static string? ExtractHtmlTitle(string html)
    {
        var m = TitleTagRegex.Match(html);
        if (!m.Success) return null;
        var title = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
        title = Regex.Replace(title, @"\s+", " ");
        return string.IsNullOrWhiteSpace(title) ? null : title;
    }

    private static string ExtractFilenameTitle(Uri uri)
    {
        var file = Path.GetFileName(uri.AbsolutePath);
        return string.IsNullOrWhiteSpace(file) ? uri.Host : Uri.UnescapeDataString(file);
    }

    private static string GetFriendlyHostName(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant().Replace("www.", "").Replace("m.", "");
        if (host.Contains("youtu")) return "YouTube";
        if (host.Contains("twitch")) return "Twitch";
        if (host.Contains("vimeo")) return "Vimeo";
        if (host.Contains("tiktok")) return "TikTok";
        if (host.Contains("instagram")) return "Instagram";
        if (host is "x.com" || host.Contains("twitter")) return "X";
        if (host.Contains("kick.com")) return "Kick";
        if (host.Contains("dailymotion")) return "Dailymotion";
        if (host.Contains("reddit")) return "Reddit";
        return host;
    }

    private static string FormatExtractorBadge(string extractorKey, string originalUrl)
    {
        if (!string.IsNullOrWhiteSpace(extractorKey))
        {
            if (extractorKey.Contains("Youtube", StringComparison.OrdinalIgnoreCase)) return "YouTube";
            if (extractorKey.Contains("Twitch", StringComparison.OrdinalIgnoreCase)) return "Twitch";
            if (extractorKey.Contains("Twitter", StringComparison.OrdinalIgnoreCase)) return "X";
            if (extractorKey.Contains("Instagram", StringComparison.OrdinalIgnoreCase)) return "Instagram";
            if (extractorKey.Contains("TikTok", StringComparison.OrdinalIgnoreCase)) return "TikTok";
            if (extractorKey.Contains("Vimeo", StringComparison.OrdinalIgnoreCase)) return "Vimeo";
            if (extractorKey.Equals("Generic", StringComparison.OrdinalIgnoreCase)) return "Web";
            return extractorKey;
        }
        return Uri.TryCreate(originalUrl, UriKind.Absolute, out var u) ? GetFriendlyHostName(u) : "Web";
    }
}
