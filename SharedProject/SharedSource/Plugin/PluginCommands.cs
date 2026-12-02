namespace ShadowCulling;

public partial class Plugin
{
    private void RegisterCommands()
    {
        DebugConsole.RegisterCommand(
             command: "shadowcullingtoggle",
            helpMessage: "Toggles shadow culling on/off",
            flags: CommandFlags.DoNotRelayToServer,
            onCommandExecuted: (string[] args) =>
            {
                CullingEnabled = !CullingEnabled;
                if (!CullingEnabled)
                {
                    TryClearAll();
                }
            });

        DebugConsole.RegisterCommand(
             command: "shadowcullingdebugdraw",
            helpMessage: "Toggles debug drawing on/off",
            flags: CommandFlags.DoNotRelayToServer,
            onCommandExecuted: (string[] args) =>
            {
                DebugDrawingEnabled = !DebugDrawingEnabled;
            });

        DebugConsole.RegisterCommand(
             command: "shadowcullingstats",
            helpMessage: "Prints shadow culling performance statistics and resets the measurement window",
            flags: CommandFlags.DoNotRelayToServer,
            onCommandExecuted: (string[] args) =>
            {
                LogCullingStats();
                lastPerformanceLogTime = Timing.TotalTime;
            });
    }
}