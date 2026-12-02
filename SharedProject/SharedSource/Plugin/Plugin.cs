using HarmonyLib;

namespace ShadowCulling;

public partial class Plugin : IBarotraumaPlugin
{
    public const string ModPrefix = "shadowculling";
    public static readonly IDebugConsole DebugConsole = PluginServiceProvider.GetService<IDebugConsole>();
    public static readonly ISettingsService SettingsService = PluginServiceProvider.GetService<ISettingsService>();
    public static readonly IHarmonyProvider HarmonyProvider = PluginServiceProvider.GetService<IHarmonyProvider>();

    [MethodImpl(MethodImplOptions.NoOptimization)]
    public void Init()
    {
        HarmonyProvider.PatchAll();

        CreateSettings();
        RegisterCommands();

        InitializeProjectSpecific();
    }

    public partial void InitializeProjectSpecific();

    public partial void DisposeProjectSpecific();

    [MethodImpl(MethodImplOptions.NoOptimization)]
    public void OnContentLoaded()
    {
 
    }

    [MethodImpl(MethodImplOptions.NoOptimization)]
    public void Dispose()
    {
        DisposeProjectSpecific();
    }
}