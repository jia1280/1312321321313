using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace FF14Dlss.Windows;

public sealed class MainWindow : Window
{
    private readonly Plugin plugin;
    private static readonly string[] PresetNames =
    {
        "性能 (50%，游戏下限)", "平衡 (58%)", "质量 (67%)", "超高画质 (77%)", "原生/DLAA (100%)", "自定义",
    };
    private static readonly string[] TriState = { "默认(0)", "强制开启(1)", "强制关闭(-1)" };
    private static readonly string[] Presets = { "Default", "A", "B", "C", "D", "E", "F", "K" };

    public MainWindow(Plugin plugin) : base("FF14 DLSS 控制器", ImGuiWindowFlags.AlwaysAutoResize)
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new System.Numerics.Vector2(460, 320),
            MaximumSize = new System.Numerics.Vector2(680, 900),
        };
    }

    private static int TriToIndex(int v) => v == 1 ? 1 : v == -1 ? 2 : 0;
    private static int IndexToTri(int i) => i == 1 ? 1 : i == 2 ? -1 : 0;
    private static int PresetToIndex(string p) { var i = Array.IndexOf(Presets, p); return i < 0 ? 0 : i; }

    public override void Draw()
    {
        var c = plugin.Configuration;
        plugin.Tweaks.Refresh();

        ImGui.TextColored(new System.Numerics.Vector4(0.4f, 0.8f, 1f, 1f), $"FF14 DLSS 档位控制器  [{DlssTweaksManager.Build}]");
        ImGui.Separator();
        ImGui.TextColored(plugin.Tweaks.IsActive
                ? new System.Numerics.Vector4(0.4f, 1f, 0.4f, 1f)
                : new System.Numerics.Vector4(1f, 0.6f, 0.3f, 1f),
            plugin.Tweaks.IsActive ? "● 已接管（DLSSTweaks 热重载）" : "● 未就绪");
        ImGui.TextWrapped(plugin.Tweaks.Status);
        ImGui.Spacing();

        // ===== 档位主控制 =====
        ImGui.TextColored(new System.Numerics.Vector4(1f, 0.85f, 0.4f, 1f), "◆ DLSS 档位（切换立即生效）");
        var preset = (int)c.Preset;
        if (ImGui.Combo("档位##preset", ref preset, PresetNames, PresetNames.Length))
            plugin.ApplyPreset((DlssPreset)preset);
        int pct = c.Preset.ScalePercent(c.CustomScalePercent);
        ImGui.Text($"渲染比例: {pct}% 每轴（面积约 {pct * pct / 100f:F0}%）");
        if (c.Preset == DlssPreset.Custom)
        {
            var custom = c.CustomScalePercent;
            if (ImGui.SliderInt("自定义比例 %", ref custom, 50, 100)) plugin.ApplyCustom(custom);
        }
        ImGui.Spacing();

        // ===== 各档位比例 =====
        if (ImGui.CollapsingHeader("各档位比例（高级·可单独微调）"))
        {
            ImGui.TextWrapped("默认所有档位锁同一比例。想恢复原生档位差异可分别设置。");
            var chk = c.QualityLevelsEnabled;
            if (ImGui.Checkbox("启用档位比例覆盖", ref chk)) { c.QualityLevelsEnabled = chk; plugin.ApplySettings(); }
            ImGui.SameLine(); ImGui.TextDisabled("(关闭则 ForceDLAA 生效)");
            RatioSlider("超级性能", c.UltraPerfRatio, v => c.UltraPerfRatio = v);
            RatioSlider("性能", c.PerfRatio, v => c.PerfRatio = v);
            RatioSlider("平衡", c.BalancedRatio, v => c.BalancedRatio = v);
            RatioSlider("质量", c.QualityRatio, v => c.QualityRatio = v);
            RatioSlider("超高画质", c.UltraQualityRatio, v => c.UltraQualityRatio = v);
        }

        // ===== DLSS 效果 =====
        if (ImGui.CollapsingHeader("DLSS 效果设置"))
        {
            var fd = c.ForceDlaa;
            if (ImGui.Checkbox("强制 DLAA（全分辨率抗锯齿）", ref fd)) { c.ForceDlaa = fd; plugin.ApplySettings(); }
            TriCombo("自动曝光", c.OverrideAutoExposure, v => c.OverrideAutoExposure = v);
            TriCombo("Alpha 超分", c.OverrideAlphaUpscaling, v => c.OverrideAlphaUpscaling = v);
            TriCombo("DLSS 调试 HUD", c.OverrideDlssHud, v => c.OverrideDlssHud = v);
            TriCombo("HDR 线性空间", c.OverrideHdr, v => c.OverrideHdr = v);
            var sharp = c.OverrideSharpening;
            if (ImGui.InputText("锐化(Default/disable/-1~1)", ref sharp, 32)) { c.OverrideSharpening = sharp; plugin.ApplySettings(); }
            var wm = c.DisableDevWatermark;
            if (ImGui.Checkbox("移除开发版水印", ref wm)) { c.DisableDevWatermark = wm; plugin.ApplySettings(); }
            var vlog = c.VerboseLogging;
            if (ImGui.Checkbox("详细日志(dlsstweaks.log)", ref vlog)) { c.VerboseLogging = vlog; plugin.ApplySettings(); }
        }

        // ===== DLSS 预设 =====
        if (ImGui.CollapsingHeader("DLSS 预设 (A~K)"))
        {
            ImGui.TextWrapped("DLSS 3.1+ 内部模型预设。Default=游戏默认，K=新模型。一般保持默认。");
            PreCombo("DLAA 预设", c.PresetDlaa, v => c.PresetDlaa = v);
            PreCombo("超级性能预设", c.PresetUltraPerf, v => c.PresetUltraPerf = v);
            PreCombo("性能预设", c.PresetPerf, v => c.PresetPerf = v);
            PreCombo("平衡预设", c.PresetBalanced, v => c.PresetBalanced = v);
            PreCombo("质量预设", c.PresetQuality, v => c.PresetQuality = v);
            PreCombo("超高预设", c.PresetUltraQuality, v => c.PresetUltraQuality = v);
        }

        // ===== 兼容性 =====
        if (ImGui.CollapsingHeader("兼容性（一般不用改）"))
        {
            var ro = c.ResolutionOffset;
            if (ImGui.InputInt("分辨率偏移(DLAA时)", ref ro)) { c.ResolutionOffset = ro; plugin.ApplySettings(); }
            var dro = c.DynamicResolutionOverride;
            if (ImGui.Checkbox("动态分辨率覆盖", ref dro)) { c.DynamicResolutionOverride = dro; plugin.ApplySettings(); }
            var dmo = c.DynamicResolutionMinOffset;
            if (ImGui.InputInt("动态分辨率最小偏移", ref dmo)) { c.DynamicResolutionMinOffset = dmo; plugin.ApplySettings(); }
            var oai = c.OverrideAppId;
            if (ImGui.Checkbox("OverrideAppId", ref oai)) { c.OverrideAppId = oai; plugin.ApplySettings(); }
            var dim = c.DisableIniMonitoring;
            if (ImGui.Checkbox("禁用 INI 监控（改档将需重启！）", ref dim)) { c.DisableIniMonitoring = dim; plugin.ApplySettings(); }
            if (dim) ImGui.TextColored(new System.Numerics.Vector4(1f, 0.4f, 0.4f, 1f), "警告：勾选后档位切换不再实时生效！");
        }

        ImGui.Separator();
        ImGui.TextDisabled("命令 /dlss 打开窗口 · 设置写入 dlsstweaks.ini 并热重载");
    }

    private void RatioSlider(string label, float cur, Action<float> setter)
    {
        int pct = (int)Math.Round(cur * 100);
        if (ImGui.SliderInt(label, ref pct, 0, 100)) setter(pct / 100f);
    }
    private void TriCombo(string label, int cur, Action<int> setter)
    {
        var idx = TriToIndex(cur);
        if (ImGui.Combo(label, ref idx, TriState, TriState.Length)) setter(IndexToTri(idx));
    }
    private void PreCombo(string label, string cur, Action<string> setter)
    {
        var idx = PresetToIndex(cur);
        if (ImGui.Combo(label, ref idx, Presets, Presets.Length)) setter(Presets[idx]);
    }
}
