using Dalamud.Configuration;

namespace FF14Dlss;

/// <summary>插件配置，由 Dalamud 自动序列化到 pluginConfigs/FF14Dlss.json。</summary>
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>是否启用接管，关闭后完全不干预 DLSS。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>选中的 DLSS 档位。</summary>
    public DlssPreset Preset { get; set; } = DlssPreset.Balanced;

    /// <summary>自定义渲染缩放百分比（25~100），仅 Preset=Custom 生效。</summary>
    public int CustomScalePercent { get; set; } = 58;

    /// <summary>同时强制 PerfQualityValue 为所选档位（影响 DLSS 内部预设选择）。</summary>
    public bool ForcePerfQuality { get; set; } = true;

    /// <summary>同时锁定动态分辨率 min/max，防止游戏把比例拉回动态区间。</summary>
    public bool LockDynamicRange { get; set; } = true;

    /// <summary>调试日志：每次覆盖输出到 /xllog（很吵，默认关）。</summary>
    public bool VerboseLog { get; set; } = false;
}

/// <summary>档位 → 每轴渲染缩放百分比。与你原来锁的 0.58=平衡一致。</summary>
public enum DlssPreset
{
    UltraPerformance = 0, // 33%
    Performance = 1,      // 50%
    Balanced = 2,         // 58%
    Quality = 3,          // 67%
    UltraQuality = 4,     // 77%
    DLAA = 5,             // 100%
    Custom = 6,
}

public static class PresetExtensions
{
    /// <summary>NVSDK_NGX_PerfQuality_Value 枚举数值。</summary>
    public static int ToNgxQuality(this DlssPreset preset) => preset switch
    {
        DlssPreset.UltraPerformance => 3, // UltraPerformance
        DlssPreset.Performance => 0,      // MaxPerf
        DlssPreset.Balanced => 1,         // Balanced
        DlssPreset.Quality => 2,          // MaxQuality
        DlssPreset.UltraQuality => 4,     // UltraQuality
        DlssPreset.DLAA => 5,             // DLAA
        _ => 1,
    };

    /// <summary>每轴渲染比例百分比：OutWidth = Width * pct/100。</summary>
    public static int ScalePercent(this DlssPreset preset, int custom) => preset switch
    {
        DlssPreset.UltraPerformance => 33,
        DlssPreset.Performance => 50,
        DlssPreset.Balanced => 58,
        DlssPreset.Quality => 67,
        DlssPreset.UltraQuality => 77,
        DlssPreset.DLAA => 100,
        _ => Math.Clamp(custom, 25, 100),
    };

    public static string DisplayName(this DlssPreset preset) => preset switch
    {
        DlssPreset.UltraPerformance => "超级性能 (33%)",
        DlssPreset.Performance => "性能 (50%)",
        DlssPreset.Balanced => "平衡 (58%)",
        DlssPreset.Quality => "质量 (67%)",
        DlssPreset.UltraQuality => "超高画质 (77%)",
        DlssPreset.DLAA => "DLAA / 原生 (100%)",
        _ => "自定义",
    };
}
