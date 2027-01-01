using System.Collections.Generic;

namespace KugouAvaloniaPlayer.Models;

// Defines the discoverable playback-page themes shown by the Now Playing surface.
public enum NowPlayingThemePreset
{
    Standard,
    Pendolo,
    Fume,
    Sonnet,
    Lumiere,
    Tempera,
    Koma
}

public sealed record NowPlayingThemePresetOption(
    NowPlayingThemePreset Preset,
    string DisplayName)
{
    public bool UsesFoliaBackdrop => Preset is NowPlayingThemePreset.Tempera or NowPlayingThemePreset.Lumiere
        or NowPlayingThemePreset.Sonnet or NowPlayingThemePreset.Fume;
    public bool SupportsPortraitMode => Preset == NowPlayingThemePreset.Standard;
}

public static class NowPlayingThemePresetRegistry
{
    public static IReadOnlyList<NowPlayingThemePresetOption> Presets { get; } =
    [
        new(
            NowPlayingThemePreset.Koma,
            "帧画喵~"),
        new(
            NowPlayingThemePreset.Tempera,
            "凝彩喵~"),
        new(
            NowPlayingThemePreset.Lumiere,
            "绘光喵~"),
        new(
            NowPlayingThemePreset.Sonnet,
            "十四行诗喵~"),
        new(
            NowPlayingThemePreset.Pendolo,
            "摆钟喵~"),
        new(
            NowPlayingThemePreset.Fume,
            "浮名喵~"),
        new(
            NowPlayingThemePreset.Standard,
            "经典喵~")
    ];

    public static NowPlayingThemePreset Normalize(NowPlayingThemePreset preset)
    {
        return preset is NowPlayingThemePreset.Standard or
            NowPlayingThemePreset.Pendolo or
            NowPlayingThemePreset.Fume or
            NowPlayingThemePreset.Sonnet or
            NowPlayingThemePreset.Lumiere or
            NowPlayingThemePreset.Tempera or
            NowPlayingThemePreset.Koma
            ? preset
            : NowPlayingThemePreset.Standard;
    }

    public static NowPlayingThemePresetOption Get(NowPlayingThemePreset preset)
    {
        var normalized = Normalize(preset);
        foreach (var option in Presets)
        {
            if (option.Preset == normalized)
                return option;
        }

        return Presets[^1];
    }
}
