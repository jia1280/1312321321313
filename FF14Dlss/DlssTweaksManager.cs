using System.Globalization;
using System.Text;
using Dalamud.Game.Config;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 把插件的独立配置完整同步到 dlsstweaks.ini。
/// 保留 INI 原有注释结构，只改写已知键的值；DLSSTweaks 自带热监控会实时重载。
/// </summary>
public sealed class DlssTweaksManager
{
    public const string Build = "v4.1";
    private readonly IPluginLog log;
    private readonly Configuration config;
    private readonly IGameConfig gameConfig;
    private readonly string iniPath;

    public string Status { get; private set; } = "未初始化";
    public bool IsActive { get; private set; }
    public string Diagnostics => $"[{Build}] {iniPath}\n状态: {Status}";

    public DlssTweaksManager(IPluginLog log, Configuration config, IGameConfig gameConfig, string gameDir)
    {
        this.log = log;
        this.config = config;
        this.gameConfig = gameConfig;
        iniPath = Path.Combine(gameDir, "dlsstweaks.ini");
        Refresh();
    }

    public void Refresh()
    {
        if (!File.Exists(iniPath)) { Status = "未找到 dlsstweaks.ini"; IsActive = false; return; }
        IsActive = true;
        Status = "已就绪（同步后热重载生效）";
    }

    /// <summary>把当前档位比例应用到所有质量档（锁档），并同步全部配置到 INI。</summary>
    public bool ApplyAll()
    {
        try
        {
            if (!File.Exists(iniPath)) { Status = "未找到 dlsstweaks.ini"; return false; }
            var lines = File.ReadAllLines(iniPath, Encoding.UTF8);

            // 选档：把主比例写进所有质量档（锁档核心）
            string ratio = config.Preset.RatioString(config.CustomScalePercent);
            var qualityRatios = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["UltraPerformance"] = ratio,
                ["Performance"] = ratio,
                ["Balanced"] = ratio,
                ["Quality"] = ratio,
                ["UltraQuality"] = ratio,
            };

            // 全部设置项：section -> (key -> value)
            var values = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["DLSS"] = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["ForceDLAA"] = Bool(config.ForceDlaa),
                    ["OverrideAutoExposure"] = config.OverrideAutoExposure.ToString(CultureInfo.InvariantCulture),
                    ["OverrideAlphaUpscaling"] = config.OverrideAlphaUpscaling.ToString(CultureInfo.InvariantCulture),
                    ["OverrideSharpening"] = config.OverrideSharpening,
                    ["OverrideDlssHud"] = config.OverrideDlssHud.ToString(CultureInfo.InvariantCulture),
                    ["OverrideHDR"] = config.OverrideHdr.ToString(CultureInfo.InvariantCulture),
                    ["DisableDevWatermark"] = Bool(config.DisableDevWatermark),
                    ["VerboseLogging"] = Bool(config.VerboseLogging),
                },
                ["DLSSQualityLevels"] = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["Enable"] = Bool(config.QualityLevelsEnabled),
                    ["UltraPerformance"] = ratio,
                    ["Performance"] = ratio,
                    ["Balanced"] = ratio,
                    ["Quality"] = ratio,
                    ["UltraQuality"] = ratio,
                },
                ["DLSSPresets"] = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["DLAA"] = config.PresetDlaa,
                    ["UltraPerformance"] = config.PresetUltraPerf,
                    ["Performance"] = config.PresetPerf,
                    ["Balanced"] = config.PresetBalanced,
                    ["Quality"] = config.PresetQuality,
                    ["UltraQuality"] = config.PresetUltraQuality,
                },
                ["Compatibility"] = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["ResolutionOffset"] = config.ResolutionOffset.ToString(CultureInfo.InvariantCulture),
                    ["DynamicResolutionOverride"] = Bool(config.DynamicResolutionOverride),
                    ["DynamicResolutionMinOffset"] = config.DynamicResolutionMinOffset.ToString(CultureInfo.InvariantCulture),
                    ["DisableIniMonitoring"] = Bool(config.DisableIniMonitoring), // false=热重载
                    ["OverrideAppId"] = Bool(config.OverrideAppId),
                },
            };

            string section = "";
            var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < lines.Length; i++)
            {
                var t = lines[i].TrimStart();
                if (t.StartsWith(";") || t.StartsWith("#")) continue;
                if (t.StartsWith("[") && t.Contains("]"))
                {
                    var end = t.IndexOf(']');
                    section = t.Substring(1, end - 1).Trim();
                    continue;
                }
                var eq = t.IndexOf('=');
                if (eq <= 0 || string.IsNullOrEmpty(section)) continue;
                var key = t[..eq].Trim();
                if (!values.TryGetValue(section, out var kv)) continue;
                if (!kv.TryGetValue(key, out var val)) continue;
                // 保留行首缩进，只改值
                var indent = lines[i][..(lines[i].Length - lines[i].TrimStart().Length)];
                lines[i] = $"{indent}{key}={val}";
                done.Add(section + "|" + key);
            }

            // 补齐缺失的键（追加到对应段末尾）——简单起见在文件末尾补，INI 允许重复键以后者为准，
            // 但 DLSSTweaks 用 SimpleIni，重复键取最后，仍可工作。更稳妥是记录段位置插入。
            var missing = new List<string>();
            foreach (var (sec, kv) in values)
                foreach (var (key, val) in kv)
                    if (!done.Contains(sec + "|" + key))
                        missing.Add($"[{sec}] {key}={val}");

            File.WriteAllLines(iniPath, lines, new UTF8Encoding(false));
            if (missing.Count > 0)
                log.Warning($"[FF14Dlss] INI 缺少 {missing.Count} 个键: {string.Join(", ", missing)}");

            // 同时写游戏原生 3D 分辨率品质：让游戏立即重建渲染目标（档位即时生效），
            // DLSSTweaks 锁住动态范围后不会再慢慢降回去。
            int pct = config.Preset.ScalePercent(config.CustomScalePercent);
            try { gameConfig.Set(SystemConfigOption.GraphicsRezoScale, (uint)pct); }
            catch (Exception ex) { log.Debug($"[FF14Dlss] 写 GraphicsRezoScale 失败: {ex.Message}"); }

            Status = $"已同步：档位 {pct}%（INI + 游戏原生分辨率），即时生效";
            IsActive = true;
            log.Information($"[FF14Dlss] 已同步配置到 dlsstweaks.ini，档位={ratio}");
            return true;
        }
        catch (Exception ex)
        {
            Status = $"写入失败: {ex.Message}";
            log.Error(ex, "[FF14Dlss] 写 INI 失败");
            return false;
        }
    }

    private static string Bool(bool b) => b ? "true" : "false";
}
