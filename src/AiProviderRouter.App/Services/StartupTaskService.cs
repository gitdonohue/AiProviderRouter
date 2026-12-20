using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel;

namespace AiProviderRouter.App.Services;

public sealed record StartupTaskStatus(bool IsSupported, bool IsEnabled, string StatusNote);

/// <summary>
/// Manages the MSIX startupTask extension used by the Microsoft Store package.
/// The unpackaged build keeps using the per-user Run key handled by AutoStartManager.
/// </summary>
public static class StartupTaskService
{
    public const string TaskId = "AiProviderRouterStartupTask";

    public static bool IsLaunchedByStartupTask()
    {
        try
        {
            return Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs().Kind == ExtendedActivationKind.StartupTask;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<StartupTaskStatus> GetStatusAsync()
    {
        try
        {
            var task = await StartupTask.GetAsync(TaskId);
            return FromState(task.State);
        }
        catch (Exception ex)
        {
            return new StartupTaskStatus(false, false, "Unavailable: " + ex.Message);
        }
    }

    public static async Task<StartupTaskStatus> SetEnabledAsync(bool enable)
    {
        try
        {
            var task = await StartupTask.GetAsync(TaskId);
            if (enable)
            {
                return FromState(await task.RequestEnableAsync());
            }

            task.Disable();
            return FromState(task.State);
        }
        catch (Exception ex)
        {
            return new StartupTaskStatus(false, false, "Unavailable: " + ex.Message);
        }
    }

    private static StartupTaskStatus FromState(StartupTaskState state) => state switch
    {
        StartupTaskState.Enabled => new StartupTaskStatus(true, true, "Starts with Windows at sign-in, hidden in the tray."),
        StartupTaskState.EnabledByPolicy => new StartupTaskStatus(false, true, "Starts with Windows by system policy."),
        StartupTaskState.Disabled => new StartupTaskStatus(true, false, "Only starts when launched."),
        StartupTaskState.DisabledByUser => new StartupTaskStatus(false, false, "Disabled in Windows Settings > Apps > Startup. Enable AiProviderRouter there to turn this back on."),
        StartupTaskState.DisabledByPolicy => new StartupTaskStatus(false, false, "Disabled by system policy."),
        _ => new StartupTaskStatus(false, false, "Startup task unavailable."),
    };
}
