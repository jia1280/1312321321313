using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace FF14Dlss.Windows;

public sealed class MainWindow : Window
{
    private readonly Plugin plugin;
    private static readonly string[] PresetNames =
    {
        "超级性能 (33%)", "性能 (50%)", "平衡 (58%)", "质量 (67%)", "超高画质 (77%)", "DLAA / 原生 (100%)", "自定义",
    };

    public MainWindow(Plugin plugin) : base("FF14 DLSS 控制器", ImGuiWindowFlags.AlwaysAutoResize)
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new System.Numerics.Vector2(430, 300),
            MaximumSize = new System.Numerics.Vector2(600, 800),
        };
    }

    public override void Draw()
    {
        var cfg = plugin.Configuration;

        ImGui.TextColored(new System.Numerics.Vector4(0.4f, 0.8f, 1f, 1f), $"FF14 DLSS 档位控制器  [{NgxHook.Build}]");
        ImGui.Separator();
        ImGui.TextWrapped("接管游戏传给 DLSS 的渲染比例，实现游戏内缺少的 性能/平衡/质量 档位，并强制常驻、解除动态分辨率。");
        ImGui.Spacing();

        // 状态
        var statusColor = plugin.Hook.IsActive
            ? new System.Numerics.Vector4(0.4f, 1f, 0.4f, 1f)
            : new System.Numerics.Vector4(1f, 0.7f, 0.3f, 1f);
        ImGui.TextColored(statusColor, $"状态: {plugin.Hook.Status}");
        ImGui.Text($"总开关: {(cfg.Enabled ? "开启" : "关闭")}  (/dlss on / /dlss off)");
        ImGui.TextColored(new System.Numerics.Vector4(0.6f, 0.6f, 0.6f, 1f), $"档位比例: {cfg.Preset.ScalePercent(cfg.CustomScalePercent)}% / 强制档位: {(cfg.ForcePerfQuality ? "开" : "关")} / 锁动态: {(cfg.LockDynamicRange ? "开" : "关")}");
        ImGui.TextWrapped(plugin.Hook.Diagnostics);
        ImGui.Spacing();

        var enabled = cfg.Enabled;
        if (ImGui.Checkbox("启用 DLSS 接管", ref enabled))
        {
            cfg.Enabled = enabled;
            plugin.Save();
        }

        ImGui.Separator();
        ImGui.Text("选择 DLSS 档位：");
        var preset = (int)cfg.Preset;
        if (ImGui.Combo("档位##preset", ref preset, PresetNames, PresetNames.Length))
        {
            plugin.ApplyPreset((DlssPreset)preset);
        }
        ImGui.TextColored(new System.Numerics.Vector4(0.8f, 0.8f, 0.8f, 1f),
            $"当前渲染比例: {cfg.Preset.ScalePercent(cfg.CustomScalePercent)}% 每轴（面积约 {cfg.Preset.ScalePercent(cfg.CustomScalePercent) * cfg.Preset.ScalePercent(cfg.CustomScalePercent) / 100f:F0}%）");

        if (cfg.Preset == DlssPreset.Custom)
        {
            var pct = cfg.CustomScalePercent;
            if (ImGui.SliderInt("自定义比例 %", ref pct, 25, 100))
            {
                cfg.CustomScalePercent = pct;
                plugin.Save();
            }
        }
        ImGui.Spacing();

        var forceQ = cfg.ForcePerfQuality;
        if (ImGui.Checkbox("强制 PerfQuality 档位（影响 DLSS 预设选择）", ref forceQ))
        { cfg.ForcePerfQuality = forceQ; plugin.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("同时改写 NGX 的 PerfQualityValue，让 DLSS 内部预设与目标档位一致。");

        var lockDyn = cfg.LockDynamicRange;
        if (ImGui.Checkbox("锁定动态分辨率范围（防游戏拉回动态）", ref lockDyn))
        { cfg.LockDynamicRange = lockDyn; plugin.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("把 DLSS 返回给游戏的动态 min/max 渲染范围固定到所选比例。");

        ImGui.Separator();
        var verbose = cfg.VerboseLog;
        if (ImGui.Checkbox("详细日志（写入 /xllog，调试用）", ref verbose))
        { cfg.VerboseLog = verbose; plugin.Save(); }

        ImGui.Spacing();
        ImGui.TextColored(new System.Numerics.Vector4(1f, 0.85f, 0.4f, 1f), "提示：");
        ImGui.BulletText("切换档位立即生效，无需重启游戏。");
        ImGui.BulletText("若游戏内原本显示灰度/锁定的滑条，本插件直接在 NGX 层接管，绕过游戏 UI 限制。");
        ImGui.BulletText("不依赖 DLSSTweaksConfig / dlsstweaks.ini / winmm.dll；换任何版本 nvngx_dlss.dll 均可。");
        ImGui.BulletText("状态若长期停在“等待加载”，先进一次登录界面触发 DLSS 初始化。");
    }
}
