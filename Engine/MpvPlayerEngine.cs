using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AuraPlayer.Interop;
using Microsoft.UI.Dispatching;

namespace AuraPlayer.Engine;

public sealed class MpvPlayerEngine : IDisposable
{
    private readonly DispatcherQueue _dispatcher;
    private readonly StreamResolver _resolver = new();
    private CancellationTokenSource? _resolveCts;
    private IntPtr _ctx;
    private Thread? _eventThread;
    private volatile bool _disposed;
    private IntPtr _lastSwapChainPtr;
    private string _currentStreamFormat = "bestvideo[height<=?2160]+bestaudio/best";
    private string _lastMediaPath = string.Empty;
    private string _currentSourceTag = string.Empty;
    private string? _pendingAudioUrl;
    private double? _pendingSeekSeconds;
    private ResolvedStream? _activeResolvedStream;
    private List<QualityOption> _streamQualities = [];
    private string? _selectedQualityId;

    public bool IsInitialized => _ctx != IntPtr.Zero && !_disposed;
    public bool HasMedia { get; private set; }
    public bool IsPaused { get; private set; } = true;
    public bool IsMuted { get; private set; }
    public double Position { get; private set; }
    public double Duration { get; private set; }
    public double CacheDuration { get; private set; }
    public double Volume { get; private set; } = 85;
    public double Speed { get; private set; } = 1.0;
    public long CurrentAudioId { get; private set; } = -1;
    public long CurrentSubId { get; private set; } = -1;
    public IntPtr CurrentSwapChainPtr => _lastSwapChainPtr;
    public string CurrentMediaPath => _lastMediaPath;
    public string CurrentSourceTag => _currentSourceTag;
    public string CurrentTitle { get; private set; } = string.Empty;

    private bool _lastEofReached;

    // Events (always dispatched to UI thread)
    public event Action<IntPtr>? SwapChainChanged;
    public event Action<double>? PositionChanged;
    public event Action<double>? DurationChanged;
    public event Action<double>? CacheDurationChanged;
    public event Action<bool>? PauseChanged;
    public event Action<double>? VolumeChanged;
    public event Action<bool>? MuteChanged;
    public event Action<double>? SpeedChanged;
    public event Action<string>? TitleChanged;
    public event Action<bool, int>? BufferingChanged;
    public event Action<MediaMetadata>? MetadataUpdated;
    public event Action<IReadOnlyList<TrackInfo>>? TracksUpdated;
    public event Action<IReadOnlyList<QualityOption>, string?>? QualitiesUpdated;
    public event Action<string>? WebSnifferRequested;
    public event Action<string>? MediaLoading;
    public event Action? MediaLoaded;
    public event Action? MediaFinishedNaturally;
    public event Action<string?>? MediaEnded;
    public event Action<string>? LogError;
    public event Action<string>? LogInit;

    public MpvPlayerEngine(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public void Initialize(int initialWidthPx, int initialHeightPx)
    {
        if (_ctx != IntPtr.Zero) return;

        // Ensure bundled yt-dlp.exe & ffmpeg are discoverable by mpv's ytdl_hook
        var baseDir = AppContext.BaseDirectory;
        var currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        if (!currentPath.Contains(baseDir, StringComparison.OrdinalIgnoreCase))
        {
            Environment.SetEnvironmentVariable("PATH", $"{baseDir};{currentPath}");
        }

        LogInit?.Invoke("mpv_create...");
        _ctx = MpvNative.mpv_create();
        if (_ctx == IntPtr.Zero)
            throw new InvalidOperationException("libmpv bağlamı oluşturulamadı (mpv_create null döndü).");
        LogInit?.Invoke($"mpv_create OK (0x{_ctx.ToInt64():X})");

        int w = Math.Max(64, initialWidthPx);
        int h = Math.Max(64, initialHeightPx);

        // Video output: Modern D3D11 DirectComposition SwapChain -> WinUI 3 SwapChainPanel
        SetOpt("vo", "gpu-next");
        SetOpt("gpu-api", "d3d11");
        SetOpt("gpu-context", "d3d11");
        SetOpt("d3d11-output-mode", "composition");
        SetOpt("d3d11-composition-size", $"{w}x{h}");

        // Hardware acceleration + HDR support
        SetOpt("hwdec", "auto-safe");
        SetOpt("target-colorspace-hint", "yes");
        SetOpt("tone-mapping", "bt.2446a");

        // Disable mpv's internal OSC/OSD — Aura renders its own macOS-style glass HUD
        SetOpt("osc", "no");
        SetOpt("osd-bar", "no");
        SetOpt("osd-level", "0");
        SetOpt("input-default-bindings", "no");
        SetOpt("input-vo-keyboard", "no");

        // Playback behavior
        SetOpt("keep-open", "yes");
        SetOpt("idle", "yes");
        SetOpt("force-window", "yes");
        SetOpt("volume", "85");
        SetOpt("volume-max", "150");
        SetOpt("audio-pitch-correction", "yes");

        // Subtitles & Languages (prefer Turkish / English)
        SetOpt("sub-auto", "fuzzy");
        SetOpt("slang", "tr,tur,en,eng");
        SetOpt("alang", "tr,tur,en,eng,ja,jpn");
        SetOpt("sub-font", "Segoe UI");
        SetOpt("sub-font-size", "42");
        SetOpt("sub-border-size", "2.2");
        SetOpt("sub-shadow-offset", "1.5");
        SetOpt("sub-shadow-color", "0.0/0.0/0.0/0.65");
        SetOpt("sub-margin-y", "52");

        // Streaming & YouTube (yt-dlp)
        SetOpt("ytdl", "yes");
        SetOpt("ytdl-format", _currentStreamFormat);
        var ytDlpPath = Path.Combine(baseDir, "yt-dlp.exe");
        if (File.Exists(ytDlpPath))
        {
            var escapedPath = ytDlpPath.Replace("\\", "/");
            SetOpt("script-opts", $"ytdl_hook-ytdl_path={escapedPath},ytdl_hook-try_ytdl_first=yes");
        }
        else
        {
            SetOpt("script-opts", "ytdl_hook-try_ytdl_first=yes");
        }

        // Network cache for smooth 4K streaming
        SetOpt("cache", "yes");
        SetOpt("demuxer-max-bytes", "150MiB");
        SetOpt("demuxer-max-back-bytes", "50MiB");
        SetOpt("user-agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

        // Screenshots
        var shotDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Aura Screenshots");
        Directory.CreateDirectory(shotDir);
        SetOpt("screenshot-directory", shotDir);
        SetOpt("screenshot-format", "png");
        SetOpt("screenshot-template", "Aura_%F_%P");

        LogInit?.Invoke("Calling mpv_initialize...");
        int initErr = MpvNative.mpv_initialize(_ctx);
        LogInit?.Invoke($"mpv_initialize returned {initErr}");
        if (initErr < 0)
        {
            var msg = MpvNative.GetErrorString(initErr);
            MpvNative.mpv_terminate_destroy(_ctx);
            _ctx = IntPtr.Zero;
            throw new InvalidOperationException($"libmpv başlatılamadı: {msg}");
        }

        MpvNative.RequestLogMessages(_ctx, "warn");

        // Observe reactive properties
        Observe("display-swapchain", MpvFormat.Int64);
        Observe("time-pos", MpvFormat.Double);
        Observe("duration", MpvFormat.Double);
        Observe("demuxer-cache-duration", MpvFormat.Double);
        Observe("pause", MpvFormat.Flag);
        Observe("eof-reached", MpvFormat.Flag);
        Observe("volume", MpvFormat.Double);
        Observe("mute", MpvFormat.Flag);
        Observe("speed", MpvFormat.Double);
        Observe("media-title", MpvFormat.String);
        Observe("paused-for-cache", MpvFormat.Flag);
        Observe("cache-buffering-state", MpvFormat.Int64);
        Observe("track-list/count", MpvFormat.Int64);
        Observe("aid", MpvFormat.Int64);
        Observe("sid", MpvFormat.Int64);
        Observe("vid", MpvFormat.Int64);

        _eventThread = new Thread(EventLoop)
        {
            Name = "Aura-MpvEventLoop",
            IsBackground = true
        };
        _eventThread.Start();
    }

    private void SetOpt(string name, string value)
    {
        if (_ctx != IntPtr.Zero)
            MpvNative.SetOptionString(_ctx, name, value);
    }

    private void Observe(string name, MpvFormat format)
    {
        if (_ctx != IntPtr.Zero)
            MpvNative.ObserveProperty(_ctx, 0, name, format);
    }

    public void UpdateCompositionSize(int widthPx, int heightPx)
    {
        if (!IsInitialized) return;
        int w = Math.Max(64, widthPx);
        int h = Math.Max(64, heightPx);
        MpvNative.SetPropertyString(_ctx, "d3d11-composition-size", $"{w}x{h}");
    }

    public void LoadMedia(string pathOrUrl, string? ytdlFormat = null, string? cookiesFromBrowser = null)
    {
        if (!IsInitialized || string.IsNullOrWhiteSpace(pathOrUrl)) return;

        var trimmed = pathOrUrl.Trim().Trim('"');
        var normalized = StreamResolver.NormalizeUrl(trimmed);

        if (StreamResolver.IsWebUrl(normalized))
        {
            _ = LoadWebUrlAsync(normalized, ytdlFormat, cookiesFromBrowser);
            return;
        }

        // Local file playback
        CancelPendingResolve();
        _pendingAudioUrl = null;
        _pendingSeekSeconds = null;
        _activeResolvedStream = null;
        _streamQualities = [];
        _selectedQualityId = null;
        _currentSourceTag = string.Empty;
        _lastMediaPath = trimmed;

        Dispatch(() => QualitiesUpdated?.Invoke([], null));

        MpvNative.SetPropertyString(_ctx, "force-media-title", "");
        MpvNative.SetPropertyString(_ctx, "referrer", "");
        MpvNative.SetPropertyString(_ctx, "http-header-fields", "");
        MpvNative.SetPropertyFlag(_ctx, "pause", false);

        var label = Path.GetFileName(trimmed);
        Dispatch(() => MediaLoading?.Invoke(label));
        MpvNative.CommandAsync(_ctx, 0, "loadfile", trimmed, "replace");
    }

    private async Task LoadWebUrlAsync(string url, string? ytdlFormat, string? cookiesFromBrowser)
    {
        CancelPendingResolve();
        var cts = new CancellationTokenSource();
        _resolveCts = cts;

        if (!string.IsNullOrWhiteSpace(ytdlFormat))
        {
            _currentStreamFormat = ytdlFormat;
        }

        _lastMediaPath = url;
        Dispatch(() => MediaLoading?.Invoke("Bağlantı analiz ediliyor..."));

        try
        {
            var resolved = await _resolver.ResolveAsync(
                url,
                _currentStreamFormat,
                cookiesFromBrowser,
                status => Dispatch(() => MediaLoading?.Invoke(status)),
                cts.Token);

            if (cts.IsCancellationRequested || !IsInitialized) return;

            LoadResolvedStream(resolved);
        }
        catch (OperationCanceledException)
        {
            // Replaced by a newer load request
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested || !IsInitialized) return;
            LogInit?.Invoke($"StreamResolver failed ({ex.Message}), requesting WebView2 Sniffer for: {url}");
            Dispatch(() => WebSnifferRequested?.Invoke(url));
        }
    }

    public void LoadResolvedStreamDirect(ResolvedStream stream, string? originalPageUrl = null)
    {
        if (!IsInitialized) return;
        CancelPendingResolve();
        if (!string.IsNullOrWhiteSpace(originalPageUrl))
            _lastMediaPath = originalPageUrl;
        LoadResolvedStream(stream);
    }

    public void SwitchQuality(QualityOption option)
    {
        if (!IsInitialized) return;

        _selectedQualityId = option.Id;

        // Mode A: Native HLS / multi-video-track instant switch (zero re-buffering!)
        if (option.MpvVideoTrackId.HasValue)
        {
            MpvNative.SetPropertyString(_ctx, "vid", option.MpvVideoTrackId.Value.ToString());
            Dispatch(() => QualitiesUpdated?.Invoke(_streamQualities.ToList(), _selectedQualityId));
            RefreshTracksAndMetadata();
            return;
        }

        // Mode B: yt-dlp / DASH URL switch — preserve exact playback timestamp!
        if (!string.IsNullOrWhiteSpace(option.VideoUrl))
        {
            double resumeAt = Position;
            _pendingSeekSeconds = resumeAt > 1.5 ? resumeAt : null;
            _pendingAudioUrl = option.AudioUrl;

            MpvNative.SetPropertyFlag(_ctx, "pause", false);
            Dispatch(() => QualitiesUpdated?.Invoke(_streamQualities.ToList(), _selectedQualityId));
            Dispatch(() => MediaLoading?.Invoke($"Kalite değiştiriliyor: {option.Label}..."));
            MpvNative.CommandAsync(_ctx, 0, "loadfile", option.VideoUrl, "replace");
        }
    }

    private void LoadResolvedStream(ResolvedStream stream)
    {
        if (!IsInitialized) return;

        _activeResolvedStream = stream;
        _currentSourceTag = stream.SourceTag;
        _pendingAudioUrl = stream.AudioUrl;
        _pendingSeekSeconds = null;
        _streamQualities = stream.Qualities != null ? [.. stream.Qualities] : [];
        _selectedQualityId = stream.SelectedQualityId;

        Dispatch(() => QualitiesUpdated?.Invoke(_streamQualities.ToList(), _selectedQualityId));

        // Apply resolved title & network headers (crucial for hotlink-protected HLS/MP4 & YouTube)
        MpvNative.SetPropertyString(_ctx, "force-media-title", stream.Title ?? "");
        MpvNative.SetPropertyString(_ctx, "referrer", stream.Referer ?? "");

        if (!string.IsNullOrWhiteSpace(stream.UserAgent))
        {
            MpvNative.SetPropertyString(_ctx, "user-agent", stream.UserAgent);
        }

        var extraHeaders = stream.HttpHeaders
            .Where(kv => !kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) &&
                         !kv.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase) &&
                         !kv.Key.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase))
            .Select(kv => $"{kv.Key}: {kv.Value}")
            .ToList();

        MpvNative.SetPropertyString(_ctx, "http-header-fields", extraHeaders.Count > 0 ? string.Join(",", extraHeaders) : "");
        MpvNative.SetPropertyFlag(_ctx, "pause", false);

        LogInit?.Invoke($"Playing resolved [{stream.SourceTag}] title='{stream.Title}' hasSplitAudio={stream.AudioUrl != null}");
        Dispatch(() => MediaLoading?.Invoke(string.IsNullOrWhiteSpace(stream.Title) ? "Akış başlatılıyor..." : stream.Title));
        MpvNative.CommandAsync(_ctx, 0, "loadfile", stream.VideoUrl, "replace");
    }

    private void CancelPendingResolve()
    {
        var prev = Interlocked.Exchange(ref _resolveCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
    }

    public void TogglePause()
    {
        if (!IsInitialized || !HasMedia) return;

        // If at EOF, restart from beginning
        if (MpvNative.TryGetPropertyFlag(_ctx, "eof-reached", out bool eof) && eof)
        {
            SeekAbsolute(0);
            MpvNative.SetPropertyFlag(_ctx, "pause", false);
            return;
        }

        MpvNative.SetPropertyFlag(_ctx, "pause", !IsPaused);
    }

    public void SetPaused(bool paused)
    {
        if (!IsInitialized || !HasMedia) return;
        MpvNative.SetPropertyFlag(_ctx, "pause", paused);
    }

    public void SeekAbsolute(double seconds)
    {
        if (!IsInitialized || !HasMedia) return;
        double clamped = Math.Max(0, Duration > 0 ? Math.Min(seconds, Duration) : seconds);
        MpvNative.CommandAsync(_ctx, 0, "seek", clamped.ToString(System.Globalization.CultureInfo.InvariantCulture), "absolute");
    }

    public void SeekRelative(double deltaSeconds)
    {
        if (!IsInitialized || !HasMedia) return;
        MpvNative.CommandAsync(_ctx, 0, "seek", deltaSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "relative");
    }

    public void SetVolume(double volume)
    {
        if (!IsInitialized) return;
        double clamped = Math.Clamp(volume, 0, 150);
        Volume = clamped;
        MpvNative.SetPropertyDouble(_ctx, "volume", clamped);
        if (clamped > 0 && IsMuted)
        {
            MpvNative.SetPropertyFlag(_ctx, "mute", false);
        }
    }

    public void ToggleMute()
    {
        if (!IsInitialized) return;
        MpvNative.SetPropertyFlag(_ctx, "mute", !IsMuted);
    }

    public void SetSpeed(double speed)
    {
        if (!IsInitialized) return;
        double clamped = Math.Clamp(Math.Round(speed, 2), 0.25, 4.0);
        Speed = clamped;
        MpvNative.SetPropertyDouble(_ctx, "speed", clamped);
    }

    public void SetAudioTrack(long id)
    {
        if (!IsInitialized) return;
        MpvNative.SetPropertyString(_ctx, "aid", id <= 0 ? "no" : id.ToString());
        RefreshTracksAndMetadata();
    }

    public void SetSubtitleTrack(long id)
    {
        if (!IsInitialized) return;
        MpvNative.SetPropertyString(_ctx, "sid", id <= 0 ? "no" : id.ToString());
        RefreshTracksAndMetadata();
    }

    public void AddExternalSubtitle(string subtitlePath)
    {
        if (!IsInitialized || !HasMedia || string.IsNullOrWhiteSpace(subtitlePath)) return;
        MpvNative.CommandAsync(_ctx, 0, "sub-add", subtitlePath, "select");
    }

    public void FrameStep()
    {
        if (!IsInitialized || !HasMedia) return;
        MpvNative.CommandAsync(_ctx, 0, "frame-step");
    }

    public void FrameBackStep()
    {
        if (!IsInitialized || !HasMedia) return;
        MpvNative.CommandAsync(_ctx, 0, "frame-back-step");
    }

    public void TakeScreenshot()
    {
        if (!IsInitialized || !HasMedia) return;
        MpvNative.CommandAsync(_ctx, 0, "screenshot", "subtitles");
    }

    public void Stop()
    {
        if (!IsInitialized) return;
        HasMedia = false;
        MpvNative.CommandAsync(_ctx, 0, "stop");
    }

    private void EventLoop()
    {
        while (!_disposed && _ctx != IntPtr.Zero)
        {
            IntPtr evPtr = MpvNative.mpv_wait_event(_ctx, 0.25);
            if (evPtr == IntPtr.Zero) continue;

            var ev = Marshal.PtrToStructure<MpvEvent>(evPtr);
            switch (ev.EventId)
            {
                case MpvEventId.None:
                    break;

                case MpvEventId.Shutdown:
                    return;

                case MpvEventId.PropertyChange:
                    HandlePropertyChange(ev.Data);
                    break;

                case MpvEventId.FileLoaded:
                    HasMedia = true;
                    var pendingAudio = Interlocked.Exchange(ref _pendingAudioUrl, null);
                    if (!string.IsNullOrWhiteSpace(pendingAudio))
                    {
                        MpvNative.CommandAsync(_ctx, 0, "audio-add", pendingAudio, "select");
                    }
                    if (_pendingSeekSeconds.HasValue)
                    {
                        double target = _pendingSeekSeconds.Value;
                        _pendingSeekSeconds = null;
                        SeekAbsolute(target);
                    }
                    CheckSwapChain();
                    RefreshTracksAndMetadata();
                    Dispatch(() => MediaLoaded?.Invoke());
                    break;

                case MpvEventId.VideoReconfig:
                case MpvEventId.PlaybackRestart:
                    CheckSwapChain();
                    RefreshTracksAndMetadata();
                    break;

                case MpvEventId.EndFile:
                    HandleEndFile(ev.Data);
                    break;

                case MpvEventId.LogMessage:
                    HandleLogMessage(ev.Data);
                    break;
            }
        }
    }

    private void CheckSwapChain()
    {
        if (_ctx == IntPtr.Zero) return;
        if (MpvNative.TryGetPropertyInt64(_ctx, "display-swapchain", out long scVal) && scVal != 0)
        {
            var ptr = new IntPtr(scVal);
            if (ptr != _lastSwapChainPtr)
            {
                _lastSwapChainPtr = ptr;
                Dispatch(() => SwapChainChanged?.Invoke(ptr));
            }
        }
    }

    private unsafe void HandlePropertyChange(IntPtr dataPtr)
    {
        if (dataPtr == IntPtr.Zero) return;
        var prop = Marshal.PtrToStructure<MpvEventProperty>(dataPtr);
        var name = MpvNative.PtrToUtf8String(prop.Name);
        if (string.IsNullOrEmpty(name)) return;

        switch (name)
        {
            case "display-swapchain" when prop.Format == MpvFormat.Int64 && prop.Data != IntPtr.Zero:
                long scVal = Marshal.ReadInt64(prop.Data);
                var ptr = new IntPtr(scVal);
                if (ptr != IntPtr.Zero && ptr != _lastSwapChainPtr)
                {
                    _lastSwapChainPtr = ptr;
                    Dispatch(() => SwapChainChanged?.Invoke(ptr));
                }
                break;

            case "time-pos" when prop.Format == MpvFormat.Double && prop.Data != IntPtr.Zero:
                double pos = *(double*)prop.Data;
                Position = pos;
                Dispatch(() => PositionChanged?.Invoke(pos));
                break;

            case "duration" when prop.Format == MpvFormat.Double && prop.Data != IntPtr.Zero:
                double dur = *(double*)prop.Data;
                Duration = dur;
                Dispatch(() => DurationChanged?.Invoke(dur));
                break;

            case "demuxer-cache-duration" when prop.Format == MpvFormat.Double && prop.Data != IntPtr.Zero:
                double cacheDur = *(double*)prop.Data;
                CacheDuration = cacheDur;
                Dispatch(() => CacheDurationChanged?.Invoke(cacheDur));
                break;

            case "pause" when prop.Format == MpvFormat.Flag && prop.Data != IntPtr.Zero:
                bool paused = Marshal.ReadInt32(prop.Data) != 0;
                IsPaused = paused;
                Dispatch(() => PauseChanged?.Invoke(paused));
                break;

            case "eof-reached" when prop.Format == MpvFormat.Flag && prop.Data != IntPtr.Zero:
                bool eof = Marshal.ReadInt32(prop.Data) != 0;
                if (eof && !_lastEofReached && HasMedia)
                {
                    _lastEofReached = true;
                    Dispatch(() => MediaFinishedNaturally?.Invoke());
                }
                else if (!eof)
                {
                    _lastEofReached = false;
                }
                break;

            case "volume" when prop.Format == MpvFormat.Double && prop.Data != IntPtr.Zero:
                double vol = *(double*)prop.Data;
                Volume = vol;
                Dispatch(() => VolumeChanged?.Invoke(vol));
                break;

            case "mute" when prop.Format == MpvFormat.Flag && prop.Data != IntPtr.Zero:
                bool muted = Marshal.ReadInt32(prop.Data) != 0;
                IsMuted = muted;
                Dispatch(() => MuteChanged?.Invoke(muted));
                break;

            case "speed" when prop.Format == MpvFormat.Double && prop.Data != IntPtr.Zero:
                double spd = *(double*)prop.Data;
                Speed = spd;
                Dispatch(() => SpeedChanged?.Invoke(spd));
                break;

            case "media-title" when prop.Format == MpvFormat.String && prop.Data != IntPtr.Zero:
                IntPtr strPtr = Marshal.ReadIntPtr(prop.Data);
                var title = MpvNative.PtrToUtf8String(strPtr);
                if (!string.IsNullOrWhiteSpace(title))
                {
                    CurrentTitle = title;
                    Dispatch(() => TitleChanged?.Invoke(title));
                }
                break;

            case "paused-for-cache" when prop.Format == MpvFormat.Flag && prop.Data != IntPtr.Zero:
                bool buffering = Marshal.ReadInt32(prop.Data) != 0;
                int pct = 0;
                if (MpvNative.TryGetPropertyInt64(_ctx, "cache-buffering-state", out long bufPct))
                    pct = (int)bufPct;
                Dispatch(() => BufferingChanged?.Invoke(buffering, pct));
                break;

            case "cache-buffering-state" when prop.Format == MpvFormat.Int64 && prop.Data != IntPtr.Zero:
                int percent = (int)Marshal.ReadInt64(prop.Data);
                if (MpvNative.TryGetPropertyFlag(_ctx, "paused-for-cache", out bool isBuf) && isBuf)
                    Dispatch(() => BufferingChanged?.Invoke(true, percent));
                break;

            case "track-list/count":
                RefreshTracksAndMetadata();
                break;

            case "aid" when prop.Format == MpvFormat.Int64 && prop.Data != IntPtr.Zero:
                CurrentAudioId = Marshal.ReadInt64(prop.Data);
                RefreshTracksAndMetadata();
                break;

            case "sid" when prop.Format == MpvFormat.Int64 && prop.Data != IntPtr.Zero:
                CurrentSubId = Marshal.ReadInt64(prop.Data);
                RefreshTracksAndMetadata();
                break;

            case "vid" when prop.Format == MpvFormat.Int64 && prop.Data != IntPtr.Zero:
                RefreshTracksAndMetadata();
                break;
        }
    }

    private void HandleEndFile(IntPtr dataPtr)
    {
        if (dataPtr == IntPtr.Zero) return;
        var end = Marshal.PtrToStructure<MpvEventEndFile>(dataPtr);
        // Reason 4 = error, 0 = EOF, 2 = stop, 3 = quit
        if (end.Reason == 4)
        {
            var errMsg = MpvNative.GetErrorString(end.Error);
            HasMedia = false;
            Dispatch(() => MediaEnded?.Invoke($"Oynatma hatası: {errMsg}"));
        }
        else if (end.Reason == 2)
        {
            HasMedia = false;
            Dispatch(() => MediaEnded?.Invoke(null));
        }
    }

    private void HandleLogMessage(IntPtr dataPtr)
    {
        if (dataPtr == IntPtr.Zero) return;
        var log = Marshal.PtrToStructure<MpvEventLogMessage>(dataPtr);
        var prefix = MpvNative.PtrToUtf8String(log.Prefix) ?? "mpv";
        var level = MpvNative.PtrToUtf8String(log.Level) ?? "";
        var text = (MpvNative.PtrToUtf8String(log.Text) ?? "").Trim();
        if (!string.IsNullOrEmpty(text))
        {
            Debug.WriteLine($"[mpv:{prefix}:{level}] {text}");
            if (level is "error" or "fatal")
            {
                Dispatch(() => LogError?.Invoke($"[{prefix}] {text}"));
            }
        }
    }

    public void RefreshTracksAndMetadata()
    {
        if (_ctx == IntPtr.Zero || _disposed) return;

        var title = MpvNative.GetPropertyString(_ctx, "media-title")
                    ?? MpvNative.GetPropertyString(_ctx, "filename")
                    ?? Path.GetFileName(_lastMediaPath);

        int w = MpvNative.TryGetPropertyInt64(_ctx, "video-params/w", out long vw) ? (int)vw : 0;
        int h = MpvNative.TryGetPropertyInt64(_ctx, "video-params/h", out long vh) ? (int)vh : 0;
        var codec = MpvNative.GetPropertyString(_ctx, "video-codec") ?? "";
        var hwdec = MpvNative.GetPropertyString(_ctx, "hwdec-current") ?? "";
        var gamma = MpvNative.GetPropertyString(_ctx, "video-params/gamma") ?? "";
        var primaries = MpvNative.GetPropertyString(_ctx, "video-params/primaries") ?? "";
        double fps = MpvNative.TryGetPropertyDouble(_ctx, "container-fps", out double cfps) ? cfps : 0;

        bool isHdr = gamma.Contains("pq", StringComparison.OrdinalIgnoreCase)
                     || gamma.Contains("hlg", StringComparison.OrdinalIgnoreCase)
                     || primaries.Contains("bt.2020", StringComparison.OrdinalIgnoreCase);

        var meta = new MediaMetadata(title ?? "Aura", w, h, SimplifyCodec(codec), hwdec, isHdr, fps, _currentSourceTag);
        Dispatch(() => MetadataUpdated?.Invoke(meta));

        // Read tracks (and detect HLS multi-variant video qualities when yt-dlp formats aren't present)
        var tracks = new List<TrackInfo>();
        var hlsVideoQualities = new List<QualityOption>();
        string? activeHlsQualityId = null;

        if (MpvNative.TryGetPropertyInt64(_ctx, "track-list/count", out long count) && count > 0)
        {
            for (long i = 0; i < count; i++)
            {
                var type = MpvNative.GetPropertyString(_ctx, $"track-list/{i}/type") ?? "";
                if (type is not ("audio" or "sub" or "video")) continue;

                long id = MpvNative.TryGetPropertyInt64(_ctx, $"track-list/{i}/id", out long tid) ? tid : 0;
                var tTitle = MpvNative.GetPropertyString(_ctx, $"track-list/{i}/title") ?? "";
                var lang = MpvNative.GetPropertyString(_ctx, $"track-list/{i}/lang") ?? "";
                var tCodec = MpvNative.GetPropertyString(_ctx, $"track-list/{i}/codec") ?? "";
                bool selected = MpvNative.TryGetPropertyFlag(_ctx, $"track-list/{i}/selected", out bool sel) && sel;
                bool external = MpvNative.TryGetPropertyFlag(_ctx, $"track-list/{i}/external", out bool ext) && ext;

                tracks.Add(new TrackInfo(id, type, tTitle, lang, SimplifyCodec(tCodec), selected, external));

                if (type == "video")
                {
                    int dh = MpvNative.TryGetPropertyInt64(_ctx, $"track-list/{i}/demux-h", out long th) ? (int)th : 0;
                    double dfps = MpvNative.TryGetPropertyDouble(_ctx, $"track-list/{i}/demux-fps", out double tfps) ? tfps : 0;
                    long bitrate = MpvNative.TryGetPropertyInt64(_ctx, $"track-list/{i}/demux-bitrate", out long tbr) ? tbr : 0;

                    string resLabel = dh switch
                    {
                        >= 2000 => "2160p (4K)",
                        >= 1350 => "1440p (2K)",
                        > 0 => $"{dh}p",
                        _ => !string.IsNullOrWhiteSpace(tTitle) ? tTitle : $"Akış #{id}"
                    };
                    if (bitrate > 0)
                    {
                        double mbps = bitrate / 1_000_000.0;
                        resLabel += mbps >= 1.0 ? $" · {mbps:0.0} Mbps" : $" · {bitrate / 1000} kbps";
                    }

                    string qId = $"mpv_vid_{id}";
                    if (selected) activeHlsQualityId = qId;

                    hlsVideoQualities.Add(new QualityOption(
                        Id: qId,
                        Label: resLabel,
                        Height: dh,
                        Fps: dfps,
                        Codec: SimplifyCodec(tCodec),
                        VideoUrl: null,
                        AudioUrl: null,
                        MpvVideoTrackId: id));
                }
            }
        }

        // If no external yt-dlp qualities exist, expose native HLS/MKV multi-video tracks as selectable qualities
        if (_streamQualities.Count == 0 && hlsVideoQualities.Count > 1)
        {
            var ordered = hlsVideoQualities.OrderByDescending(q => q.Height).ToList();
            _streamQualities = ordered;
            _selectedQualityId = activeHlsQualityId ?? ordered.FirstOrDefault()?.Id;
            Dispatch(() => QualitiesUpdated?.Invoke(ordered, _selectedQualityId));
        }
        else if (_streamQualities.Count > 0 && _streamQualities.All(q => q.MpvVideoTrackId.HasValue) && activeHlsQualityId != null)
        {
            _selectedQualityId = activeHlsQualityId;
            Dispatch(() => QualitiesUpdated?.Invoke(_streamQualities.ToList(), _selectedQualityId));
        }

        Dispatch(() => TracksUpdated?.Invoke(tracks));
    }

    private static string SimplifyCodec(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var lower = raw.ToLowerInvariant();
        if (lower.Contains("hevc") || lower.Contains("h265") || lower.Contains("h.265")) return "HEVC";
        if (lower.Contains("h264") || lower.Contains("h.264") || lower.Contains("avc")) return "H.264";
        if (lower.Contains("av1")) return "AV1";
        if (lower.Contains("vp9")) return "VP9";
        if (lower.Contains("aac")) return "AAC";
        if (lower.Contains("opus")) return "OPUS";
        if (lower.Contains("eac3")) return "DD+";
        if (lower.Contains("ac3")) return "AC3";
        if (lower.Contains("dts")) return "DTS";
        if (lower.Contains("flac")) return "FLAC";
        if (lower.Contains("subrip") || lower.Contains("srt")) return "SRT";
        if (lower.Contains("ass") || lower.Contains("ssa")) return "ASS";
        if (lower.Contains("pgs")) return "PGS";
        var space = raw.IndexOf(' ');
        return space > 0 ? raw[..space].ToUpperInvariant() : raw.ToUpperInvariant();
    }

    private void Dispatch(Action action)
    {
        if (_disposed) return;
        _dispatcher.TryEnqueue(() =>
        {
            if (!_disposed) action();
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPendingResolve();

        var ctx = _ctx;
        _ctx = IntPtr.Zero;
        if (ctx != IntPtr.Zero)
        {
            MpvNative.mpv_wakeup(ctx);
            _eventThread?.Join(500);
            MpvNative.mpv_terminate_destroy(ctx);
        }
    }
}
