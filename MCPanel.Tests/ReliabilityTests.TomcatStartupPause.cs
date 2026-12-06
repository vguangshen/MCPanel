using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void TomcatStartupPausePersistsAndSkipsOnlyThePausedProduct()
    {
        var tomcatRoot = CreateTemporaryDirectory();
        try
        {
            var pausedPath = Path.Combine(tomcatRoot, "暂停--产品");
            var activePath = Path.Combine(tomcatRoot, "正常产品");
            var pausedService = CreateTomcatPauseFixture("PT1002", 9030, pausedPath);
            var activeService = CreateTomcatPauseFixture("YT00129", 9029, activePath);
            var originalPausedService = new XElement(pausedService);
            var originalActiveService = new XElement(activeService);
            var server = new XElement("Server", pausedService, activeService);
            var serverXml = Path.Combine(Directory.CreateDirectory(Path.Combine(tomcatRoot, "conf")).FullName, "server.xml");

            Assert.IsTrue(ProductDeploymentService.ChangeTomcatProductStartup(server, "PT1002", paused: true));
            Assert.IsFalse(ProductDeploymentService.ChangeTomcatProductStartup(server, "PT1002", paused: true));
            server.Save(serverXml);

            CollectionAssert.AreEqual(new[] { 9029 }, TomcatRuntimeProbe.ReadHttpPorts(tomcatRoot).ToArray());
            var pausedDeployment = ProductDeploymentService.ReadTomcatProductService(tomcatRoot, "PT1002");
            Assert.IsNotNull(pausedDeployment);
            Assert.IsTrue(pausedDeployment!.IsStartupPaused);
            Assert.AreEqual(9030, pausedDeployment.Port);
            Assert.AreEqual(pausedPath, pausedDeployment.PhysicalPath);

            var reloadedServer = XElement.Load(serverXml);
            Assert.IsTrue(XNode.DeepEquals(originalActiveService, reloadedServer.Elements("Service").Single()));
            var independent = ProductDeploymentService.FindTomcatProductServiceForInstance(reloadedServer, pausedDeployment);
            Assert.IsNotNull(independent);
            Assert.IsTrue(XNode.DeepEquals(originalPausedService, independent));
            Assert.AreEqual(1, reloadedServer.Elements("Service").Count(), "读取单应用配置不能恢复共享启动。");

            var independentConfig = new XElement(reloadedServer);
            var independentService = ProductDeploymentService.FindTomcatProductServiceForInstance(independentConfig, pausedDeployment)!;
            ProductDeploymentService.KeepOnlyTomcatProductService(independentConfig, independentService);
            Assert.IsTrue(XNode.DeepEquals(originalPausedService, independentConfig.Elements("Service").Single()));
            Assert.AreEqual(0, independentConfig.Nodes().OfType<XComment>().Count());

            Assert.IsTrue(ProductDeploymentService.ChangeTomcatProductStartup(reloadedServer, "PT1002", paused: false));
            Assert.IsFalse(ProductDeploymentService.ChangeTomcatProductStartup(reloadedServer, "PT1002", paused: false));
            reloadedServer.Save(serverXml);

            CollectionAssert.AreEquivalent(new[] { 9029, 9030 }, TomcatRuntimeProbe.ReadHttpPorts(tomcatRoot).ToArray());
            var resumedDeployment = ProductDeploymentService.ReadTomcatProductService(tomcatRoot, "PT1002");
            Assert.IsNotNull(resumedDeployment);
            Assert.IsFalse(resumedDeployment!.IsStartupPaused);
            var restoredServices = reloadedServer.Elements("Service").ToArray();
            Assert.IsTrue(XNode.DeepEquals(originalPausedService, restoredServices[0]));
            Assert.IsTrue(XNode.DeepEquals(originalActiveService, restoredServices[1]));
        }
        finally
        {
            DeleteTemporaryTree(tomcatRoot);
        }
    }

    [TestMethod]
    public void TomcatStartupPauseRefusesServiceWithAnotherProductContext()
    {
        var service = CreateTomcatPauseFixture("PT1002", 9030, @"C:\MCPanel\web\PT1002");
        service.Element("Engine")!.Element("Host")!.Add(
            new XElement("Context", new XAttribute("path", "/YT00129"),
                new XAttribute("docBase", @"C:\MCPanel\web\YT00129")));
        var server = new XElement("Server", service);
        var originalConfig = new XElement(server);

        Assert.ThrowsException<InvalidOperationException>(
            () => ProductDeploymentService.ChangeTomcatProductStartup(server, "PT1002", paused: true));
        Assert.IsTrue(XNode.DeepEquals(originalConfig, server));
    }

    [TestMethod]
    public void TomcatStartupResumeKeepsProductPausedIfAnotherServiceUsesItsPort()
    {
        var product = CreateTomcatPauseFixture("PT1002", 9030, @"C:\MCPanel\web\PT1002");
        var server = new XElement("Server", product);
        ProductDeploymentService.ChangeTomcatProductStartup(server, "PT1002", paused: true);
        server.Add(CreateTomcatPauseFixture("YT00129", 9030, @"C:\MCPanel\web\YT00129"));
        var before = new XElement(server);

        var error = Assert.ThrowsException<InvalidOperationException>(
            () => ProductDeploymentService.ChangeTomcatProductStartup(server, "PT1002", paused: false));
        StringAssert.Contains(error.Message, "9030");
        Assert.IsTrue(XNode.DeepEquals(before, server));
    }

    private static XElement CreateTomcatPauseFixture(string productId, int port, string physicalPath) =>
        new("Service",
            new XAttribute("name", $"Catalina{port}"),
            new XElement("Connector", new XAttribute("port", port), new XAttribute("maxThreads", "73")),
            new XElement("Engine",
                new XAttribute("name", $"Catalina{port}"),
                new XAttribute("defaultHost", "localhost"),
                new XElement("Host",
                    new XAttribute("name", "localhost"),
                    new XAttribute("appBase", $"webapps{port}"),
                    new XAttribute("autoDeploy", "false"),
                    new XElement("Context",
                        new XAttribute("path", $"/{productId}"),
                        new XAttribute("docBase", physicalPath),
                        new XAttribute("reloadable", "false")))));
}
