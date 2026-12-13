using Dalamud.Configuration;

namespace FF14Dlss;

/// <summary>插件配置（独立 FF14Dlss.json），会完整同步到 dlsstweaks.ini。</summary>
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 3;

    /// <summary>总开关（保留兼容 /dlss on|off）。</summary>
    public bool Enabled { get; set; } = true;

    // ===== 档位 =====
    /// <summary>选中的档位。</summary>
    public DlssPreset Preset { get; set; } = DlssPreset.Balanced;
    /// <summary>自定义比例（50~100），Preset=Custom 生效。</summary>
    public int CustomScalePercent { get; set; } = 58;

    // ===== [DLSSQualityLevels] =====
    /// <summary>启用档位比例覆盖（必须 true，否则 ForceDLAA 生效）。</summary>
    public bool QualityLevelsEnabled { get; set; } = true;
    /// <summary>各档位启用阈值：用同一比例锁档。单独档位可微调，null=跟随主比例。</summary>
    public float UltraPerfRatio { get; set; } = 0.50f;
    public float PerfRatio { get; set; } = 0.50f;
    public float BalancedRatio { get; set; } = 0.50f;
    public float QualityRatio { get; set; } = 0.50f;
    public float UltraQualityRatio { get; set; } = 0.50f;

    // ===== [DLSS] =====
    public bool ForceDlaa { get; set; } = false;
    public int OverrideAutoExposure { get; set; } = 0;      // -1/0/1
    public int OverrideAlphaUpscaling { get; set; } = 0;    // -1/0/1
    public string OverrideSharpening { get; set; } = "Default";
    public int OverrideDlssHud { get; set; } = 0;           // -1/0/1/2
    public int OverrideHdr { get; set; } = 0;               // -1/0/1
    public bool DisableDevWatermark { get; set; } = false;
    public bool VerboseLogging { get; set; } = false;

    // ===== [DLSSPresets] =====
    public string PresetDlaa { get; set; } = "Default";
    public string PresetUltraPerf { get; set; } = "Default";
    public string PresetPerf { get; set; } = "Default";
    public string PresetBalanced { get; set; } = "Default";
    public string PresetQuality { get; set; } = "Default";
    public string PresetUltraQuality { get; set; } = "Default";

    // ===== [Compatibility] =====
    public int ResolutionOffset { get; set; } = -1;
    public bool DynamicResolutionOverride { get; set; } = true;
    public int DynamicResolutionMinOffset { get; set; } = -1;
    public bool DisableIniMonitoring { get; set; } = false; // 必须 false 才能热重载
    public bool OverrideAppId { get; set; } = false;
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

    /// <summary>比例转 DLSSTweaks 的 0.0~1.0 字符串。</summary>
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
