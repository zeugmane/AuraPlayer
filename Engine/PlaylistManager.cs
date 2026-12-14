using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AuraPlayer.Engine;

public enum RepeatMode
{
    Off = 0,
    All = 1,
    One = 2
}

public sealed class PlaylistItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string UrlOrPath { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string SourceTag { get; set; } = string.Empty;
    public double DurationSeconds { get; set; }
    public string? QualityFormat { get; set; }
    public string? CookiesBrowser { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.UtcNow;

    [JsonIgnore]
    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? FallbackTitle(UrlOrPath) : Title;

    [JsonIgnore]
    public string MetaLine
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(SourceTag)) parts.Add(SourceTag);
            if (DurationSeconds > 0)
            {
                var ts = TimeSpan.FromSeconds(DurationSeconds);
                parts.Add(ts.TotalHours >= 1
                    ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                    : $"{ts.Minutes:D2}:{ts.Seconds:D2}");
            }
            if (parts.Count == 0)
            {
                parts.Add(StreamResolver.IsWebUrl(UrlOrPath) ? "Bağlantı" : "Yerel Dosya");
            }
            return string.Join(" · ", parts);
        }
    }

    public static string FallbackTitle(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Bilinmeyen Medya";
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var host = uri.Host.Replace("www.", "");
            var tail = uri.PathAndQuery.Trim('/');
            if (tail.Length > 34) tail = tail[..34] + "…";
            return string.IsNullOrEmpty(tail) ? host : $"{host}/{tail}";
        }
        return Path.GetFileName(raw);
    }
}

public sealed class UserPlaylist
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Sıradakiler";
    public List<PlaylistItem> Items { get; set; } = [];
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class PlaylistStoreData
{
    public string? ActivePlaylistId { get; set; }
    public bool Shuffle { get; set; }
    public RepeatMode Repeat { get; set; } = RepeatMode.Off;
    public List<UserPlaylist> Playlists { get; set; } = [];
}

public sealed class PlaylistManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _storePath;
    private readonly Random _rng = new();
    private PlaylistStoreData _data = new();

    public IReadOnlyList<UserPlaylist> Playlists => _data.Playlists;
    public UserPlaylist ActivePlaylist =>
        _data.Playlists.FirstOrDefault(p => p.Id == _data.ActivePlaylistId)
        ?? _data.Playlists[0];

    public string? CurrentPlayingItemId { get; private set; }
    public string? CurrentPlayingPlaylistId { get; private set; }

    public bool Shuffle
    {
        get => _data.Shuffle;
        set
        {
            _data.Shuffle = value;
            Save();
            Changed?.Invoke();
        }
    }

    public RepeatMode Repeat
    {
        get => _data.Repeat;
        set
        {
            _data.Repeat = value;
            Save();
            Changed?.Invoke();
        }
    }

    public event Action? Changed;

    public PlaylistManager(string? customStorePath = null)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AuraPlayer");
        _storePath = customStorePath ?? Path.Combine(dir, "playlists.json");
        Load();
    }

    public void Load()
    {
        try
        {
            if (File.Exists(_storePath))
            {
                var json = File.ReadAllText(_storePath);
                var loaded = JsonSerializer.Deserialize<PlaylistStoreData>(json, JsonOptions);
                if (loaded != null && loaded.Playlists.Count > 0)
                {
                    _data = loaded;
                    if (string.IsNullOrEmpty(_data.ActivePlaylistId) ||
                        _data.Playlists.All(p => p.Id != _data.ActivePlaylistId))
                    {
                        _data.ActivePlaylistId = _data.Playlists[0].Id;
                    }
                    return;
                }
            }
        }
        catch
        {
            // Fallback to clean default store
        }

        var defaultList = new UserPlaylist { Name = "Sıradakiler" };
        _data = new PlaylistStoreData
        {
            ActivePlaylistId = defaultList.Id,
            Playlists = [defaultList]
        };
        Save();
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(_storePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(_data, JsonOptions);
            File.WriteAllText(_storePath, json);
        }
        catch
        {
            // Ignore transient IO failures
        }
    }

    public UserPlaylist CreatePlaylist(string name)
    {
        var clean = string.IsNullOrWhiteSpace(name) ? $"Liste {_data.Playlists.Count + 1}" : name.Trim();
        var list = new UserPlaylist { Name = clean };
        _data.Playlists.Add(list);
        _data.ActivePlaylistId = list.Id;
        Save();
        Changed?.Invoke();
        return list;
    }

    public void SelectPlaylist(string playlistId)
    {
        if (_data.Playlists.Any(p => p.Id == playlistId))
        {
            _data.ActivePlaylistId = playlistId;
            Save();
            Changed?.Invoke();
        }
    }

    public bool DeleteActivePlaylist()
    {
        if (_data.Playlists.Count <= 1)
        {
            // Keep at least one list — just clear its items instead
            ActivePlaylist.Items.Clear();
            Save();
            Changed?.Invoke();
            return false;
        }

        var active = ActivePlaylist;
        _data.Playlists.Remove(active);
        _data.ActivePlaylistId = _data.Playlists[0].Id;
        if (CurrentPlayingPlaylistId == active.Id)
        {
            CurrentPlayingPlaylistId = null;
            CurrentPlayingItemId = null;
        }
        Save();
        Changed?.Invoke();
        return true;
    }

    public void RenameActivePlaylist(string newName)
    {
        if (string.IsNullOrWhiteSpace(newName)) return;
        ActivePlaylist.Name = newName.Trim();
        Save();
        Changed?.Invoke();
    }

    public PlaylistItem AddItemToActive(
        string urlOrPath,
        string? title = null,
        string? sourceTag = null,
        double durationSeconds = 0,
        string? qualityFormat = null,
        string? cookiesBrowser = null)
    {
        var normalized = StreamResolver.NormalizeUrl(urlOrPath.Trim().Trim('"'));
        var guessedTag = !string.IsNullOrWhiteSpace(sourceTag)
            ? sourceTag
            : GuessSourceTag(normalized);

        var item = new PlaylistItem
        {
            UrlOrPath = normalized,
            Title = string.IsNullOrWhiteSpace(title) ? PlaylistItem.FallbackTitle(normalized) : title.Trim(),
            SourceTag = guessedTag,
            DurationSeconds = durationSeconds,
            QualityFormat = qualityFormat,
            CookiesBrowser = cookiesBrowser
        };

        ActivePlaylist.Items.Add(item);
        Save();
        Changed?.Invoke();
        return item;
    }

    public void RemoveItem(string itemId)
    {
        var idx = ActivePlaylist.Items.FindIndex(i => i.Id == itemId);
        if (idx < 0) return;

        ActivePlaylist.Items.RemoveAt(idx);
        if (CurrentPlayingItemId == itemId)
        {
            CurrentPlayingItemId = null;
        }
        Save();
        Changed?.Invoke();
    }

    public void MoveItem(string itemId, int delta)
    {
        var items = ActivePlaylist.Items;
        var idx = items.FindIndex(i => i.Id == itemId);
        if (idx < 0) return;

        int target = Math.Clamp(idx + delta, 0, items.Count - 1);
        if (target == idx) return;

        var item = items[idx];
        items.RemoveAt(idx);
        items.Insert(target, item);
        Save();
        Changed?.Invoke();
    }

    public void MarkPlaying(string playlistId, string itemId)
    {
        CurrentPlayingPlaylistId = playlistId;
        CurrentPlayingItemId = itemId;
        Changed?.Invoke();
    }

    public void ClearPlayingMarker()
    {
        if (CurrentPlayingItemId == null) return;
        CurrentPlayingItemId = null;
        Changed?.Invoke();
    }

    public void UpdateCurrentItemMetadata(string? title, string? sourceTag, double durationSeconds)
    {
        if (string.IsNullOrEmpty(CurrentPlayingItemId)) return;

        var list = _data.Playlists.FirstOrDefault(p => p.Id == CurrentPlayingPlaylistId) ?? ActivePlaylist;
        var item = list.Items.FirstOrDefault(i => i.Id == CurrentPlayingItemId);
        if (item == null) return;

        bool dirty = false;
        if (!string.IsNullOrWhiteSpace(title) && item.Title != title)
        {
            item.Title = title;
            dirty = true;
        }
        if (!string.IsNullOrWhiteSpace(sourceTag) && item.SourceTag != sourceTag)
        {
            item.SourceTag = sourceTag;
            dirty = true;
        }
        if (durationSeconds > 0 && Math.Abs(item.DurationSeconds - durationSeconds) > 0.5)
        {
            item.DurationSeconds = durationSeconds;
            dirty = true;
        }

        if (dirty)
        {
            Save();
            Changed?.Invoke();
        }
    }

    public PlaylistItem? GetNextItem(bool isAutoAdvance)
    {
        var list = GetPlaybackPlaylist();
        if (list.Items.Count == 0) return null;

        int currentIdx = list.Items.FindIndex(i => i.Id == CurrentPlayingItemId);

        if (isAutoAdvance && Repeat == RepeatMode.One && currentIdx >= 0)
        {
            return list.Items[currentIdx];
        }

        if (Shuffle && list.Items.Count > 1)
        {
            int nextIdx;
            do
            {
                nextIdx = _rng.Next(list.Items.Count);
            } while (nextIdx == currentIdx);
            return list.Items[nextIdx];
        }

        if (currentIdx < 0)
        {
            return list.Items[0];
        }

        if (currentIdx + 1 < list.Items.Count)
        {
            return list.Items[currentIdx + 1];
        }

        if (Repeat == RepeatMode.All)
        {
            return list.Items[0];
        }

        return null;
    }

    public PlaylistItem? GetPreviousItem()
    {
        var list = GetPlaybackPlaylist();
        if (list.Items.Count == 0) return null;

        int currentIdx = list.Items.FindIndex(i => i.Id == CurrentPlayingItemId);
        if (currentIdx < 0) return list.Items[0];

        if (currentIdx - 1 >= 0)
            return list.Items[currentIdx - 1];

        return Repeat == RepeatMode.All ? list.Items[^1] : list.Items[0];
    }

    public UserPlaylist GetPlaybackPlaylist()
    {
        if (!string.IsNullOrEmpty(CurrentPlayingPlaylistId))
        {
            var found = _data.Playlists.FirstOrDefault(p => p.Id == CurrentPlayingPlaylistId);
            if (found != null) return found;
        }
        return ActivePlaylist;
    }

    public RepeatMode CycleRepeatMode()
    {
        Repeat = Repeat switch
        {
            RepeatMode.Off => RepeatMode.All,
            RepeatMode.All => RepeatMode.One,
            _ => RepeatMode.Off
        };
        return Repeat;
    }

    private static string GuessSourceTag(string urlOrPath)
    {
        if (!StreamResolver.IsWebUrl(urlOrPath)) return "Dosya";
        if (Uri.TryCreate(urlOrPath, UriKind.Absolute, out var uri))
        {
            var host = uri.Host.ToLowerInvariant();
            if (host.Contains("youtu")) return "YouTube";
            if (host.Contains("twitch")) return "Twitch";
            if (host.Contains("x.com") || host.Contains("twitter")) return "X";
            if (host.Contains("tiktok")) return "TikTok";
            if (host.Contains("instagram")) return "Instagram";
            if (host.Contains("vimeo")) return "Vimeo";
            if (host.Contains("kick.com")) return "Kick";
            if (uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)) return "HLS";
            return host.Replace("www.", "");
        }
        return "Web";
    }
}
