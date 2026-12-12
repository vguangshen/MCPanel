using System;
using System.IO;
using System.Collections.Generic;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace MCPanel
{
    // Linked into the net45 native installer as well as the net462 panel.
    // Only suspend services whose registered executable belongs to this installation.
    internal sealed class PanelServiceUpgradeScope
    {
        internal const string ServiceName = "MCPanelCertificate";
        private readonly string _root;
        private static readonly Dictionary<string, string> HostArguments = new Dictionary<string, string>
        {
            { "MCGoPanelExpress", "--express-service" },
            { ServiceName, "--certificate-service" }, { "MCGoPanelHost", "--panel-service" },
            { "MCGoPanelAccountApi", "--account-api-service" }, { "MCPanelFrp", "--frp-service" },
            { "nginx", "--nginx-service" }, { "MCPanelTomcat", "--tomcat-service" }
        };
        private readonly List<string> _resume = new List<string>();

        private PanelServiceUpgradeScope(string root) { _root = root; }

        internal static bool MatchesServiceImage(string image, string root, string argumentName = "--certificate-service", bool componentRoot = false)
        {
            if (string.IsNullOrWhiteSpace(image) || string.IsNullOrWhiteSpace(root)) return false;
            var match = Regex.Match(Environment.ExpandEnvironmentVariables(image),
                @"^\s*(?:""(?<exe>[^""]+)""|(?<exe>\S+))\s+" + Regex.Escape(argumentName) + @"\s+(?:""(?<root>[^""]+)""|(?<root>\S+))\s*$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!match.Success) return false;
            try
            {
                var expected = Path.GetFullPath(root).TrimEnd('\\', '/');
                var executable = match.Groups["exe"].Value;
                var argument = match.Groups["root"].Value;
                return Path.IsPathRooted(executable) && Path.IsPathRooted(argument) &&
                    string.Equals(Path.GetFullPath(executable), Path.Combine(expected, "MCPanel.exe"), StringComparison.OrdinalIgnoreCase) &&
                    (componentRoot || string.Equals(Path.GetFullPath(argument).TrimEnd('\\', '/'), expected, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception) { return false; }
        }

        internal static bool Owns(string root, string name)
        {
            string flag;
            if (!HostArguments.TryGetValue(name, out flag)) return false;
            using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name))
            {
                return MatchesServiceImage(key == null ? "" : Convert.ToString(key.GetValue("ImagePath")), root, flag, name == "nginx" || name == "MCPanelTomcat");
            }
        }

        internal static PanelServiceUpgradeScope Suspend(string root)
        {
            var scope = new PanelServiceUpgradeScope(root);
            try
            {
                foreach (var name in HostArguments.Keys)
                {
                    if (!Owns(root, name)) continue;
                    using (var controller = new ServiceController(name))
                    {
                        var state = controller.Status;
                        if (state == ServiceControllerStatus.Stopped) continue;
                        if (state == ServiceControllerStatus.StopPending)
                        {
                            controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMinutes(4));
                            continue;
                        }
                        if (state == ServiceControllerStatus.StartPending)
                            controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromMinutes(2));
                        scope._resume.Add(name);
                        controller.Stop();
                        controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMinutes(4));
                    }
                }
            }
            catch (Exception error)
            {
                throw new InvalidOperationException("无法暂停后台服务。" + scope.Resume(), error);
            }
            return scope;
        }

        internal string Resume()
        {
            var warnings = new List<string>();
            foreach (var name in _resume.ToArray())
            {
                try
                {
                    if (!Owns(_root, name)) throw new InvalidOperationException("后台服务注册已变化。");
                    using (var controller = new ServiceController(name))
                    {
                        if (controller.Status == ServiceControllerStatus.StopPending)
                            controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMinutes(4));
                        if (controller.Status == ServiceControllerStatus.Stopped)
                        {
                            if (name == "MCGoPanelHost") controller.Start(new[] { "maintenance" });
                            else controller.Start();
                        }
                        controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromMinutes(2));
                    }
                    _resume.Remove(name);
                }
                catch (Exception error) { warnings.Add(name + " 未能恢复：" + error.Message); }
            }
            return string.Join(Environment.NewLine, warnings);
        }
    }
}
