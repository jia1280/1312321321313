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
    [PluginService] internal static IGameConfig GameConfig { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider Interop { get; private set; } = null!;
    [PluginService] internal static ISigScanner SigScanner { get; private set; } = null!;

    private const string CommandName = "/dlss";

    public Configuration Configuration { get; }
    public GraphicsConfigLock Locker { get; }
    public NgxDynamicLock DynamicLock { get; }
    public readonly WindowSystem WindowSystem = new("FF14Dlss");
    private readonly MainWindow mainWindow;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        MigrateConfig(Configuration);

        Locker = new GraphicsConfigLock(Configuration, GameConfig, Log);
        DynamicLock = new NgxDynamicLock(Configuration, GameConfig, Log, Interop, SigScanner);
        mainWindow = new MainWindow(this);
        WindowSystem.AddWindow(mainWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开 FF14 DLSS 档位控制器（性能/平衡/质量切换）"
        });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleMainUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        Framework.Update += OnFrameworkUpdate;

        Log.Information($"[FF14Dlss {GraphicsConfigLock.Build}] 已加载（游戏原生分辨率锁定模式）");
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        Locker.OnFrameworkUpdate();
        DynamicLock.TryInstall();
    }

    private void OnCommand(string command, string args)
    {
        var a = args.Trim();
        if (a.Equals("on", StringComparison.OrdinalIgnoreCase)) { Configuration.Enabled = true; Save(); }
        else if (a.Equals("off", StringComparison.OrdinalIgnoreCase)) { Configuration.Enabled = false; Save(); }
        else mainWindow.Toggle();
    }

    private void MigrateConfig(Configuration c)
    {
        // v1 -> v2: 去掉了超级性能(33%)，档位枚举整体前移一位。
        if (c.Version < 2)
        {
            // 旧枚举: 0=超级性能,1=性能,2=平衡,3=质量,4=超高,5=DLAA,6=自定义
            // 新枚举: 0=性能,1=平衡,2=质量,3=超高,4=DLAA,5=自定义
            int old = (int)c.Preset;
            c.Preset = old switch
            {
                0 => DlssPreset.Performance,   // 旧超级性能 -> 性能(游戏下限50)
                6 => DlssPreset.Custom,
                >= 5 => DlssPreset.DLAA,
                _ => (DlssPreset)Math.Clamp(old - 1, 0, 4),
            };
            c.CustomScalePercent = Math.Clamp(c.CustomScalePercent, 50, 100);
            c.Version = 2;
            Save();
            Log.Information("[FF14Dlss] 配置已迁移到 v2（去掉超级性能档，游戏下限50%）");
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
        Locker.Dispose();
        DynamicLock.Dispose();
        Save();
    }
}
