using System.Globalization;
using System.IO;
using System.Text;
using System.Xml.Linq;

namespace MCPanel;

public sealed partial class ProductDeploymentService
{
    // A comment keeps the full Service in the same atomic server.xml update.
    // Tomcat ignores it, including its Connector and Host, on every startup path.
    private const string PausedTomcatServicePrefix = "MCPanel paused Tomcat Service: ";

    public static Task<bool> SetTomcatProductStartupPausedAsync(
        string productId,
        bool paused,
        CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            var tomcatRoot = FindTomcatRoot()
                ?? throw new DirectoryNotFoundException("未找到 Tomcat 安装目录。");
            await TomcatConfigurationLock.WaitAsync(cancellationToken);
            EnterTomcatConfigurationMutex();
            try
            {
                var serverXml = Path.Combine(tomcatRoot, "conf", "server.xml");
                var document = XDocument.Load(serverXml, LoadOptions.PreserveWhitespace);
                var server = document.Root ?? throw new InvalidDataException("Tomcat server.xml 缺少 Server 根节点。");
                if (ChangeTomcatProductStartup(server, PathUtil.SafeProductName(productId), paused))
                {
                    SaveTomcatServerXml(serverXml, document, cancellationToken);
                }

                return paused;
            }
            finally
            {
                ExitTomcatConfigurationMutex();
                TomcatConfigurationLock.Release();
            }
        }, cancellationToken);

    internal static bool ChangeTomcatProductStartup(XElement server, string productId, bool paused)
    {
        var matches = FindTomcatProductServices(server, productId).ToArray();
        if (matches.Length != 1)
        {
            throw new InvalidOperationException($"无法唯一确定 {productId} 的 Tomcat 服务，请先检查该产品的绑定。");
        }

        var target = matches[0];
        var engines = target.Service.Elements("Engine").ToArray();
        var hosts = engines.SelectMany(engine => engine.Elements("Host")).ToArray();
        if (engines.Length != 1 || hosts.Length != 1 ||
            target.Service.Descendants("Context").Count() != 1 ||
            !IsSafeTomcatAppBase(hosts[0].Attribute("appBase")?.Value ?? string.Empty))
        {
            throw new InvalidOperationException($"{productId} 使用的 Tomcat 服务不是独立的产品服务，无法单独暂停或恢复。");
        }

        if (target.IsPaused == paused)
        {
            return false;
        }

        if (!paused)
        {
            var otherPorts = ReadTomcatServiceEntries(server)
                .Where(entry => !ReferenceEquals(entry.Node, target.Node))
                .SelectMany(entry => ReadTomcatConnectorPorts(entry.Service))
                .ToHashSet();
            var conflict = ReadTomcatConnectorPorts(target.Service).FirstOrDefault(otherPorts.Contains);
            if (conflict > 0)
            {
                throw new InvalidOperationException($"端口 {conflict} 已分配给其他 Tomcat 服务，请修改端口后重试。");
            }
        }

        target.Node.ReplaceWith(paused ? (XNode)CreatePausedTomcatService(target.Service) : target.Service);
        return true;
    }

    internal static XElement? FindTomcatProductServiceForInstance(XElement server, TomcatProductDeploymentInfo info)
    {
        var physicalPath = Path.GetFullPath(info.PhysicalPath);
        return ReadTomcatServiceEntries(server)
            .Select(entry => entry.Service)
            .FirstOrDefault(service =>
                ReadTomcatConnectorPorts(service).Contains(info.Port) &&
                service.Descendants("Context")
                    .Select(context => context.Attribute("docBase")?.Value)
                    .Any(path => !string.IsNullOrWhiteSpace(path) &&
                                 string.Equals(Path.GetFullPath(path!), physicalPath, StringComparison.OrdinalIgnoreCase)));
    }

    internal static void KeepOnlyTomcatProductService(XElement server, XElement target)
    {
        foreach (var entry in ReadTomcatServiceEntries(server).ToArray())
        {
            if (!ReferenceEquals(entry.Service, target))
            {
                entry.Node.Remove();
            }
        }

        if (target.Parent is null)
        {
            server.Add(target);
        }
    }

    private static IEnumerable<TomcatServiceEntry> FindTomcatProductServices(XElement server, string productId) =>
        ReadTomcatServiceEntries(server)
            .Where(entry => entry.Service.Descendants("Context").Any(context => ContextMatchesProduct(context, productId)));

    private static IEnumerable<TomcatServiceEntry> ReadTomcatServiceEntries(XElement server)
    {
        foreach (var node in server.Nodes())
        {
            if (node is XElement element && element.Name == "Service")
            {
                yield return new TomcatServiceEntry(element, node);
            }
            else if (node is XComment comment && comment.Value.StartsWith(PausedTomcatServicePrefix, StringComparison.Ordinal))
            {
                var bytes = Convert.FromBase64String(comment.Value.Substring(PausedTomcatServicePrefix.Length));
                var service = XElement.Parse(Encoding.UTF8.GetString(bytes), LoadOptions.PreserveWhitespace);
                if (service.Name != "Service")
                {
                    throw new InvalidDataException("Tomcat server.xml 中的暂停记录缺少 Service 节点。");
                }

                yield return new TomcatServiceEntry(service, node);
            }
        }
    }

    private static IEnumerable<int> ReadTomcatConnectorPorts(XElement service) =>
        service.Descendants("Connector")
            .Select(connector => int.TryParse(connector.Attribute("port")?.Value,
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) ? port : 0)
            .Where(IsValidObservedRuntimePort);

    private static void AddTomcatProductService(XElement server, TomcatProductDeploymentInfo deployment)
    {
        var service = CreateTomcatProductService(server, deployment);
        server.Add(deployment.IsStartupPaused ? (XNode)CreatePausedTomcatService(service) : service);
    }

    private static XComment CreatePausedTomcatService(XElement service) =>
        new(PausedTomcatServicePrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(service.ToString(SaveOptions.DisableFormatting))));

    private sealed record TomcatServiceEntry(XElement Service, XNode Node)
    {
        public bool IsPaused => Node is XComment;
    }
}
