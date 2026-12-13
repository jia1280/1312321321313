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
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider Interop { get; private set; } = null!;
    [PluginService] internal static IGameConfig GameConfig { get; private set; } = null!;

    private const string CommandName = "/dlss";

    public Configuration Configuration { get; }
    public NgxHook Hook { get; }
    public readonly WindowSystem WindowSystem = new("FF14Dlss");
    private readonly MainWindow mainWindow;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        Hook = new NgxHook(Configuration, Log, Interop, GameConfig);
        mainWindow = new MainWindow(this);
        WindowSystem.AddWindow(mainWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开 FF14 DLSS 档位控制器（性能/平衡/质量切换，强制常驻）"
        });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleMainUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        Framework.Update += OnFrameworkUpdate;

        Log.Information($"[FF14Dlss] 已加载 v{PluginInterface.Manifest.AssemblyVersion}");
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        // 反复尝试：DLSS 模块通常在进入游戏后（首帧渲染时）才加载。
        Hook.TryInstall();
    }

    private void OnCommand(string command, string args)
    {
        if (args.Trim().Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            Configuration.Enabled = true; Save();
        }
        else if (args.Trim().Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            Configuration.Enabled = false; Save();
        }
        else
        {
            mainWindow.Toggle();
        }
    }

    public void Save() => PluginInterface.SavePluginConfig(Configuration);

    public void ApplyPreset(DlssPreset preset)
    {
        Configuration.Preset = preset;
        Save();
        Log.Information($"[FF14Dlss] 切换到 {preset.DisplayName()}（渲染比例 {preset.ScalePercent(Configuration.CustomScalePercent)}%）");
    }

    private void ToggleMainUi() => mainWindow.Toggle();

    public void Dispose()
    {
        Framework.Update -= OnFrameworkUpdate;
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleMainUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        WindowSystem.RemoveAllWindows();
        CommandManager.RemoveHandler(CommandName);
        Hook.Dispose();
        Save();
    }
}
