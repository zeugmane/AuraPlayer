# Aura Player

> **macOS IINA-inspired modern media player for Windows 11** — built natively with **C# / WinUI 3**, **libmpv DirectComposition (`SwapChainPanel`)**, **yt-dlp**, and an integrated **Edge WebView2 Live Stream Sniffer**.

---

## ✨ Features / Özellikler

- **True Borderless macOS IINA Design on Windows 11**
  - Native Windows 11 rounded corners, immersive dark Acrylic/Mica translucency, and macOS-style top-left traffic-light controls.
  - **Draggable Frosted-Glass Floating HUD**: Real-time Acrylic blur directly over live 4K video — drag the control pill anywhere over the video, double-click the top handle to snap back to center.
  - Auto-hiding translucent titlebar with live **resolution / codec / HW / HDR / source** badges (`YouTube · 4K · AV1 · HW · HDR`).

- **Zero-Airspace Hardware-Accelerated Playback (`libmpv` + D3D11 DirectComposition)**
  - Uses `--vo=gpu-next --gpu-context=d3d11 --d3d11-output-mode=composition` bound directly to WinUI 3 `SwapChainPanel` via `ISwapChainPanelNative::SetSwapChain` with HiDPI `IDXGISwapChain2::SetMatrixTransform` scaling.
  - Plays **MKV, MP4, HEVC/H.265, AV1, VP9, 10-bit & HDR** with `d3d11va` GPU decoding and `bt.2446a` tone-mapping.

- **Universal Link Playback (Any URL → Video)**
  - **Spotlight-style Quick Link Bar** on the welcome screen, instant `Ctrl+V` paste-to-play anywhere, and browser link drag-and-drop.
  - **4-Stage Smart Stream Resolver**:
    1. Direct `.mp4` / `.mkv` / `.m3u8` (HLS) / `.mpd` (DASH) / `rtmp` / `rtsp` & `HEAD Content-Type` detection.
    2. **`yt-dlp` Universal Extractor** (1,800+ sites: YouTube, Twitch, X/Twitter, TikTok, Instagram, Vimeo, Kick, etc.) with split 4K video+audio DASH muxing and optional browser cookies (`Edge`, `Chrome`, `Brave`, `Firefox`).
    3. **HTML / JS Unpacker** (`eval(p,a,c,k,e,d)`, `atob()`, `og:video`, `<video>`, `data-src` nested iframes).
    4. **Built-in Edge WebView2 Live Stream Sniffer**: Automatically intercepts live `.m3u8` / `.mpd` / `.mp4` streams across nested iframes with original `Referer`, `Origin`, `User-Agent`, and `Cookie` headers while blocking ad popups.

- **Live Quality Switcher (Canlı Kalite Seçici)**
  - Switch between all available YouTube/DASH resolutions (`4K`, `1440p`, `1080p60`, `720p`, `480p`, `360p`, `Audio Only`) while preserving your exact playback timestamp.
  - Instant zero-reload variant switching on multi-quality HLS (`.m3u8`) master playlists.

- **Persistent Multi-Playlists (Kalıcı Çoklu Listeler)**
  - Slide-over frosted-glass Playlist Drawer (`P` or `Ctrl+L`).
  - Create, rename, and manage multiple named playlists saved automatically to `%APPDATA%\AuraPlayer\playlists.json`.
  - Paste single or multi-line links, drag-and-drop URLs/files directly into a list, save the currently playing video in 1 click, reorder items, auto-advance on finish, **Shuffle**, and **Repeat (Off / List / Single)**.

- **Subtitles, Audio Tracks, Mini Player & Screenshots**
  - Switch embedded audio/subtitle tracks or drag-and-drop external `.srt` / `.ass` / `.vtt` subtitles directly onto a playing video.
  - Mini Player (**Picture-in-Picture** / CompactOverlay), **Always on Top** pin, and PNG screenshots (`Pictures\Aura Screenshots`).

---

## 📦 Quick Download (Hazır Sürüm)

Download the latest portable `AuraPlayer-v1.0.0-win-x64.zip` from [**GitHub Releases**](../../releases), extract it, and run `AuraPlayer.exe`.

---

## 🛠️ Build From Source

### Requirements
- Windows 10 (1809+) or Windows 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

### Steps
```powershell
git clone https://github.com/zeugmane/AuraPlayer.git
cd AuraPlayer

# 1. Download latest libmpv-2.dll and yt-dlp.exe into Native/
.\scripts\fetch-native.ps1

# 2. Restore & build Release (win-x64)
dotnet build AuraPlayer.csproj -r win-x64 -c Release

# 3. Run
.\bin\x64\Release\net8.0-windows10.0.19041.0\win-x64\AuraPlayer.exe
```

---

## ⌨️ Keyboard Shortcuts / Kısayollar

| Shortcut | Action |
|---|---|
| `Space` / Left Click | Play / Pause |
| `Double Click` / `F` / `Alt+Enter` | Toggle Fullscreen (`Esc` to exit) |
| `←` / `→` | Seek -5s / +5s (`Shift`: ±1s, `Ctrl`: ±30s) |
| `↑` / `↓` or Mouse Wheel | Volume ±5% (up to 150%) |
| `M` | Mute / Unmute |
| `[` / `]` / `\` | Playback Speed -0.25x / +0.25x / Reset 1.0x |
| `,` / `.` | Previous / Next Frame |
| `P` / `Ctrl+L` | Toggle Playlist Drawer |
| `Shift+P` / `Shift+N` (`PageUp`/`PageDown`) | Previous / Next Playlist Item |
| `S` | Save Screenshot (`Pictures\Aura Screenshots`) |
| `Ctrl+O` | Open Local File |
| `Ctrl+U` | Open Advanced URL / Quality / Cookies Dialog |
| `Ctrl+V` | Instant Paste & Play Link from Clipboard |
| `Ctrl+T` | Toggle Always on Top |

---

## 📄 License

Licensed under the [MIT License](LICENSE).
Third-party runtime binaries downloaded by `scripts/fetch-native.ps1` (`libmpv`, `yt-dlp`) remain under their respective open-source licenses.
