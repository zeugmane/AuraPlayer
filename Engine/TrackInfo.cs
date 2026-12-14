namespace AuraPlayer.Engine;

public sealed record TrackInfo(
    long Id,
    string Type,       // "audio", "sub", "video"
    string Title,
    string Language,
    string Codec,
    bool IsSelected,
    bool IsExternal)
{
    public string DisplayName
    {
        get
        {
            var parts = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrWhiteSpace(Title)) parts.Add(Title);
            if (!string.IsNullOrWhiteSpace(Language)) parts.Add(Language.ToUpperInvariant());
            if (!string.IsNullOrWhiteSpace(Codec)) parts.Add(Codec.ToUpperInvariant());
            if (IsExternal) parts.Add("Harici");
            return parts.Count > 0 ? string.Join(" · ", parts) : $"Parça #{Id}";
        }
    }
}

public sealed record MediaMetadata(
    string Title,
    int VideoWidth,
    int VideoHeight,
    string VideoCodec,
    string HwDec,
    bool IsHdr,
    double Fps,
    string SourceTag = "");
