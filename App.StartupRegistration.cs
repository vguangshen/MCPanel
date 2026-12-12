using System.Windows;

namespace MCPanel;

public partial class App
{
    private void App_StartupRegistration(object sender, StartupEventArgs e)
    {
        if (IsNonInteractiveLaunch(e.Args) || InstallerRegistration.IsUninstallInProgress())
        {
            return;
        }

        try
        {
            StartupRegistrationBootstrapper.EnsureDefaultRegistration();
        }
        catch (Exception ex)
        {
            // Startup registration must never block MCPanel from opening.
            WriteLifecycleError("注册开机自启动失败", ex);
        }
    }

    internal static bool IsNonInteractiveLaunch(string[] arguments)
    {
        if (ExpressInstaller.IsRequest(arguments) || PanelBootServices.IsRequest(arguments) ||
            arguments.Contains(PanelBootServices.RegisterArgument, StringComparer.OrdinalIgnoreCase) ||
            NginxWindowsServiceHost.IsServiceRequest(arguments) ||
            TomcatWindowsServiceHost.IsServiceRequest(arguments) ||
            FrpWindowsServiceHost.IsServiceRequest(arguments) ||
            WebsiteCertificateWindowsServiceHost.IsServiceRequest(arguments) ||
            EnvironmentInstallWorker.IsWorkerRequest(arguments) ||
            ProductInstallWorker.IsWorkerRequest(arguments) ||
            TomcatProductStartupManager.IsRestoreRequest(arguments))
        {
            return true;
        }

        return arguments.Any(argument =>
            string.Equals(argument, "--wait-update-plan", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(argument, "--apply-update", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(argument, InstallerRegistration.RegisterArgument, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(argument, InstallationCleanupWorker.Argument, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(argument, WebDirectorySecurity.RepairArgument, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(argument, InstallDirectorySecurity.Argument, StringComparison.OrdinalIgnoreCase));
    }
}
