using System.Diagnostics;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FF14Dlss.Windows;

namespace FF14Dlss;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private const string CommandName = "/dlss";

    public Configuration Configuration { get; }
    public DlssTweaksManager Tweaks { get; }
    public readonly WindowSystem WindowSystem = new("FF14Dlss");
    private readonly MainWindow mainWindow;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        // 游戏目录 = ffxiv_dx11.exe 所在目录
        var exeDir = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule!.FileName) ?? "";
        Tweaks = new DlssTweaksManager(Log, exeDir);

        mainWindow = new MainWindow(this);
        WindowSystem.AddWindow(mainWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开 FF14 DLSS 档位控制器（性能/平衡/质量切换，实时生效）"
        });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleMainUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;

        Log.Information($"[FF14Dlss {DlssTweaksManager.Build}] 已加载，INI={Tweaks.Status}");
    }

    private void OnCommand(string command, string args)
    {
        var a = args.Trim();
        if (a.Equals("on", StringComparison.OrdinalIgnoreCase)) { Configuration.Enabled = true; Save(); }
        else if (a.Equals("off", StringComparison.OrdinalIgnoreCase)) { Configuration.Enabled = false; Save(); }
        else mainWindow.Toggle();
    }

    public void Save() => PluginInterface.SavePluginConfig(Configuration);

    public void ApplyPreset(DlssPreset preset)
    {
        Configuration.Preset = preset;
        var pct = preset.ScalePercent(Configuration.CustomScalePercent);
        Tweaks.ApplyScale(pct);
        Save();
        Log.Information($"[FF14Dlss] 切换到 {preset.DisplayName()}（{pct}%），已写入 INI");
    }

    public void ApplyCustom(int percent)
    {
        Configuration.CustomScalePercent = percent;
        Configuration.Preset = DlssPreset.Custom;
        Tweaks.ApplyScale(percent);
        Save();
    }

    private void ToggleMainUi()
    {
        Tweaks.Refresh();
        mainWindow.Toggle();
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleMainUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        WindowSystem.RemoveAllWindows();
        CommandManager.RemoveHandler(CommandName);
        Save();
    }
}
