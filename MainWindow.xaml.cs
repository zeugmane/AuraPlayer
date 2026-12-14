using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using AuraPlayer.Engine;
using AuraPlayer.Interop;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace AuraPlayer;

public sealed partial class MainWindow : Window
{
    private readonly MpvPlayerEngine _engine;
    private readonly PlaylistManager _playlists;
    private readonly DispatcherTimer _hudHideTimer;
    private readonly DispatcherTimer _osdHideTimer;
    private readonly string? _initialMedia;

    private bool _isPointerOverHud;
    private bool _isPointerOverDrawer;
    private bool _isSyncingPlaylistSelector;
    private bool _isDraggingHud;
    private bool _webViewInitialized;
    private bool _snifferAutoLaunched;
    private string _snifferOriginUrl = string.Empty;
    private readonly List<ResolvedStream> _capturedStreams = [];
    private Point _hudDragStart;
    private double _hudOffsetX;
    private double _hudOffsetY;
    private double _hudStartOffsetX;
    private double _hudStartOffsetY;

    private bool _isScrubbing;
    private bool _showRemainingTime = true;
    private bool _isSyncingVolume;
    private bool _isDialogOpen;
    private bool _hudVisible = true;
    private DateTime _lastMouseMove = DateTime.UtcNow;

    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx", ".sup", ".smi"
    };

    private static readonly string DiagLogPath = Path.Combine(Path.GetTempPath(), "aura_player.log");

    private static void LogDiag(string message)
    {
        try
        {
            File.AppendAllText(DiagLogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    public MainWindow(string? initialMedia = null)
    {
        try { File.WriteAllText(DiagLogPath, $"=== AuraPlayer session {DateTime.Now:O} ==={Environment.NewLine}"); } catch { }
        _initialMedia = initialMedia;
        InitializeComponent();
        LogDiag("InitializeComponent OK");

        WindowHelper.ConfigureBorderlessMacStyle(this, 1140, 668);
        LogDiag("ConfigureBorderlessMacStyle OK");

        _engine = new MpvPlayerEngine(DispatcherQueue);
        _playlists = new PlaylistManager();
        _playlists.Changed += RefreshPlaylistUi;
        WireEngineEvents();
        BuildSpeedMenu();
        RefreshPlaylistUi();

        _hudHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _hudHideTimer.Tick += HudHideTimer_Tick;
        _hudHideTimer.Start();

        _osdHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _osdHideTimer.Tick += (_, _) =>
        {
            _osdHideTimer.Stop();
            OsdPill.Opacity = 0;
        };

        RootGrid.Loaded += RootGrid_Loaded;
        Closed += MainWindow_Closed;
    }

    private async void RootGrid_Loaded(object sender, RoutedEventArgs e)
    {
        LogDiag($"RootGrid_Loaded ActualSize={RootGrid.ActualWidth}x{RootGrid.ActualHeight}");
        try
        {
            double scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
            int w = (int)Math.Max(128, RootGrid.ActualWidth * scale);
            int h = (int)Math.Max(128, RootGrid.ActualHeight * scale);
            LogDiag($"Calling _engine.Initialize({w}, {h}) on background thread...");
            await Task.Run(() => _engine.Initialize(w, h));
            LogDiag($"Engine initialized ({w}x{h})");

            if (!string.IsNullOrWhiteSpace(_initialMedia))
            {
                LogDiag($"Loading initial media: {_initialMedia}");
                _engine.LoadMedia(_initialMedia);
            }
        }
        catch (Exception ex)
        {
            LogDiag($"Engine init ERROR: {ex}");
            ShowOsd("\uE783", $"Motor hatası: {ex.Message}");
        }

        RootGrid.Focus(FocusState.Programmatic);
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _hudHideTimer.Stop();
        _osdHideTimer.Stop();
        _engine.Dispose();
    }

    private void WireEngineEvents()
    {
        _engine.SwapChainChanged += OnSwapChainChanged;
        _engine.PositionChanged += OnPositionChanged;
        _engine.DurationChanged += OnDurationChanged;
        _engine.CacheDurationChanged += OnCacheDurationChanged;
        _engine.PauseChanged += OnPauseChanged;
        _engine.VolumeChanged += OnVolumeChanged;
        _engine.MuteChanged += OnMuteChanged;
        _engine.SpeedChanged += OnSpeedChanged;
        _engine.TitleChanged += OnTitleChanged;
        _engine.BufferingChanged += OnBufferingChanged;
        _engine.MetadataUpdated += OnMetadataUpdated;
        _engine.TracksUpdated += OnTracksUpdated;
        _engine.QualitiesUpdated += OnQualitiesUpdated;
        _engine.WebSnifferRequested += OnWebSnifferRequested;
        _engine.MediaLoading += OnMediaLoading;
        _engine.MediaLoaded += OnMediaLoaded;
        _engine.MediaFinishedNaturally += OnMediaFinishedNaturally;
        _engine.MediaEnded += OnMediaEnded;
        _engine.LogInit += msg => LogDiag(msg);
        _engine.LogError += msg =>
        {
            LogDiag($"MPV_ERROR: {msg}");
            if (msg.Contains("ytdl", StringComparison.OrdinalIgnoreCase))
            {
                ShowOsd("\uE783", "Akış alınamadı (yt-dlp)");
            }
        };
    }

    #region SwapChain & DPI Composition

    private void OnSwapChainChanged(IntPtr swapChainPtr)
    {
        if (swapChainPtr == IntPtr.Zero) return;

        int hr = SwapChainInterop.AttachSwapChain(VideoSwapChainPanel, swapChainPtr);
        LogDiag($"AttachSwapChain ptr=0x{swapChainPtr.ToInt64():X} hr=0x{hr:X8}");
        if (hr >= 0)
        {
            int hrScale = SwapChainInterop.ApplyCompositionScale(
                swapChainPtr,
                VideoSwapChainPanel.CompositionScaleX,
                VideoSwapChainPanel.CompositionScaleY);
            LogDiag($"ApplyCompositionScale ({VideoSwapChainPanel.CompositionScaleX:F2}x{VideoSwapChainPanel.CompositionScaleY:F2}) hr=0x{hrScale:X8}");
        }
    }

    private void VideoSwapChainPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateSwapChainSizeAndScale();
        ClampHudWithinWindow();
    }

    private void VideoSwapChainPanel_CompositionScaleChanged(SwapChainPanel sender, object args)
    {
        UpdateSwapChainSizeAndScale();
    }

    private void UpdateSwapChainSizeAndScale()
    {
        if (_engine is null || !_engine.IsInitialized) return;

        float sx = VideoSwapChainPanel.CompositionScaleX > 0 ? VideoSwapChainPanel.CompositionScaleX : 1f;
        float sy = VideoSwapChainPanel.CompositionScaleY > 0 ? VideoSwapChainPanel.CompositionScaleY : 1f;
        int w = (int)Math.Round(VideoSwapChainPanel.ActualWidth * sx);
        int h = (int)Math.Round(VideoSwapChainPanel.ActualHeight * sy);

        if (w >= 16 && h >= 16)
        {
            _engine.UpdateCompositionSize(w, h);
        }

        if (_engine.CurrentSwapChainPtr != IntPtr.Zero)
        {
            SwapChainInterop.ApplyCompositionScale(_engine.CurrentSwapChainPtr, sx, sy);
        }
    }

    #endregion

    #region Engine Event Handlers

    private void OnMediaLoading(string label)
    {
        WelcomeLayer.Visibility = Visibility.Collapsed;
        VideoStage.Visibility = Visibility.Visible;
        VideoStage.Opacity = 1;
        FloatingHudBorder.Visibility = Visibility.Visible;

        LoadingText.Text = label;
        LoadingPill.Visibility = Visibility.Visible;
        LoadingRing.IsActive = true;
        ShowHud(resetTimer: true);
    }

    private void OnMediaLoaded()
    {
        LogDiag($"MediaLoaded duration={_engine.Duration:F2}s swapChain=0x{_engine.CurrentSwapChainPtr.ToInt64():X}");
        LoadingPill.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = false;
        WelcomeLayer.Visibility = Visibility.Collapsed;
        VideoStage.Visibility = Visibility.Visible;
        VideoStage.Opacity = 1;
        FloatingHudBorder.Visibility = Visibility.Visible;
        UpdateSwapChainSizeAndScale();
        ShowHud(resetTimer: true);

        _playlists.UpdateCurrentItemMetadata(_engine.CurrentTitle, _engine.CurrentSourceTag, _engine.Duration);
    }

    private void OnMediaFinishedNaturally()
    {
        var next = _playlists.GetNextItem(isAutoAdvance: true);
        if (next != null)
        {
            var playbackList = _playlists.GetPlaybackPlaylist();
            PlayPlaylistItem(playbackList.Id, next);
            ShowOsd("\uE893", $"Sıradaki: {next.DisplayTitle}");
        }
    }

    private void OnMediaEnded(string? errorMessage)
    {
        LoadingPill.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = false;

        if (!string.IsNullOrEmpty(errorMessage))
        {
            ShowOsd("\uE783", errorMessage);
            if (!_engine.HasMedia)
            {
                WelcomeLayer.Visibility = Visibility.Visible;
                VideoStage.Visibility = Visibility.Collapsed;
                FloatingHudBorder.Visibility = Visibility.Collapsed;
                MediaTitleText.Text = "Aura";
                MediaBadgePill.Visibility = Visibility.Collapsed;
                HdrBadgePill.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnPositionChanged(double pos)
    {
        if (_isScrubbing) return;
        UpdateTimeUi(pos, _engine.Duration, _engine.CacheDuration);
    }

    private void OnDurationChanged(double dur)
    {
        if (_isScrubbing) return;
        UpdateTimeUi(_engine.Position, dur, _engine.CacheDuration);
    }

    private void OnCacheDurationChanged(double cacheDur)
    {
        if (_isScrubbing) return;
        UpdateTimeUi(_engine.Position, _engine.Duration, cacheDur);
    }

    private void OnPauseChanged(bool paused)
    {
        PlayPauseIcon.Glyph = paused ? "\uE768" : "\uE769"; // Play / Pause
        if (paused)
        {
            ShowHud(resetTimer: true);
        }
    }

    private void OnVolumeChanged(double vol)
    {
        _isSyncingVolume = true;
        VolumeSlider.Value = Math.Clamp(vol, 0, 150);
        _isSyncingVolume = false;
        UpdateVolumeIcon();
    }

    private void OnMuteChanged(bool muted)
    {
        UpdateVolumeIcon();
    }

    private void OnSpeedChanged(double speed)
    {
        SpeedLabel.Text = $"{speed:0.##}x";
        UpdateSpeedMenuChecks(speed);
    }

    private void OnTitleChanged(string title)
    {
        MediaTitleText.Text = title;
        Title = $"{title} — Aura";
    }

    private void OnBufferingChanged(bool isBuffering, int percent)
    {
        if (isBuffering)
        {
            LoadingText.Text = percent > 0 ? $"Önbelleğe alınıyor... %{percent}" : "Önbelleğe alınıyor...";
            LoadingPill.Visibility = Visibility.Visible;
            LoadingRing.IsActive = true;
        }
        else if (_engine.HasMedia)
        {
            LoadingPill.Visibility = Visibility.Collapsed;
            LoadingRing.IsActive = false;
        }
    }

    private void OnMetadataUpdated(MediaMetadata meta)
    {
        if (!string.IsNullOrWhiteSpace(meta.Title))
        {
            MediaTitleText.Text = meta.Title;
            Title = $"{meta.Title} — Aura";
        }

        var badges = new List<string>();
        if (!string.IsNullOrWhiteSpace(meta.SourceTag)) badges.Add(meta.SourceTag);
        if (meta.VideoHeight >= 2100) badges.Add("4K");
        else if (meta.VideoHeight >= 1400) badges.Add("1440p");
        else if (meta.VideoHeight >= 1000) badges.Add("1080p");
        else if (meta.VideoHeight >= 700) badges.Add("720p");
        else if (meta.VideoHeight > 0) badges.Add($"{meta.VideoHeight}p");

        if (!string.IsNullOrWhiteSpace(meta.VideoCodec)) badges.Add(meta.VideoCodec);
        if (!string.IsNullOrWhiteSpace(meta.HwDec) && meta.HwDec != "no") badges.Add("HW");

        if (badges.Count > 0)
        {
            MediaBadgeText.Text = string.Join(" · ", badges);
            MediaBadgePill.Visibility = Visibility.Visible;
        }
        else
        {
            MediaBadgePill.Visibility = Visibility.Collapsed;
        }

        HdrBadgePill.Visibility = meta.IsHdr ? Visibility.Visible : Visibility.Collapsed;
        _playlists.UpdateCurrentItemMetadata(meta.Title, meta.SourceTag, _engine.Duration);
    }

    private void OnTracksUpdated(IReadOnlyList<TrackInfo> tracks)
    {
        TracksFlyout.Items.Clear();

        var audioTracks = tracks.Where(t => t.Type == "audio").ToList();
        var subTracks = tracks.Where(t => t.Type == "sub").ToList();

        // Audio section
        var audioHeader = new MenuFlyoutItem { Text = "SES KANALLARI", IsEnabled = false };
        TracksFlyout.Items.Add(audioHeader);

        if (audioTracks.Count == 0)
        {
            TracksFlyout.Items.Add(new MenuFlyoutItem { Text = "Ses kanalı yok", IsEnabled = false });
        }
        else
        {
            foreach (var track in audioTracks)
            {
                var item = new ToggleMenuFlyoutItem
                {
                    Text = track.DisplayName,
                    IsChecked = track.IsSelected
                };
                long id = track.Id;
                item.Click += (_, _) =>
                {
                    _engine.SetAudioTrack(id);
                    ShowOsd("\uE767", $"Ses: {track.DisplayName}");
                };
                TracksFlyout.Items.Add(item);
            }
        }

        TracksFlyout.Items.Add(new MenuFlyoutSeparator());

        // Subtitles section
        var subHeader = new MenuFlyoutItem { Text = "ALTYAZILAR", IsEnabled = false };
        TracksFlyout.Items.Add(subHeader);

        bool anySubSelected = subTracks.Any(t => t.IsSelected);
        var subOff = new ToggleMenuFlyoutItem
        {
            Text = "Kapalı",
            IsChecked = !anySubSelected
        };
        subOff.Click += (_, _) =>
        {
            _engine.SetSubtitleTrack(0);
            ShowOsd("\uED1E", "Altyazı: Kapalı");
        };
        TracksFlyout.Items.Add(subOff);

        foreach (var track in subTracks)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = track.DisplayName,
                IsChecked = track.IsSelected
            };
            long id = track.Id;
            item.Click += (_, _) =>
            {
                _engine.SetSubtitleTrack(id);
                ShowOsd("\uED1E", $"Altyazı: {track.DisplayName}");
            };
            TracksFlyout.Items.Add(item);
        }

        TracksFlyout.Items.Add(new MenuFlyoutSeparator());

        var loadSubItem = new MenuFlyoutItem
        {
            Text = "Harici altyazı ekle (.srt, .ass)...",
            Icon = new FontIcon { Glyph = "\uE710" }
        };
        loadSubItem.Click += async (_, _) => await PickAndLoadSubtitleAsync();
        TracksFlyout.Items.Add(loadSubItem);
    }

    private void OnQualitiesUpdated(IReadOnlyList<QualityOption> qualities, string? selectedId)
    {
        LogDiag($"QualitiesUpdated count={qualities.Count} selected={selectedId} options=[{string.Join(", ", qualities.Select(q => q.Label))}]");
        QualityFlyout.Items.Clear();

        if (qualities.Count <= 1)
        {
            QualityButton.Visibility = Visibility.Collapsed;
            return;
        }

        QualityButton.Visibility = Visibility.Visible;

        var header = new MenuFlyoutItem { Text = "VİDEO KALİTESİ", IsEnabled = false };
        QualityFlyout.Items.Add(header);

        string shortBadge = "Oto";
        foreach (var q in qualities)
        {
            bool isSelected = q.Id == selectedId;
            if (isSelected)
            {
                shortBadge = q.IsAudioOnly
                    ? "Ses"
                    : q.Height switch
                    {
                        >= 2000 => "4K",
                        >= 1350 => "2K",
                        > 0 => $"{q.Height}p",
                        _ => "Oto"
                    };
            }

            var item = new ToggleMenuFlyoutItem
            {
                Text = q.Label,
                IsChecked = isSelected
            };
            var target = q;
            item.Click += (_, _) =>
            {
                _engine.SwitchQuality(target);
                ShowOsd("\uE7F4", $"Kalite: {target.Label}");
            };
            QualityFlyout.Items.Add(item);
        }

        QualityLabel.Text = shortBadge;
    }

    private async void OnWebSnifferRequested(string url)
    {
        LoadingPill.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = false;
        ShowOsd("\uE774", "Web Video Yakalayıcı açılıyor...");
        await OpenWebSnifferAsync(url, autoPlayOnCapture: true);
    }

    #endregion

    #region Time & Custom Scrubber Bar

    private void UpdateTimeUi(double pos, double dur, double cacheDur)
    {
        ElapsedTimeText.Text = FormatTime(pos);

        if (dur > 0)
        {
            RemainingTimeText.Text = _showRemainingTime
                ? $"-{FormatTime(Math.Max(0, dur - pos))}"
                : FormatTime(dur);
        }
        else
        {
            RemainingTimeText.Text = "CANLI";
        }

        double width = SeekBarContainer.ActualWidth;
        if (width <= 0) return;

        double ratio = dur > 0 ? Math.Clamp(pos / dur, 0, 1) : 0;
        double fillW = width * ratio;
        SeekTrackFill.Width = fillW;
        SeekThumb.Translation = new Vector3((float)Math.Clamp(fillW - 6, -6, width - 6), 0f, 0f);

        if (dur > 0 && cacheDur > 0)
        {
            double cacheRatio = Math.Clamp((pos + cacheDur) / dur, 0, 1);
            SeekTrackCache.Width = width * cacheRatio;
        }
        else
        {
            SeekTrackCache.Width = 0;
        }
    }

    private void SeekBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_engine is null) return;
        UpdateTimeUi(_engine.Position, _engine.Duration, _engine.CacheDuration);
    }

    private void SeekBar_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        SeekTrackBase.Height = 6;
        SeekTrackCache.Height = 6;
        SeekTrackFill.Height = 6;
        SeekTrackBase.CornerRadius = new CornerRadius(3);
        SeekTrackCache.CornerRadius = new CornerRadius(3);
        SeekTrackFill.CornerRadius = new CornerRadius(3);
        SeekThumb.Opacity = 1;
        UpdateSeekHoverPreview(e.GetCurrentPoint(SeekBarContainer).Position.X);
    }

    private void SeekBar_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_isScrubbing)
        {
            SeekTrackBase.Height = 4;
            SeekTrackCache.Height = 4;
            SeekTrackFill.Height = 4;
            SeekTrackBase.CornerRadius = new CornerRadius(2);
            SeekTrackCache.CornerRadius = new CornerRadius(2);
            SeekTrackFill.CornerRadius = new CornerRadius(2);
            SeekThumb.Opacity = 0;
            SeekPreviewPill.Visibility = Visibility.Collapsed;
        }
    }

    private void SeekBar_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        if (_engine.Duration <= 0) return;

        _isScrubbing = true;
        SeekBarContainer.CapturePointer(e.Pointer);
        double x = e.GetCurrentPoint(SeekBarContainer).Position.X;
        ScrubToX(x);
    }

    private void SeekBar_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        double x = e.GetCurrentPoint(SeekBarContainer).Position.X;
        UpdateSeekHoverPreview(x);

        if (_isScrubbing)
        {
            e.Handled = true;
            ScrubToX(x);
        }
    }

    private void SeekBar_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isScrubbing) return;
        e.Handled = true;

        double x = e.GetCurrentPoint(SeekBarContainer).Position.X;
        ScrubToX(x);
        _isScrubbing = false;
        SeekBarContainer.ReleasePointerCapture(e.Pointer);
        SeekPreviewPill.Visibility = Visibility.Collapsed;
    }

    private void ScrubToX(double x)
    {
        double width = SeekBarContainer.ActualWidth;
        if (width <= 0 || _engine.Duration <= 0) return;

        double ratio = Math.Clamp(x / width, 0, 1);
        double targetSec = ratio * _engine.Duration;
        UpdateTimeUi(targetSec, _engine.Duration, _engine.CacheDuration);
        _engine.SeekAbsolute(targetSec);
    }

    private void UpdateSeekHoverPreview(double x)
    {
        double width = SeekBarContainer.ActualWidth;
        if (width <= 0 || _engine.Duration <= 0)
        {
            SeekPreviewPill.Visibility = Visibility.Collapsed;
            return;
        }

        double ratio = Math.Clamp(x / width, 0, 1);
        double hoverSec = ratio * _engine.Duration;
        SeekPreviewText.Text = FormatTime(hoverSec);
        SeekPreviewPill.Visibility = Visibility.Visible;
        SeekPreviewPill.Translation = new Vector3((float)Math.Clamp(x - 24, 0, Math.Max(0, width - 52)), 0f, 0f);
    }

    private void RemainingTimeText_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        _showRemainingTime = !_showRemainingTime;
        UpdateTimeUi(_engine.Position, _engine.Duration, _engine.CacheDuration);
    }

    private static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            return "00:00";

        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    #endregion

    #region Auto-Hiding & Draggable Floating IINA HUD

    private void ShowHud(bool resetTimer = true)
    {
        if (resetTimer) _lastMouseMove = DateTime.UtcNow;

        if (!_hudVisible)
        {
            _hudVisible = true;
        }

        TopBarOverlay.Opacity = 1;
        TopBarOverlay.IsHitTestVisible = true;

        if (_engine.HasMedia)
        {
            FloatingHudBorder.Opacity = 1;
            FloatingHudBorder.IsHitTestVisible = true;
        }
    }

    private void HideHud()
    {
        if (!_engine.HasMedia || _engine.IsPaused || _isPointerOverHud || _isPointerOverDrawer || _isDraggingHud || _isScrubbing || _isDialogOpen || WebSnifferOverlay.Visibility == Visibility.Visible)
            return;

        _hudVisible = false;
        TopBarOverlay.Opacity = 0;
        TopBarOverlay.IsHitTestVisible = false;
        FloatingHudBorder.Opacity = 0;
        FloatingHudBorder.IsHitTestVisible = false;
    }

    private void HudHideTimer_Tick(object? sender, object e)
    {
        if (!_engine.HasMedia || _engine.IsPaused || _isPointerOverHud || _isPointerOverDrawer || _isDraggingHud || _isScrubbing || _isDialogOpen || WebSnifferOverlay.Visibility == Visibility.Visible)
            return;

        if ((DateTime.UtcNow - _lastMouseMove).TotalSeconds >= 2.5)
        {
            HideHud();
        }
    }

    private void RootGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        ShowHud(resetTimer: true);
    }

    private void RootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_engine.HasMedia && !_engine.IsPaused && !_isDraggingHud && !_isScrubbing)
        {
            _lastMouseMove = DateTime.UtcNow.AddSeconds(-2.0);
        }
    }

    private void FloatingHud_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOverHud = true;
        ShowHud(resetTimer: true);
    }

    private void FloatingHud_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOverHud = false;
        _lastMouseMove = DateTime.UtcNow;
    }

    private void FloatingHud_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // Only start dragging the floating pill if clicking its glass body / handle (not buttons/sliders)
        if (e.OriginalSource is DependencyObject src && IsInteractiveChild(src))
            return;

        var pt = e.GetCurrentPoint(RootGrid);
        if (!pt.Properties.IsLeftButtonPressed) return;

        _isDraggingHud = true;
        _hudDragStart = pt.Position;
        _hudStartOffsetX = _hudOffsetX;
        _hudStartOffsetY = _hudOffsetY;
        FloatingHudBorder.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void FloatingHud_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingHud) return;
        var pos = e.GetCurrentPoint(RootGrid).Position;
        _hudOffsetX = _hudStartOffsetX + (pos.X - _hudDragStart.X);
        _hudOffsetY = _hudStartOffsetY + (pos.Y - _hudDragStart.Y);
        ClampHudWithinWindow();
        e.Handled = true;
    }

    private void FloatingHud_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingHud) return;
        _isDraggingHud = false;
        FloatingHudBorder.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void HudDragHandle_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        _hudOffsetX = 0;
        _hudOffsetY = 0;
        FloatingHudBorder.Translation = Vector3.Zero;
        ShowOsd("\uE762", "Kontrol paneli ortalandı");
    }

    private void ClampHudWithinWindow()
    {
        double winW = RootGrid.ActualWidth;
        double winH = RootGrid.ActualHeight;
        double hudW = FloatingHudBorder.ActualWidth > 0 ? FloatingHudBorder.ActualWidth : 560;
        double hudH = FloatingHudBorder.ActualHeight > 0 ? FloatingHudBorder.ActualHeight : 112;

        // Shrink HUD width smoothly on narrow/PiP windows
        double targetW = Math.Clamp(winW - 36, 320, 560);
        if (Math.Abs(FloatingHudBorder.Width - targetW) > 1)
            FloatingHudBorder.Width = targetW;

        double maxDx = Math.Max(0, (winW - hudW) / 2.0 - 12);
        double minDy = -Math.Max(0, winH - hudH - 84);
        double maxDy = 12;

        _hudOffsetX = Math.Clamp(_hudOffsetX, -maxDx, maxDx);
        _hudOffsetY = Math.Clamp(_hudOffsetY, minDy, maxDy);
        FloatingHudBorder.Translation = new Vector3((float)_hudOffsetX, (float)_hudOffsetY, 0f);
    }

    private static bool IsInteractiveChild(DependencyObject obj)
    {
        var cur = obj;
        while (cur != null)
        {
            if (cur is Button || cur is Slider) return true;
            if (cur is FrameworkElement fe && (fe.Name == "SeekBarContainer" || fe.Name == "RemainingTimeText"))
                return true;
            if (cur is FrameworkElement fe2 && fe2.Name == "FloatingHudBorder")
                return false;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    #endregion

    #region macOS Traffic Lights & Window Chrome

    private void TrafficLightsPanel_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        CloseGlyph.Opacity = 1;
        MinimizeGlyph.Opacity = 1;
        FullscreenGlyph.Opacity = 1;
    }

    private void TrafficLightsPanel_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        CloseGlyph.Opacity = 0;
        MinimizeGlyph.Opacity = 0;
        FullscreenGlyph.Opacity = 0;
    }

    private void CloseTrafficLight_Pressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        Close();
    }

    private void MinimizeTrafficLight_Pressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        WindowHelper.Minimize(this);
    }

    private void FullscreenTrafficLight_Pressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        ToggleFullscreen();
    }

    private void TitleBarDragArea_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(TitleBarDragArea).Properties.IsLeftButtonPressed)
        {
            WindowHelper.BeginDragWindow(this);
        }
    }

    private void TitleBarDragArea_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        ToggleFullscreen();
    }

    private void VideoInputSurface_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(VideoInputSurface).Properties;
        if (props.IsLeftButtonPressed)
        {
            // Allow dragging the borderless window smoothly by holding & dragging the video (IINA feature)
            // Single click toggles play/pause only if not dragging
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
            {
                _engine.TogglePause();
                ShowOsd(_engine.IsPaused ? "\uE768" : "\uE769", _engine.IsPaused ? "Oynatılıyor" : "Duraklatıldı");
            }
        }
    }

    private void VideoInputSurface_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        // Revert the single-click pause toggle from the first tap, then toggle fullscreen
        _engine.TogglePause();
        ToggleFullscreen();
    }

    #endregion

    #region Playback Controls & Flyouts

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        _engine.TogglePause();
    }

    private void SeekBackButton_Click(object sender, RoutedEventArgs e)
    {
        _engine.SeekRelative(-10);
        ShowOsd("\uED3C", "-10 sn");
    }

    private void SeekForwardButton_Click(object sender, RoutedEventArgs e)
    {
        _engine.SeekRelative(10);
        ShowOsd("\uED3D", "+10 sn");
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        _engine.ToggleMute();
        ShowOsd(_engine.IsMuted ? "\uE767" : "\uE74F", _engine.IsMuted ? "Ses Açıldı" : "Sessize Alındı");
    }

    private void VolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_isSyncingVolume || _engine is null || !_engine.IsInitialized) return;
        _engine.SetVolume(e.NewValue);
        UpdateVolumeIcon();
        ShowOsd(GetVolumeGlyph(), $"Ses: {(int)Math.Round(e.NewValue)}%");
    }

    private void UpdateVolumeIcon()
    {
        VolumeIcon.Glyph = GetVolumeGlyph();
    }

    private string GetVolumeGlyph()
    {
        if (_engine.IsMuted || _engine.Volume <= 0.1) return "\uE74F"; // Mute
        if (_engine.Volume < 35) return "\uE993";
        if (_engine.Volume < 75) return "\uE994";
        return "\uE995";
    }

    private void BuildSpeedMenu()
    {
        double[] speeds = [0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0];
        foreach (double spd in speeds)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = spd == 1.0 ? "1.0x (Normal)" : $"{spd:0.##}x",
                IsChecked = spd == 1.0,
                Tag = spd
            };
            double target = spd;
            item.Click += (_, _) =>
            {
                _engine.SetSpeed(target);
                ShowOsd("\uEC4A", $"Hız: {target:0.##}x");
            };
            SpeedFlyout.Items.Add(item);
        }
    }

    private void UpdateSpeedMenuChecks(double activeSpeed)
    {
        foreach (var obj in SpeedFlyout.Items)
        {
            if (obj is ToggleMenuFlyoutItem item && item.Tag is double spd)
            {
                item.IsChecked = Math.Abs(spd - activeSpeed) < 0.01;
            }
        }
    }

    private void ScreenshotButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_engine.HasMedia) return;
        _engine.TakeScreenshot();
        ShowOsd("\uE722", "Ekran görüntüsü kaydedildi (Resimler/Aura Screenshots)");
    }

    private void ToggleFullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        bool isFs = WindowHelper.ToggleFullscreen(this);
        FullscreenIcon.Glyph = isFs ? "\uE73F" : "\uE740";
        ShowOsd(isFs ? "\uE740" : "\uE73F", isFs ? "Tam Ekran" : "Pencere Modu");
    }

    private void TogglePip_Click(object sender, RoutedEventArgs e)
    {
        bool isPip = WindowHelper.ToggleCompactOverlay(this);
        ShowOsd("\uE8A7", isPip ? "Mini Oynatıcı (PiP)" : "Normal Görünüm");
    }

    private void ToggleAlwaysOnTop_Click(object sender, RoutedEventArgs e)
    {
        bool pinned = WindowHelper.ToggleAlwaysOnTop(this);
        PinIcon.Foreground = pinned
            ? new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 96, 165, 250))
            : new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(238, 245, 245, 247));
        ShowOsd("\uE718", pinned ? "Her Zaman Üstte: Açık" : "Her Zaman Üstte: Kapalı");
    }

    #endregion

    #region Open File, Subtitle & YouTube/URL Dialog

    private async void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        await PickAndLoadMediaAsync();
    }

    private void QuickUrlAddToList_Click(object sender, RoutedEventArgs e)
    {
        var raw = QuickUrlBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        var normalized = StreamResolver.NormalizeUrl(raw);
        if (StreamResolver.IsWebUrl(normalized) || File.Exists(normalized))
        {
            var added = _playlists.AddItemToActive(normalized);
            QuickUrlBox.Text = string.Empty;
            ShowOsd("\uE710", $"'{_playlists.ActivePlaylist.Name}' listesine eklendi");
            if (PlaylistDrawer.Visibility == Visibility.Collapsed)
            {
                OpenPlaylistDrawer();
            }
        }
        else
        {
            ShowOsd("\uE783", "Geçerli bir video linki veya dosya yolu girin");
        }
    }

    private void QuickUrlPlay_Click(object sender, RoutedEventArgs e)
    {
        PlayFromQuickUrlBox();
    }

    private void QuickUrlBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            PlayFromQuickUrlBox();
        }
    }

    private void PlayFromQuickUrlBox()
    {
        var raw = QuickUrlBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        var normalized = StreamResolver.NormalizeUrl(raw);
        if (StreamResolver.IsWebUrl(normalized) || File.Exists(normalized))
        {
            QuickUrlBox.Text = string.Empty;
            RootGrid.Focus(FocusState.Programmatic);
            _engine.LoadMedia(normalized);
        }
        else
        {
            ShowOsd("\uE783", "Geçerli bir video linki veya dosya yolu girin");
        }
    }

    private async void OpenUrl_Click(object sender, RoutedEventArgs e)
    {
        await ShowOpenUrlDialogAsync();
    }

    private async Task PickAndLoadMediaAsync()
    {
        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.VideosLibrary
        };

        string[] exts =
        [
            ".mkv", ".mp4", ".mov", ".webm", ".avi", ".wmv", ".m4v", ".ts", ".m2ts", ".flv", ".ogv", ".3gp",
            ".mp3", ".flac", ".wav", ".aac", ".ogg", ".m4a", ".opus", ".m3u8"
        ];
        foreach (var ext in exts) picker.FileTypeFilter.Add(ext);
        picker.FileTypeFilter.Add("*");

        InitializeWithWindow.Initialize(picker, WindowHelper.GetHwnd(this));
        var file = await picker.PickSingleFileAsync();
        if (file != null)
        {
            _engine.LoadMedia(file.Path);
        }
    }

    private async Task PickAndLoadSubtitleAsync()
    {
        if (!_engine.HasMedia) return;

        var picker = new FileOpenPicker
        {
            ViewMode = PickerViewMode.List,
            SuggestedStartLocation = PickerLocationId.VideosLibrary
        };
        foreach (var ext in SubtitleExtensions) picker.FileTypeFilter.Add(ext);

        InitializeWithWindow.Initialize(picker, WindowHelper.GetHwnd(this));
        var file = await picker.PickSingleFileAsync();
        if (file != null)
        {
            _engine.AddExternalSubtitle(file.Path);
            ShowOsd("\uED1E", $"Altyazı eklendi: {file.Name}");
        }
    }

    private async Task ShowOpenUrlDialogAsync(string? prefill = null)
    {
        if (_isDialogOpen) return;
        _isDialogOpen = true;
        ShowHud(resetTimer: true);

        try
        {
            string initialUrl = prefill ?? string.Empty;
            if (string.IsNullOrWhiteSpace(initialUrl))
            {
                try
                {
                    var clip = Clipboard.GetContent();
                    if (clip.Contains(StandardDataFormats.Text))
                    {
                        var text = StreamResolver.NormalizeUrl((await clip.GetTextAsync()).Trim());
                        if (StreamResolver.IsWebUrl(text))
                        {
                            initialUrl = text;
                        }
                    }
                }
                catch { /* ignore clipboard access errors */ }
            }

            var urlBox = new TextBox
            {
                PlaceholderText = "YouTube, X, Twitch, TikTok, .m3u8 veya herhangi bir video sayfası linki",
                Text = initialUrl,
                Width = 440
            };

            var qualityCombo = new ComboBox
            {
                Header = "Akış Kalitesi",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                SelectedIndex = 0
            };
            qualityCombo.Items.Add(new ComboBoxItem { Content = "En İyi Kalite (4K / HDR)", Tag = "bestvideo[height<=?2160]+bestaudio/best" });
            qualityCombo.Items.Add(new ComboBoxItem { Content = "1080p Full HD", Tag = "bestvideo[height<=?1080]+bestaudio/best" });
            qualityCombo.Items.Add(new ComboBoxItem { Content = "720p HD", Tag = "bestvideo[height<=?720]+bestaudio/best" });
            qualityCombo.Items.Add(new ComboBoxItem { Content = "480p (Düşük Veri)", Tag = "bestvideo[height<=?480]+bestaudio/best" });
            qualityCombo.Items.Add(new ComboBoxItem { Content = "Sadece Ses (Müzik)", Tag = "bestaudio/best" });

            var cookiesCombo = new ComboBox
            {
                Header = "Tarayıcı Çerezleri (İsteğe bağlı — giriş/yaş sınırı gereken siteler için)",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                SelectedIndex = 0
            };
            cookiesCombo.Items.Add(new ComboBoxItem { Content = "Kullanma (Varsayılan)", Tag = "" });
            cookiesCombo.Items.Add(new ComboBoxItem { Content = "Microsoft Edge", Tag = "edge" });
            cookiesCombo.Items.Add(new ComboBoxItem { Content = "Google Chrome", Tag = "chrome" });
            cookiesCombo.Items.Add(new ComboBoxItem { Content = "Brave", Tag = "brave" });
            cookiesCombo.Items.Add(new ComboBoxItem { Content = "Firefox", Tag = "firefox" });

            var panel = new StackPanel { Spacing = 14 };
            panel.Children.Add(urlBox);
            panel.Children.Add(qualityCombo);
            panel.Children.Add(cookiesCombo);

            var dialog = new ContentDialog
            {
                Title = "Herhangi Bir Linkten Video Aç",
                Content = panel,
                PrimaryButtonText = "Oynat",
                SecondaryButtonText = "Listeye Ekle",
                CloseButtonText = "İptal",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot,
                RequestedTheme = ElementTheme.Dark
            };

            urlBox.SelectAll();
            var result = await dialog.ShowAsync();
            if (!string.IsNullOrWhiteSpace(urlBox.Text))
            {
                var fmt = (qualityCombo.SelectedItem as ComboBoxItem)?.Tag as string
                          ?? "bestvideo[height<=?2160]+bestaudio/best";
                var cookies = (cookiesCombo.SelectedItem as ComboBoxItem)?.Tag as string;
                var cleanCookies = string.IsNullOrWhiteSpace(cookies) ? null : cookies;

                if (result == ContentDialogResult.Primary)
                {
                    _playlists.ClearPlayingMarker();
                    _engine.LoadMedia(urlBox.Text.Trim(), fmt, cleanCookies);
                }
                else if (result == ContentDialogResult.Secondary)
                {
                    _playlists.AddItemToActive(urlBox.Text.Trim(), qualityFormat: fmt, cookiesBrowser: cleanCookies);
                    ShowOsd("\uE710", $"'{_playlists.ActivePlaylist.Name}' listesine eklendi");
                    OpenPlaylistDrawer();
                }
            }
        }
        finally
        {
            _isDialogOpen = false;
            RootGrid.Focus(FocusState.Programmatic);
        }
    }

    #endregion

    #region Drag & Drop

    private void RootGrid_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems) ||
            e.DataView.Contains(StandardDataFormats.WebLink) ||
            e.DataView.Contains(StandardDataFormats.Text))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Aura ile Oynat";
            DropOverlayText.Text = _engine.HasMedia ? "Oynatmak veya altyazı eklemek için bırakın" : "Oynatmak için bırakın";
            DropOverlay.Visibility = Visibility.Visible;
        }
    }

    private void RootGrid_DragLeave(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    private async void RootGrid_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;

        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var firstFile = items.OfType<StorageFile>().FirstOrDefault();
            if (firstFile != null)
            {
                var ext = Path.GetExtension(firstFile.Path);
                if (_engine.HasMedia && SubtitleExtensions.Contains(ext))
                {
                    _engine.AddExternalSubtitle(firstFile.Path);
                    ShowOsd("\uED1E", $"Altyazı eklendi: {firstFile.Name}");
                }
                else
                {
                    _engine.LoadMedia(firstFile.Path);
                }
                return;
            }
        }

        if (e.DataView.Contains(StandardDataFormats.WebLink))
        {
            var uri = await e.DataView.GetWebLinkAsync();
            if (uri != null)
            {
                _engine.LoadMedia(uri.AbsoluteUri);
                return;
            }
        }

        if (e.DataView.Contains(StandardDataFormats.Text))
        {
            var text = (await e.DataView.GetTextAsync()).Trim();
            if (Uri.TryCreate(text, UriKind.Absolute, out _))
            {
                _engine.LoadMedia(text);
            }
        }
    }

    #endregion

    #region Keyboard Shortcuts & Mouse Wheel

    private void RootGrid_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_isDialogOpen) return;
        int delta = e.GetCurrentPoint(RootGrid).Properties.MouseWheelDelta;
        double step = delta > 0 ? 5 : -5;
        double next = Math.Clamp(_engine.Volume + step, 0, 150);
        _engine.SetVolume(next);
        ShowOsd(GetVolumeGlyph(), $"Ses: {(int)Math.Round(next)}%");
    }

    private async void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isDialogOpen) return;

        // If WebView2 sniffer is open, only Escape closes it — let WebView2 handle all other typing/keys
        if (WebSnifferOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                CloseWebSniffer();
            }
            return;
        }

        // Do not hijack typing shortcuts when user is typing inside the quick URL input box
        if (FocusManager.GetFocusedElement(RootGrid.XamlRoot) is TextBox)
            return;

        bool ctrl = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        bool shift = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        bool alt = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

        if (ctrl)
        {
            switch (e.Key)
            {
                case VirtualKey.O:
                    e.Handled = true;
                    await PickAndLoadMediaAsync();
                    return;

                case VirtualKey.U:
                    e.Handled = true;
                    await ShowOpenUrlDialogAsync();
                    return;

                case VirtualKey.V:
                    e.Handled = true;
                    await TryPasteAndPlayUrlAsync();
                    return;

                case VirtualKey.T:
                    e.Handled = true;
                    ToggleAlwaysOnTop_Click(this, new RoutedEventArgs());
                    return;

                case VirtualKey.L:
                    e.Handled = true;
                    TogglePlaylistDrawer();
                    return;
            }
        }

        if (alt && e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            ToggleFullscreen();
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Space:
                if (_engine.HasMedia)
                {
                    e.Handled = true;
                    _engine.TogglePause();
                    ShowOsd(_engine.IsPaused ? "\uE768" : "\uE769", _engine.IsPaused ? "Oynatılıyor" : "Duraklatıldı");
                }
                break;

            case VirtualKey.Left:
                if (_engine.HasMedia)
                {
                    e.Handled = true;
                    double sec = ctrl ? -30 : (shift ? -1 : -5);
                    _engine.SeekRelative(sec);
                    ShowOsd("\uED3C", $"{sec:0} sn");
                }
                break;

            case VirtualKey.Right:
                if (_engine.HasMedia)
                {
                    e.Handled = true;
                    double sec = ctrl ? 30 : (shift ? 1 : 5);
                    _engine.SeekRelative(sec);
                    ShowOsd("\uED3D", $"+{sec:0} sn");
                }
                break;

            case VirtualKey.Up:
                e.Handled = true;
                double upVol = Math.Clamp(_engine.Volume + 5, 0, 150);
                _engine.SetVolume(upVol);
                ShowOsd(GetVolumeGlyph(), $"Ses: {(int)Math.Round(upVol)}%");
                break;

            case VirtualKey.Down:
                e.Handled = true;
                double dnVol = Math.Clamp(_engine.Volume - 5, 0, 150);
                _engine.SetVolume(dnVol);
                ShowOsd(GetVolumeGlyph(), $"Ses: {(int)Math.Round(dnVol)}%");
                break;

            case VirtualKey.M:
                e.Handled = true;
                _engine.ToggleMute();
                ShowOsd(_engine.IsMuted ? "\uE767" : "\uE74F", _engine.IsMuted ? "Ses Açıldı" : "Sessize Alındı");
                break;

            case VirtualKey.F:
                e.Handled = true;
                ToggleFullscreen();
                break;

            case VirtualKey.P:
                e.Handled = true;
                if (shift)
                    PlayPreviousInPlaylist();
                else
                    TogglePlaylistDrawer();
                break;

            case VirtualKey.N when shift:
                e.Handled = true;
                PlayNextInPlaylist();
                break;

            case VirtualKey.PageDown:
                e.Handled = true;
                PlayNextInPlaylist();
                break;

            case VirtualKey.PageUp:
                e.Handled = true;
                PlayPreviousInPlaylist();
                break;

            case VirtualKey.Escape:
                if (WindowHelper.IsFullscreen(this))
                {
                    e.Handled = true;
                    WindowHelper.ExitFullscreen(this);
                    FullscreenIcon.Glyph = "\uE740";
                }
                break;

            case VirtualKey.S:
                if (_engine.HasMedia)
                {
                    e.Handled = true;
                    _engine.TakeScreenshot();
                    ShowOsd("\uE722", "Ekran görüntüsü kaydedildi");
                }
                break;

            case (VirtualKey)219: // '['
                e.Handled = true;
                double slower = Math.Max(0.25, Math.Round(_engine.Speed - 0.25, 2));
                _engine.SetSpeed(slower);
                ShowOsd("\uEC4A", $"Hız: {slower:0.##}x");
                break;

            case (VirtualKey)221: // ']'
                e.Handled = true;
                double faster = Math.Min(4.0, Math.Round(_engine.Speed + 0.25, 2));
                _engine.SetSpeed(faster);
                ShowOsd("\uEC4A", $"Hız: {faster:0.##}x");
                break;

            case (VirtualKey)220: // '\'
                e.Handled = true;
                _engine.SetSpeed(1.0);
                ShowOsd("\uEC4A", "Hız: 1.0x");
                break;

            case (VirtualKey)190: // '.'
                if (_engine.HasMedia)
                {
                    e.Handled = true;
                    _engine.FrameStep();
                    ShowOsd("\uE893", "Sonraki kare");
                }
                break;

            case (VirtualKey)188: // ','
                if (_engine.HasMedia)
                {
                    e.Handled = true;
                    _engine.FrameBackStep();
                    ShowOsd("\uE892", "Önceki kare");
                }
                break;
        }
    }

    private async Task TryPasteAndPlayUrlAsync()
    {
        try
        {
            var clip = Clipboard.GetContent();
            if (clip.Contains(StandardDataFormats.Text))
            {
                var text = StreamResolver.NormalizeUrl((await clip.GetTextAsync()).Trim());
                if (StreamResolver.IsWebUrl(text))
                {
                    _engine.LoadMedia(text);
                    return;
                }
            }
        }
        catch { /* ignore */ }

        await ShowOpenUrlDialogAsync();
    }

    #endregion

    #region Playlists & Slide-Over Drawer

    private void TogglePlaylistDrawer_Click(object sender, RoutedEventArgs e) => TogglePlaylistDrawer();

    private void ClosePlaylistDrawer_Click(object sender, RoutedEventArgs e)
    {
        PlaylistDrawer.Visibility = Visibility.Collapsed;
        _isPointerOverDrawer = false;
        UpdateTopPlaylistIconState();
    }

    private void TogglePlaylistDrawer()
    {
        if (PlaylistDrawer.Visibility == Visibility.Visible)
        {
            PlaylistDrawer.Visibility = Visibility.Collapsed;
            _isPointerOverDrawer = false;
        }
        else
        {
            OpenPlaylistDrawer();
        }
        UpdateTopPlaylistIconState();
    }

    private void OpenPlaylistDrawer()
    {
        RefreshPlaylistUi();
        PlaylistDrawer.Visibility = Visibility.Visible;
        ShowHud(resetTimer: true);
        UpdateTopPlaylistIconState();
    }

    private void UpdateTopPlaylistIconState()
    {
        bool open = PlaylistDrawer.Visibility == Visibility.Visible;
        TopPlaylistIcon.Foreground = open
            ? new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 96, 165, 250))
            : new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(238, 245, 245, 247));
    }

    private void PlaylistDrawer_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOverDrawer = true;
        ShowHud(resetTimer: true);
    }

    private void PlaylistDrawer_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOverDrawer = false;
        _lastMouseMove = DateTime.UtcNow;
    }

    private void PlaylistSelectorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingPlaylistSelector) return;
        if (PlaylistSelectorCombo.SelectedItem is ComboBoxItem item && item.Tag is string id)
        {
            _playlists.SelectPlaylist(id);
        }
    }

    private async void CreatePlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_isDialogOpen) return;
        _isDialogOpen = true;
        try
        {
            var nameBox = new TextBox
            {
                PlaceholderText = "Örn: Müziklerim, Film Gecesi, Dersler...",
                Width = 340
            };

            var dialog = new ContentDialog
            {
                Title = "Yeni Liste Oluştur",
                Content = nameBox,
                PrimaryButtonText = "Oluştur",
                CloseButtonText = "İptal",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot,
                RequestedTheme = ElementTheme.Dark
            };

            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(nameBox.Text))
            {
                var created = _playlists.CreatePlaylist(nameBox.Text);
                ShowOsd("\uE8FD", $"Liste oluşturuldu: {created.Name}");
            }
        }
        finally
        {
            _isDialogOpen = false;
            RootGrid.Focus(FocusState.Programmatic);
        }
    }

    private async void RenamePlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_isDialogOpen) return;
        _isDialogOpen = true;
        try
        {
            var nameBox = new TextBox
            {
                Text = _playlists.ActivePlaylist.Name,
                Width = 340
            };
            nameBox.SelectAll();

            var dialog = new ContentDialog
            {
                Title = "Listeyi Yeniden Adlandır",
                Content = nameBox,
                PrimaryButtonText = "Kaydet",
                CloseButtonText = "İptal",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootGrid.XamlRoot,
                RequestedTheme = ElementTheme.Dark
            };

            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(nameBox.Text))
            {
                _playlists.RenameActivePlaylist(nameBox.Text);
                ShowOsd("\uE70F", $"Liste adı güncellendi: {nameBox.Text.Trim()}");
            }
        }
        finally
        {
            _isDialogOpen = false;
            RootGrid.Focus(FocusState.Programmatic);
        }
    }

    private void DeletePlaylist_Click(object sender, RoutedEventArgs e)
    {
        var oldName = _playlists.ActivePlaylist.Name;
        bool deleted = _playlists.DeleteActivePlaylist();
        ShowOsd("\uE74D", deleted ? $"'{oldName}' listesi silindi" : $"'{oldName}' listesi temizlendi");
    }

    private void DrawerUrlBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            AddFromDrawerUrlBox();
        }
    }

    private void DrawerAddUrl_Click(object sender, RoutedEventArgs e) => AddFromDrawerUrlBox();

    private void AddFromDrawerUrlBox()
    {
        var raw = DrawerUrlBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;

        // Support pasting multiple lines (one link per line) at once!
        var lines = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int addedCount = 0;

        foreach (var line in lines)
        {
            var normalized = StreamResolver.NormalizeUrl(line);
            if (StreamResolver.IsWebUrl(normalized) || File.Exists(normalized))
            {
                _playlists.AddItemToActive(normalized);
                addedCount++;
            }
        }

        if (addedCount > 0)
        {
            DrawerUrlBox.Text = string.Empty;
            ShowOsd("\uE710", addedCount == 1 ? "Link listeye eklendi" : $"{addedCount} link listeye eklendi");
        }
        else
        {
            ShowOsd("\uE783", "Geçerli bir link veya dosya yolu girin");
        }
    }

    private void AddCurrentMediaToList_Click(object sender, RoutedEventArgs e)
    {
        if (!_engine.HasMedia || string.IsNullOrWhiteSpace(_engine.CurrentMediaPath))
        {
            ShowOsd("\uE783", "Şu an oynatılan bir video yok");
            return;
        }

        var added = _playlists.AddItemToActive(
            _engine.CurrentMediaPath,
            title: _engine.CurrentTitle,
            sourceTag: _engine.CurrentSourceTag,
            durationSeconds: _engine.Duration);
        _playlists.MarkPlaying(_playlists.ActivePlaylist.Id, added.Id);
        ShowOsd("\uE728", $"'{_playlists.ActivePlaylist.Name}' listesine kaydedildi");
    }

    private void PlayAllInList_Click(object sender, RoutedEventArgs e)
    {
        var list = _playlists.ActivePlaylist;
        if (list.Items.Count == 0)
        {
            ShowOsd("\uE8FD", "Bu listede henüz video yok");
            return;
        }

        PlayPlaylistItem(list.Id, list.Items[0]);
    }

    private void PrevTrackButton_Click(object sender, RoutedEventArgs e) => PlayPreviousInPlaylist();

    private void NextTrackButton_Click(object sender, RoutedEventArgs e) => PlayNextInPlaylist();

    private void PlayNextInPlaylist()
    {
        var next = _playlists.GetNextItem(isAutoAdvance: false);
        if (next == null)
        {
            ShowOsd("\uE893", "Listede sonraki video yok");
            return;
        }

        var list = _playlists.GetPlaybackPlaylist();
        PlayPlaylistItem(list.Id, next);
        ShowOsd("\uE893", next.DisplayTitle);
    }

    private void PlayPreviousInPlaylist()
    {
        var prev = _playlists.GetPreviousItem();
        if (prev == null)
        {
            ShowOsd("\uE892", "Listede önceki video yok");
            return;
        }

        var list = _playlists.GetPlaybackPlaylist();
        PlayPlaylistItem(list.Id, prev);
        ShowOsd("\uE892", prev.DisplayTitle);
    }

    private void PlayPlaylistItem(string playlistId, PlaylistItem item)
    {
        _playlists.MarkPlaying(playlistId, item.Id);
        _engine.LoadMedia(item.UrlOrPath, item.QualityFormat, item.CookiesBrowser);
    }

    private void ShuffleButton_Click(object sender, RoutedEventArgs e)
    {
        _playlists.Shuffle = !_playlists.Shuffle;
        ShowOsd("\uE8B1", _playlists.Shuffle ? "Karıştır: Açık" : "Karıştır: Kapalı");
    }

    private void RepeatButton_Click(object sender, RoutedEventArgs e)
    {
        var mode = _playlists.CycleRepeatMode();
        var label = mode switch
        {
            RepeatMode.All => "Tekrarla: Tüm Liste",
            RepeatMode.One => "Tekrarla: Tek Video",
            _ => "Tekrarla: Kapalı"
        };
        ShowOsd("\uE8EE", label);
    }

    private void PlaylistDrawer_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems) ||
            e.DataView.Contains(StandardDataFormats.WebLink) ||
            e.DataView.Contains(StandardDataFormats.Text))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = $"'{_playlists.ActivePlaylist.Name}' listesine ekle";
            e.Handled = true;
        }
    }

    private async void PlaylistDrawer_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        DropOverlay.Visibility = Visibility.Collapsed;

        int added = 0;

        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            var items = await e.DataView.GetStorageItemsAsync();
            foreach (var file in items.OfType<StorageFile>())
            {
                if (!SubtitleExtensions.Contains(Path.GetExtension(file.Path)))
                {
                    _playlists.AddItemToActive(file.Path);
                    added++;
                }
            }
        }
        else if (e.DataView.Contains(StandardDataFormats.WebLink))
        {
            var uri = await e.DataView.GetWebLinkAsync();
            if (uri != null)
            {
                _playlists.AddItemToActive(uri.AbsoluteUri);
                added++;
            }
        }
        else if (e.DataView.Contains(StandardDataFormats.Text))
        {
            var text = (await e.DataView.GetTextAsync()).Trim();
            foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var normalized = StreamResolver.NormalizeUrl(line);
                if (StreamResolver.IsWebUrl(normalized))
                {
                    _playlists.AddItemToActive(normalized);
                    added++;
                }
            }
        }

        if (added > 0)
        {
            ShowOsd("\uE710", added == 1
                ? $"'{_playlists.ActivePlaylist.Name}' listesine eklendi"
                : $"{added} öğe '{_playlists.ActivePlaylist.Name}' listesine eklendi");
        }
    }

    private void RefreshPlaylistUi()
    {
        var active = _playlists.ActivePlaylist;
        int totalItems = _playlists.Playlists.Sum(p => p.Items.Count);
        WelcomePlaylistsText.Text = totalItems > 0 ? $"Listelerim ({totalItems})" : "Listelerim";

        // Update selector ComboBox without triggering SelectionChanged loop
        _isSyncingPlaylistSelector = true;
        try
        {
            PlaylistSelectorCombo.Items.Clear();
            int selectedIdx = 0;
            for (int i = 0; i < _playlists.Playlists.Count; i++)
            {
                var pl = _playlists.Playlists[i];
                PlaylistSelectorCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{pl.Name} ({pl.Items.Count})",
                    Tag = pl.Id
                });
                if (pl.Id == active.Id) selectedIdx = i;
            }
            if (PlaylistSelectorCombo.Items.Count > 0)
            {
                PlaylistSelectorCombo.SelectedIndex = selectedIdx;
            }
        }
        finally
        {
            _isSyncingPlaylistSelector = false;
        }

        // Update count, shuffle, repeat indicators
        PlaylistCountText.Text = $"{active.Items.Count} video";

        var accentBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 96, 165, 250));
        var mutedBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(200, 245, 245, 247));

        ShuffleIcon.Foreground = _playlists.Shuffle ? accentBrush : mutedBrush;
        RepeatIcon.Glyph = _playlists.Repeat == RepeatMode.One ? "\uE8ED" : "\uE8EE";
        RepeatIcon.Foreground = _playlists.Repeat == RepeatMode.Off ? mutedBrush : accentBrush;

        // Rebuild item rows cleanly
        PlaylistItemsPanel.Children.Clear();

        if (active.Items.Count == 0)
        {
            var emptyBorder = new Border
            {
                Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(16, 255, 255, 255)),
                BorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(22, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16, 24, 16, 24),
                Margin = new Thickness(0, 8, 0, 0)
            };

            var stack = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(new FontIcon
            {
                Glyph = "\uE8FD",
                FontSize = 24,
                Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(120, 245, 245, 247)),
                HorizontalAlignment = HorizontalAlignment.Center
            });
            stack.Children.Add(new TextBlock
            {
                Text = "Bu liste henüz boş.\nYukarıdan link yapıştırabilir veya video sürükleyebilirsin.",
                FontSize = 12,
                Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(160, 200, 200, 210)),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            });
            emptyBorder.Child = stack;
            PlaylistItemsPanel.Children.Add(emptyBorder);
            return;
        }

        for (int i = 0; i < active.Items.Count; i++)
        {
            var entry = active.Items[i];
            bool isPlaying = entry.Id == _playlists.CurrentPlayingItemId;
            PlaylistItemsPanel.Children.Add(BuildPlaylistItemCard(active.Id, entry, i + 1, isPlaying));
        }
    }

    private Border BuildPlaylistItemCard(string playlistId, PlaylistItem entry, int index, bool isPlaying)
    {
        var card = new Border
        {
            Background = isPlaying
                ? new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(42, 96, 165, 250))
                : new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(18, 255, 255, 255)),
            BorderBrush = isPlaying
                ? new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(110, 96, 165, 250))
                : new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(22, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(10, 8, 6, 8)
        };

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Index or Playing Icon
        if (isPlaying)
        {
            var icon = new FontIcon
            {
                Glyph = "\uE768",
                FontSize = 11,
                Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 147, 197, 253)),
                VerticalAlignment = VerticalAlignment.Center,
                Width = 18
            };
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);
        }
        else
        {
            var num = new TextBlock
            {
                Text = index.ToString(),
                FontSize = 11.5,
                FontFamily = new FontFamily("Consolas"),
                Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(140, 245, 245, 247)),
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Width = 18
            };
            Grid.SetColumn(num, 0);
            grid.Children.Add(num);
        }

        // Title & Source/Duration Meta
        var textStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(new TextBlock
        {
            Text = entry.DisplayTitle,
            FontSize = 12.5,
            FontWeight = isPlaying ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(245, 245, 245, 247)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1
        });
        textStack.Children.Add(new TextBlock
        {
            Text = entry.MetaLine,
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(155, 190, 190, 205)),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        // Action Buttons (Move Up, Move Down, Remove)
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0, VerticalAlignment = VerticalAlignment.Center };

        var upBtn = new Button
        {
            Style = (Style)Application.Current.Resources["HudIconButtonStyle"],
            Width = 24,
            Height = 24,
            Content = new FontIcon { Glyph = "\uE70E", FontSize = 9 }
        };
        ToolTipService.SetToolTip(upBtn, "Yukarı taşı");
        upBtn.Click += (_, _) => _playlists.MoveItem(entry.Id, -1);

        var downBtn = new Button
        {
            Style = (Style)Application.Current.Resources["HudIconButtonStyle"],
            Width = 24,
            Height = 24,
            Content = new FontIcon { Glyph = "\uE70D", FontSize = 9 }
        };
        ToolTipService.SetToolTip(downBtn, "Aşağı taşı");
        downBtn.Click += (_, _) => _playlists.MoveItem(entry.Id, 1);

        var delBtn = new Button
        {
            Style = (Style)Application.Current.Resources["HudIconButtonStyle"],
            Width = 24,
            Height = 24,
            Content = new FontIcon { Glyph = "\uE711", FontSize = 9 }
        };
        ToolTipService.SetToolTip(delBtn, "Listeden kaldır");
        delBtn.Click += (_, _) => _playlists.RemoveItem(entry.Id);

        actions.Children.Add(upBtn);
        actions.Children.Add(downBtn);
        actions.Children.Add(delBtn);

        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        card.Child = grid;

        // Click card to play
        card.PointerPressed += (_, args) =>
        {
            if (args.OriginalSource is DependencyObject src && IsButtonChild(src))
                return;
            if (args.GetCurrentPoint(card).Properties.IsLeftButtonPressed)
            {
                PlayPlaylistItem(playlistId, entry);
            }
        };

        return card;
    }

    private static bool IsButtonChild(DependencyObject obj)
    {
        var cur = obj;
        while (cur != null)
        {
            if (cur is Button) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    #endregion

    #region WebView2 Live Stream Sniffer (JS/Iframe Sites like Dizibox)

    private async void OpenWebSniffer_Click(object sender, RoutedEventArgs e)
    {
        if (WebSnifferOverlay.Visibility == Visibility.Visible)
        {
            CloseWebSniffer();
            return;
        }

        string initialUrl = string.Empty;
        if (!string.IsNullOrWhiteSpace(_engine.CurrentMediaPath) && StreamResolver.IsWebUrl(_engine.CurrentMediaPath))
        {
            initialUrl = _engine.CurrentMediaPath;
        }
        else
        {
            try
            {
                var clip = Clipboard.GetContent();
                if (clip.Contains(StandardDataFormats.Text))
                {
                    var text = StreamResolver.NormalizeUrl((await clip.GetTextAsync()).Trim());
                    if (StreamResolver.IsWebUrl(text)) initialUrl = text;
                }
            }
            catch { }
        }

        await OpenWebSnifferAsync(initialUrl, autoPlayOnCapture: true);
    }

    private void CloseWebSniffer_Click(object sender, RoutedEventArgs e) => CloseWebSniffer();

    private void CloseWebSniffer()
    {
        WebSnifferOverlay.Visibility = Visibility.Collapsed;
        SnifferScanRing.IsActive = false;

        // Navigate WebView2 to blank so background site video/audio stops immediately
        try
        {
            if (_webViewInitialized && SnifferWebView.CoreWebView2 != null)
            {
                SnifferWebView.CoreWebView2.Navigate("about:blank");
            }
        }
        catch { }

        RootGrid.Focus(FocusState.Programmatic);
    }

    private async Task OpenWebSnifferAsync(string url, bool autoPlayOnCapture)
    {
        PlaylistDrawer.Visibility = Visibility.Collapsed;
        WebSnifferOverlay.Visibility = Visibility.Visible;
        ShowHud(resetTimer: true);

        SnifferAutoPlayCheck.IsChecked = autoPlayOnCapture;
        ResetCapturedStreamsUi("WebView2 hazırlanıyor...");

        try
        {
            await EnsureSnifferWebViewAsync();

            if (!string.IsNullOrWhiteSpace(url))
            {
                NavigateSniffer(url);
            }
            else
            {
                SnifferStatusText.Text = "Yukarıya site adresini yazıp Enter'a bas (ör. dizibox, film/anime sitesi). Video başlayınca otomatik yakalanacak.";
                SnifferScanRing.IsActive = false;
                SnifferUrlBox.Focus(FocusState.Programmatic);
            }
        }
        catch (Exception ex)
        {
            LogDiag($"WebView2 init error: {ex}");
            SnifferScanRing.IsActive = false;
            SnifferStatusText.Text = $"WebView2 başlatılamadı: {ex.Message}";
        }
    }

    private async Task EnsureSnifferWebViewAsync()
    {
        if (_webViewInitialized && SnifferWebView.CoreWebView2 != null) return;

        var profileDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AuraPlayer",
            "WebView2Profile");
        Directory.CreateDirectory(profileDir);

        var env = await CoreWebView2Environment.CreateWithOptionsAsync(null, profileDir, null);
        await SnifferWebView.EnsureCoreWebView2Async(env);

        var core = SnifferWebView.CoreWebView2
                   ?? throw new InvalidOperationException("CoreWebView2 başlatılamadı.");
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = true;
        core.Settings.IsStatusBarEnabled = false;

        // Block popup ad windows common on streaming sites
        core.NewWindowRequested += (_, args) => args.Handled = true;

        core.NavigationStarting += (_, args) =>
        {
            if (!args.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            {
                SnifferUrlBox.Text = args.Uri;
                _snifferOriginUrl = args.Uri;
            }
        };

        core.WebResourceResponseReceived += Sniffer_WebResourceResponseReceived;
        _webViewInitialized = true;
        LogDiag("WebView2 Stream Sniffer initialized OK");
    }

    private void NavigateSniffer(string rawUrl)
    {
        var normalized = StreamResolver.NormalizeUrl(rawUrl);
        if (!StreamResolver.IsWebUrl(normalized))
        {
            ShowOsd("\uE783", "Geçerli bir web adresi girin");
            return;
        }

        _snifferOriginUrl = normalized;
        SnifferUrlBox.Text = normalized;
        ResetCapturedStreamsUi("Sayfa yükleniyor... Video başlamazsa sayfadaki Play / oynatıcı sekmesine tıkla; akış otomatik yakalanacak.");

        SnifferWebView.CoreWebView2?.Navigate(normalized);
    }

    private void ResetCapturedStreamsUi(string statusMessage)
    {
        _capturedStreams.Clear();
        _snifferAutoLaunched = false;
        CapturedStreamsCombo.Items.Clear();
        CapturedStreamsCombo.Visibility = Visibility.Collapsed;
        PlayCapturedStreamBtn.Visibility = Visibility.Collapsed;
        SnifferScanRing.IsActive = true;
        SnifferStatusText.Text = statusMessage;
        SnifferCaptureBanner.Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(30, 255, 255, 255));
        SnifferCaptureBanner.BorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(44, 255, 255, 255));
    }

    private void SnifferUrlBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            NavigateSniffer(SnifferUrlBox.Text);
        }
    }

    private void SnifferNavigate_Click(object sender, RoutedEventArgs e)
    {
        NavigateSniffer(SnifferUrlBox.Text);
    }

    private async void Sniffer_WebResourceResponseReceived(CoreWebView2 sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
    {
        try
        {
            if (WebSnifferOverlay.Visibility != Visibility.Visible) return;

            var uri = args.Request.Uri;
            if (string.IsNullOrWhiteSpace(uri) || uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
                return;

            int status = args.Response.StatusCode;
            if (status < 200 || status >= 400) return;

            string contentType = string.Empty;
            long contentLength = -1;
            try
            {
                if (args.Response.Headers.Contains("Content-Type"))
                    contentType = args.Response.Headers.GetHeader("Content-Type").ToLowerInvariant();
                if (args.Response.Headers.Contains("Content-Length"))
                    long.TryParse(args.Response.Headers.GetHeader("Content-Length"), out contentLength);
            }
            catch { }

            if (!IsPlayableSniffedStream(uri, contentType, contentLength, out string tag))
                return;

            // Avoid duplicate captures
            if (_capturedStreams.Any(s => string.Equals(s.VideoUrl, uri, StringComparison.OrdinalIgnoreCase)))
                return;

            // Extract real request headers (Referer, Origin, User-Agent, Cookie) so protected streams play in libmpv!
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? referer = null;
            string? userAgent = null;

            foreach (var h in args.Request.Headers)
            {
                if (h.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase))
                {
                    referer = h.Value;
                    headers["Referer"] = h.Value;
                }
                else if (h.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    userAgent = h.Value;
                    headers["User-Agent"] = h.Value;
                }
                else if (h.Key.Equals("Origin", StringComparison.OrdinalIgnoreCase) ||
                         h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
                         h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                {
                    headers[h.Key] = h.Value;
                }
            }

            // Attach browser cookies for the stream host if not already present
            if (!headers.ContainsKey("Cookie"))
            {
                try
                {
                    var cookies = await sender.CookieManager.GetCookiesAsync(uri);
                    if (cookies != null && cookies.Count > 0)
                    {
                        headers["Cookie"] = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
                    }
                }
                catch { }
            }

            referer ??= _snifferOriginUrl;
            var pageTitle = !string.IsNullOrWhiteSpace(sender.DocumentTitle) ? sender.DocumentTitle : "Web Videosu";

            var captured = new ResolvedStream(
                VideoUrl: uri,
                AudioUrl: null,
                Title: pageTitle,
                SourceTag: tag,
                Referer: referer,
                UserAgent: userAgent,
                HttpHeaders: headers,
                SubtitleUrls: []);

            LogDiag($"WebView2 captured [{tag}] url={uri} referer={referer}");

            // Prefer master .m3u8 at top of captured list
            if (tag == "HLS" && (uri.Contains("master", StringComparison.OrdinalIgnoreCase) || uri.Contains("playlist", StringComparison.OrdinalIgnoreCase)))
            {
                _capturedStreams.Insert(0, captured);
            }
            else
            {
                _capturedStreams.Add(captured);
            }

            UpdateCapturedStreamsBanner(captured);

            if (SnifferAutoPlayCheck.IsChecked == true && !_snifferAutoLaunched)
            {
                _snifferAutoLaunched = true;
                // Brief 350ms grace delay in case a master .m3u8 arrives right alongside a sub-playlist
                await Task.Delay(350);
                if (WebSnifferOverlay.Visibility == Visibility.Visible && _capturedStreams.Count > 0)
                {
                    LaunchCapturedStream(_capturedStreams[0]);
                }
            }
        }
        catch (Exception ex)
        {
            LogDiag($"Sniffer response inspect error: {ex.Message}");
        }
    }

    private void UpdateCapturedStreamsBanner(ResolvedStream latest)
    {
        SnifferScanRing.IsActive = false;
        SnifferCaptureBanner.Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(40, 34, 197, 94));
        SnifferCaptureBanner.BorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(120, 74, 222, 128));
        SnifferStatusText.Text = _capturedStreams.Count == 1
            ? $"Video yakalandı ({latest.SourceTag}) — Aura'da oynatmaya hazır!"
            : $"{_capturedStreams.Count} video akışı yakalandı!";

        CapturedStreamsCombo.Items.Clear();
        for (int i = 0; i < _capturedStreams.Count; i++)
        {
            var s = _capturedStreams[i];
            var shortName = Uri.TryCreate(s.VideoUrl, UriKind.Absolute, out var u)
                ? $"{s.SourceTag} · {u.Host}{Path.GetFileName(u.AbsolutePath)}"
                : $"{s.SourceTag} #{i + 1}";
            if (shortName.Length > 42) shortName = shortName[..42] + "…";
            CapturedStreamsCombo.Items.Add(new ComboBoxItem { Content = shortName, Tag = s });
        }
        if (CapturedStreamsCombo.Items.Count > 0)
        {
            CapturedStreamsCombo.SelectedIndex = 0;
            CapturedStreamsCombo.Visibility = Visibility.Visible;
        }
        PlayCapturedStreamBtn.Visibility = Visibility.Visible;
    }

    private void PlayCapturedStream_Click(object sender, RoutedEventArgs e)
    {
        var selected = (CapturedStreamsCombo.SelectedItem as ComboBoxItem)?.Tag as ResolvedStream
                       ?? _capturedStreams.FirstOrDefault();
        if (selected != null)
        {
            LaunchCapturedStream(selected);
        }
    }

    private void LaunchCapturedStream(ResolvedStream stream)
    {
        var origin = _snifferOriginUrl;
        CloseWebSniffer();
        _engine.LoadResolvedStreamDirect(stream, origin);
        ShowOsd("\uE768", $"Akış yakalandı ({stream.SourceTag}) — Oynatılıyor");
    }

    private static bool IsPlayableSniffedStream(string uri, string contentType, long contentLength, out string tag)
    {
        tag = "Web";
        var lower = uri.ToLowerInvariant();

        // Filter out ads, analytics, trackers, single media segments, previews
        if (lower.Contains("doubleclick") || lower.Contains("googlesyndication") || lower.Contains("googletagmanager") ||
            lower.Contains("imasdk") || lower.Contains("adservice") || lower.Contains("adsystem") ||
            lower.Contains("vast") || lower.Contains("vpaid") || lower.Contains("analytics") ||
            lower.Contains("prebid") || lower.Contains("pubmatic") || lower.Contains("rubicon") ||
            lower.Contains("thumb") || lower.Contains("sprite") || lower.Contains("preview") ||
            lower.Contains("favicon") || lower.Contains(".ts?") || lower.EndsWith(".ts") ||
            lower.Contains(".m4s?") || lower.EndsWith(".m4s") || lower.EndsWith(".vtt") || lower.EndsWith(".srt"))
        {
            return false;
        }

        // HLS playlists (.m3u8)
        if (lower.Contains(".m3u8") ||
            contentType.Contains("application/vnd.apple.mpegurl") ||
            contentType.Contains("application/x-mpegurl") ||
            contentType.Contains("audio/mpegurl"))
        {
            tag = "HLS";
            return true;
        }

        // DASH manifests (.mpd)
        if (lower.Contains(".mpd") || contentType.Contains("application/dash+xml"))
        {
            tag = "DASH";
            return true;
        }

        // Direct MP4 / WebM video streams (ignore tiny <250KB clips/bumpers when size is known)
        if (lower.Contains(".mp4") || lower.Contains(".webm") || lower.Contains(".m4v") ||
            contentType.StartsWith("video/mp4") || contentType.StartsWith("video/webm"))
        {
            if (contentLength > 0 && contentLength < 250_000)
                return false;
            tag = "Web";
            return true;
        }

        return false;
    }

    #endregion

    #region OSD Helper

    private void ShowOsd(string glyph, string text)
    {
        OsdIcon.Glyph = glyph;
        OsdText.Text = text;
        OsdPill.Opacity = 1;
        _osdHideTimer.Stop();
        _osdHideTimer.Start();
    }

    #endregion
}
