using System.Text;
using Dalamud.Plugin.Services;

namespace FF14Dlss;

/// <summary>
/// 管理 DLSSTweaks 的 dlsstweaks.ini：把所选档位比例写进所有质量档，
/// 依靠 DLSSTweaks 自带的 INI 热监控（DisableIniMonitoring=false）实时生效。
///
/// 为什么这样：DLSSTweaks 的 winmm.dll 在游戏最早阶段 hook NGX，时机远早于 Dalamud。
/// 它的 GetUI hook 实时读取 settings.qualities[].scalingRatio，改 INI 后下一帧即生效。
/// 插件只负责 UI + 改 INI，不再自己 hook，避免时机和稳定性问题。
/// </summary>
public sealed class DlssTweaksManager
{
    public const string Build = "v4.0";
    private readonly IPluginLog log;
    private readonly string iniPath;

    public string Status { get; private set; } = "未初始化";
    public bool IsActive { get; private set; }
    public int CurrentScale { get; private set; } = 58;
    public string Diagnostics => $"[{Build}] INI: {iniPath}\n当前比例: {CurrentScale}% (写入所有质量档)\n状态: {Status}";

    public DlssTweaksManager(IPluginLog log, string gameDir)
    {
        this.log = log;
        iniPath = Path.Combine(gameDir, "dlsstweaks.ini");
        Refresh();
    }

    /// <summary>从 INI 读取当前生效的 Balanced 比例（作为当前档位显示）。</summary>
    public void Refresh()
    {
        try
        {
            if (!File.Exists(iniPath)) { Status = "未找到 dlsstweaks.ini"; IsActive = false; return; }
            var lines = File.ReadAllLines(iniPath, Encoding.UTF8);
            bool inSection = false;
            foreach (var line in lines)
            {
                var t = line.Trim();
                if (t.StartsWith("[") && t.EndsWith("]"))
                {
                    inSection = t.Equals("[DLSSQualityLevels]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (inSection && t.StartsWith("Balanced", StringComparison.OrdinalIgnoreCase))
                {
                    var eq = t.IndexOf('=');
                    if (eq > 0 && float.TryParse(t[(eq + 1)..].Trim(), out var v))
                    {
                        CurrentScale = (int)Math.Round(v * 100);
                        Status = $"已就绪，当前 {CurrentScale}%";
                        IsActive = true;
                        return;
                    }
                }
            }
            Status = "INI 中未找到 Balanced 配置";
            IsActive = false;
        }
        catch (Exception ex) { Status = $"读取失败: {ex.Message}"; IsActive = false; }
    }

    /// <summary>把比例写进所有质量档（超级性能/性能/平衡/质量/超高/DLAA除外），保持档位锁一致。</summary>
    public bool ApplyScale(int percent)
    {
        try
        {
            if (!File.Exists(iniPath)) { Status = "未找到 dlsstweaks.ini"; return false; }
            var lines = File.ReadAllLines(iniPath, Encoding.UTF8);
            bool inSection = false;
            float ratio = percent / 100f;
            string ratioStr = ratio.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            string[] keys = { "UltraPerformance", "Performance", "Balanced", "Quality", "UltraQuality" };
            bool changed = false;

            for (int i = 0; i < lines.Length; i++)
            {
                var t = lines[i].Trim();
                if (t.StartsWith("[") && t.EndsWith("]"))
                {
                    inSection = t.Equals("[DLSSQualityLevels]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (!inSection) continue;
                foreach (var key in keys)
                {
                    if (t.StartsWith(key, StringComparison.OrdinalIgnoreCase) && t.Contains('='))
                    {
                        lines[i] = $"{key}={ratioStr}";
                        changed = true;
                        break;
                    }
                }
            }

            if (changed)
            {
                File.WriteAllLines(iniPath, lines, new UTF8Encoding(false));
                CurrentScale = percent;
                Status = $"已写入 {percent}% 到所有质量档（工具将热重载）";
                log.Information($"[FF14Dlss] 写入 dlsstweaks.ini: 所有档位 = {ratioStr}");
                IsActive = true;
            }
            else { Status = "INI 中未找到质量档配置行"; }
            return changed;
        }
        catch (Exception ex)
        {
            Status = $"写入失败: {ex.Message}";
            log.Error(ex, "[FF14Dlss] 写 INI 失败");
            return false;
        }
    }
}
