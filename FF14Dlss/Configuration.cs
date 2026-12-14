using Dalamud.Configuration;

namespace FF14Dlss;

/// <summary>插件配置（独立 FF14Dlss.json）。不依赖 DLSSTweaks。</summary>
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 3;

    /// <summary>总开关（/dlss on|off）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>选中的档位。</summary>
    public DlssPreset Preset { get; set; } = DlssPreset.Balanced;

    /// <summary>自定义比例（50~100），Preset=Custom 生效。</summary>
    public int CustomScalePercent { get; set; } = 58;
}

/// <summary>档位（游戏下限 50%）。</summary>
public enum DlssPreset
{
    Performance = 0,      // 50%
    Balanced = 1,         // 58%
    Quality = 2,          // 67%
    UltraQuality = 3,     // 77%
    NativeDlaa = 4,       // 100%
    Custom = 5,
}

public static class PresetExtensions
{
    public static int ScalePercent(this DlssPreset preset, int custom) => preset switch
    {
        DlssPreset.Performance => 50,
        DlssPreset.Balanced => 58,
        DlssPreset.Quality => 67,
        DlssPreset.UltraQuality => 77,
        DlssPreset.NativeDlaa => 100,
        _ => Math.Clamp(custom, 50, 100),
    };

    public static string RatioString(this DlssPreset preset, int custom) =>
        (preset.ScalePercent(custom) / 100f).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    public static string DisplayName(this DlssPreset preset) => preset switch
    {
        DlssPreset.Performance => "性能 (50%，游戏下限)",
        DlssPreset.Balanced => "平衡 (58%)",
        DlssPreset.Quality => "质量 (67%)",
        DlssPreset.UltraQuality => "超高画质 (77%)",
        DlssPreset.NativeDlaa => "原生/DLAA (100%)",
        _ => "自定义",
    };
}
