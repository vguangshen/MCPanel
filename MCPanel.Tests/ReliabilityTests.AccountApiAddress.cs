using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Candidate = MCPanel.AccountApiAddress.Candidate;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    private static AccountApiAddress SelectAccountAddress(params Candidate[] candidates) =>
        AccountApiAddress.Resolve("0.0.0.0", () => candidates);

    [TestMethod]
    public void AccountApiPrefersAssignedPublicIpEvenOnCloudVirtualAdapters()
    {
        var local = new Candidate(IPAddress.Parse("10.10.1.8"), HasGateway: true);
        var external = new Candidate(IPAddress.Parse("8.8.4.4"), Adapter: "vEthernet (External)");
        var cloud = new Candidate(IPAddress.Parse("1.1.1.1"), HasGateway: true, Adapter: "VMware Virtual Ethernet");
        Assert.AreEqual(new AccountApiAddress("8.8.4.4", true), SelectAccountAddress(local, external));
        Assert.AreEqual(new AccountApiAddress("1.1.1.1", true), SelectAccountAddress(external, local, cloud));
        Assert.AreEqual(new AccountApiAddress("1.1.1.1", true), SelectAccountAddress(cloud, local, external));
    }

    [TestMethod]
    public void AccountApiUsesLocalhostForPrivateAndSharedInterfacesEvenWithGateways()
    {
        var isolated = new Candidate(IPAddress.Parse("192.168.1.40"));
        var vm = new Candidate(IPAddress.Parse("172.22.12.35"), HasGateway: true,
            Adapter: "Microsoft Hyper-V Virtual Ethernet Adapter");
        var lan = new Candidate(IPAddress.Parse("10.10.1.8"), HasGateway: true);
        var shared = new Candidate(IPAddress.Parse("100.64.0.3"), HasGateway: true);
        var expected = new AccountApiAddress("localhost", false);
        Assert.AreEqual(expected, SelectAccountAddress(vm));
        Assert.AreEqual(expected, SelectAccountAddress(shared));
        Assert.AreEqual(expected, SelectAccountAddress(isolated, vm, lan, shared));
    }

    [TestMethod]
    public void AccountApiUsesAdapterNamesOnlyToBreakPublicIpv4GatewayTies()
    {
        var vm = new Candidate(IPAddress.Parse("1.1.1.1"), HasGateway: true, Adapter: "Hyper-V Virtual Ethernet Adapter");
        var other = new Candidate(IPAddress.Parse("8.8.4.4"));
        Assert.AreEqual(new AccountApiAddress("1.1.1.1", true), SelectAccountAddress(vm, other));
        Assert.AreEqual(new AccountApiAddress("8.8.4.4", true), SelectAccountAddress(vm, other with { HasGateway = true }));
    }

    [TestMethod]
    public void AccountApiIgnoresInactiveOrInvalidInterfaceAddresses()
    {
        var ip = new Candidate(IPAddress.Parse("9.9.9.9"), HasGateway: true);
        var address = SelectAccountAddress(
            ip with { Status = OperationalStatus.Down },
            ip with { Type = NetworkInterfaceType.Loopback },
            ip with { Type = NetworkInterfaceType.Tunnel },
            ip with { State = DuplicateAddressDetectionState.Tentative },
            ip with { State = DuplicateAddressDetectionState.Duplicate },
            ip with { Transient = true },
            new Candidate(IPAddress.Parse("10.0.1.12")));
        Assert.AreEqual(new AccountApiAddress("localhost", false), address);
    }

    [DataTestMethod]
    [DataRow("0.0.0.0")]
    [DataRow("127.0.0.2")]
    [DataRow("169.254.1.2")]
    [DataRow("192.0.2.10")]
    [DataRow("198.19.1.2")]
    [DataRow("198.51.100.1")]
    [DataRow("203.0.113.5")]
    [DataRow("224.0.0.1")]
    [DataRow("255.255.255.255")]
    [DataRow("::")]
    [DataRow("::1")]
    [DataRow("fe80::1")]
    [DataRow("ff02::1")]
    [DataRow("2001:db8::1")]
    [DataRow("3fff:1::1")]
    [DataRow("::ffff:192.0.2.1")]
    public void AccountApiDoesNotAdvertiseReservedAddresses(string address)
    {
        Assert.AreEqual(new AccountApiAddress("localhost", false),
            SelectAccountAddress(new Candidate(IPAddress.Parse(address), HasGateway: true)));
    }

    [DataTestMethod]
    [DataRow("0.0.0.0", "10.22.5.8")]
    [DataRow("::", "172.22.18.17")]
    [DataRow("[::]", "192.168.2.4")]
    [DataRow("+", "100.64.0.3")]
    [DataRow("*", "10.0.0.42")]
    public void AccountApiCloudDesktopUsesLocalhostUnlessAPublicIpv4IsAssigned(string listener, string ipv4)
    {
        var v6 = new Candidate(IPAddress.Parse("2409:1234:5678::1"), HasGateway: true);
        var lan = new Candidate(IPAddress.Parse(ipv4), Adapter: "Hyper-V Virtual Ethernet Adapter");
        var expected = new AccountApiAddress("localhost", false);
        Assert.AreEqual(expected, AccountApiAddress.Resolve(listener, () => new[] { v6, lan }));
        Assert.AreEqual(expected, AccountApiAddress.Resolve(listener, () => new[] { lan, v6 }));
        var external = new Candidate(IPAddress.Parse("1.0.0.1"));
        Assert.AreEqual(new AccountApiAddress("1.0.0.1", true),
            AccountApiAddress.Resolve(listener, () => new[] { v6, lan, external }));
    }

    [TestMethod]
    public void AccountApiOnlyAcceptsPublicMappedIpv4()
    {
        var mapped = new Candidate(IPAddress.Parse("::ffff:10.1.2.3"));
        var v6 = new Candidate(IPAddress.Parse("2409:1234::1"), HasGateway: true);
        Assert.AreEqual(new AccountApiAddress("localhost", false), SelectAccountAddress(v6, mapped));
        var external = new Candidate(IPAddress.Parse("::ffff:1.1.1.1"));
        Assert.AreEqual(new AccountApiAddress("1.1.1.1", true), SelectAccountAddress(v6, mapped, external));
    }

    [DataTestMethod]
    [DataRow("2606:4700:4700::1111")]
    [DataRow("fd12:3456::1")]
    public void AccountApiUsesLocalhostOnIpv6OnlyNetworks(string ipv6)
    {
        var address = new Candidate(IPAddress.Parse(ipv6), HasGateway: true);
        Assert.AreEqual(new AccountApiAddress("localhost", false),
            AccountApiAddress.Resolve("[::]", () => new[] { address }));
    }

    [DataTestMethod]
    [DataRow("127.0.0.1", "127.0.0.1", false)]
    [DataRow("localhost", "localhost", false)]
    [DataRow("[::1]", "::1", false)]
    [DataRow("192.168.10.7", "192.168.10.7", false)]
    [DataRow("9.9.9.9", "9.9.9.9", true)]
    public void AccountApiSpecificListenerNeverAdvertisesAnotherAdapter(string bound, string displayed, bool isPublic)
    {
        Assert.AreEqual(new AccountApiAddress(displayed, isPublic),
            AccountApiAddress.Resolve(bound, () => throw new InvalidOperationException("Unexpected enumeration")));
    }

    [TestMethod]
    public void AccountApiFallsBackToLocalhostWhenNoAddressCanBeRead()
    {
        var expected = new AccountApiAddress("localhost", false);
        Assert.AreEqual(expected, SelectAccountAddress());
        Assert.AreEqual(expected, AccountApiAddress.Resolve("+", () => throw new NetworkInformationException()));
        Assert.AreEqual(expected, AccountApiAddress.Resolve("*", BrokenEnumeration));

        static IEnumerable<Candidate> BrokenEnumeration()
        {
            yield return new Candidate(IPAddress.Any);
            throw new UnauthorizedAccessException("Adapter unavailable");
        }
    }
}
