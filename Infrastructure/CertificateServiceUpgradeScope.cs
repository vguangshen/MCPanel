using System;
using System.IO;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace MCPanel
{
    // Linked into the net45 native installer as well as the net462 panel.
    // Only suspend the certificate service registered to this exact installation.
    internal sealed class CertificateServiceUpgradeScope
    {
        internal const string ServiceName = "MCPanelCertificate";
        private readonly string _root;
        private bool _resume;

        private CertificateServiceUpgradeScope(string root) { _root = root; }

        internal static bool MatchesServiceImage(string image, string root)
        {
            if (string.IsNullOrWhiteSpace(image) || string.IsNullOrWhiteSpace(root)) return false;
            var match = Regex.Match(Environment.ExpandEnvironmentVariables(image),
                @"^\s*(?:""(?<exe>[^""]+)""|(?<exe>\S+))\s+--certificate-service\s+(?:""(?<root>[^""]+)""|(?<root>\S+))\s*$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!match.Success) return false;
            try
            {
                var expected = Path.GetFullPath(root).TrimEnd('\\', '/');
                var executable = match.Groups["exe"].Value;
                var argument = match.Groups["root"].Value;
                return Path.IsPathRooted(executable) && Path.IsPathRooted(argument) &&
                    string.Equals(Path.GetFullPath(executable), Path.Combine(expected, "MCPanel.exe"), StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(Path.GetFullPath(argument).TrimEnd('\\', '/'), expected, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return false; }
        }

        private static bool Owns(string root)
        {
            using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceName))
            {
                return MatchesServiceImage(key == null ? "" : Convert.ToString(key.GetValue("ImagePath")), root);
            }
        }

        internal static CertificateServiceUpgradeScope Suspend(string root)
        {
            var scope = new CertificateServiceUpgradeScope(root);
            if (!Owns(root)) return scope;
            using (var controller = new ServiceController(ServiceName))
            {
                var state = controller.Status;
                if (state == ServiceControllerStatus.Stopped) return scope;
                if (state == ServiceControllerStatus.StopPending)
                {
                    controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMinutes(4));
                    return scope;
                }
                if (state == ServiceControllerStatus.StartPending)
                    controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(45));
                scope._resume = true;
                try
                {
                    controller.Stop();
                    controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMinutes(4));
                }
                catch (Exception error)
                {
                    var warning = scope.Resume();
                    throw new InvalidOperationException("证书续期服务无法安全停止，已取消更新。" + warning, error);
                }
            }
            return scope;
        }

        // Idempotent. Call after successful deployment and again in finally
        // so an update rollback also resumes a previously running service.
        internal string Resume()
        {
            if (!_resume) return "";
            _resume = false;
            try
            {
                if (!Owns(_root)) throw new InvalidOperationException("证书服务注册已变化。");
                using (var controller = new ServiceController(ServiceName))
                {
                    if (controller.Status == ServiceControllerStatus.StopPending)
                        controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMinutes(4));
                    if (controller.Status == ServiceControllerStatus.Stopped) controller.Start();
                    controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60));
                }
                return "";
            }
            catch (Exception)
            {
                return "SSL 证书续期服务未能恢复，请检查 Windows 服务 MCPanelCertificate 并手动启动。";
            }
        }
    }
}
