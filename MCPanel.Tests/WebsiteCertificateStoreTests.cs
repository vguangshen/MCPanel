using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

namespace MCPanel.Tests;

[TestClass]
public sealed class WebsiteCertificateStoreTests
{
    [TestMethod]
    public void WildcardCoversExactlyOneLabelAndNeverTheApex()
    {
        Assert.IsTrue(WebsiteCertificateStore.MatchesDomain("*.example.com", "ITMC.example.com"));
        Assert.IsFalse(WebsiteCertificateStore.MatchesDomain("*.example.com", "example.com"));
        Assert.IsFalse(WebsiteCertificateStore.MatchesDomain("*.example.com", "a.b.example.com"));
        Assert.IsFalse(WebsiteCertificateStore.MatchesDomain("*.example.com", "badexample.com"));
        Assert.IsFalse(WebsiteCertificateStore.MatchesDomain("a.*.example.com", "a.b.example.com"));
        Assert.IsTrue(WebsiteCertificateStore.MatchesDomain("itmc.example.com", "ITMC.example.com."));
    }

    [TestMethod]
    public void InspectsMatchingPemAndRejectsMismatchWrongHostAndExpiry()
    {
        var folder = Path.Combine(Path.GetTempPath(), "MCPanelCertTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var keys = GenerateKeys();
            var leaf = GenerateCertificate(keys);
            var cert = Path.Combine(folder, "fullchain.pem");
            var key = Path.Combine(folder, "privkey.pem");
            var other = Path.Combine(folder, "wrong.pem");
            WritePem(cert, leaf);
            WritePem(key, keys.Private);
            WritePem(other, GenerateKeys().Private);
            var info = WebsiteCertificateStore.Inspect(cert, key, "itmc.example.com");
            Assert.IsTrue(info.Covers("itmc.example.com"));
            Assert.IsFalse(info.Covers("other.example.com"));
            Assert.ThrowsException<InvalidOperationException>(() =>
                WebsiteCertificateStore.Inspect(cert, key, "other.example.com"));
            Assert.ThrowsException<InvalidOperationException>(() =>
                WebsiteCertificateStore.Inspect(cert, other, "itmc.example.com"));
            Assert.ThrowsException<InvalidOperationException>(() =>
                WebsiteCertificateStore.Inspect(cert, key, "itmc.example.com", now: DateTime.UtcNow.AddDays(90)));
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestMethod]
    public void RequiresEveryIntermediateInsideThePemChain()
    {
        var rootKeys = GenerateKeys();
        var intermediateKeys = GenerateKeys();
        var leafKeys = GenerateKeys();
        var root = Issue("CN=MCPanel Test Root", rootKeys.Public, "CN=MCPanel Test Root", rootKeys.Private, ca: true);
        var intermediate = Issue("CN=MCPanel Test Intermediate", intermediateKeys.Public, "CN=MCPanel Test Root", rootKeys.Private, ca: true);
        var leaf = Issue("CN=itmc.example.com", leafKeys.Public, "CN=MCPanel Test Intermediate", intermediateKeys.Private, ca: false);
        using var rootCert = new System.Security.Cryptography.X509Certificates.X509Certificate2(root.GetEncoded());
        using var intermediateCert = new System.Security.Cryptography.X509Certificates.X509Certificate2(intermediate.GetEncoded());
        using var leafCert = new System.Security.Cryptography.X509Certificates.X509Certificate2(leaf.GetEncoded());
        using var chain = new System.Security.Cryptography.X509Certificates.X509Chain();
        chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
        chain.ChainPolicy.ExtraStore.Add(intermediateCert);
        chain.ChainPolicy.ExtraStore.Add(rootCert);
        chain.Build(leafCert); // Untrusted test root: elements are still resolved.
        Assert.AreEqual(3, chain.ChainElements.Count);

        // Leaf-only PEM: Windows could complete the chain, other clients cannot.
        Assert.ThrowsException<InvalidOperationException>(() =>
            WebsiteCertificateStore.EnsureChainIncluded(chain, Array.Empty<string>()));
        WebsiteCertificateStore.EnsureChainIncluded(chain, new[] { intermediateCert.Thumbprint.ToLowerInvariant() });
    }

    private static X509Certificate Issue(string subject, AsymmetricKeyParameter publicKey, string issuer,
        AsymmetricKeyParameter issuerKey, bool ca)
    {
        var generator = new X509V3CertificateGenerator();
        generator.SetSerialNumber(BigInteger.ValueOf(DateTime.UtcNow.Ticks));
        generator.SetIssuerDN(new X509Name(issuer));
        generator.SetSubjectDN(new X509Name(subject));
        generator.SetNotBefore(DateTime.UtcNow.AddDays(-1));
        generator.SetNotAfter(DateTime.UtcNow.AddDays(30));
        generator.SetPublicKey(publicKey);
        generator.AddExtension(X509Extensions.BasicConstraints, true, ca ? new BasicConstraints(0) : new BasicConstraints(false));
        if (ca) generator.AddExtension(X509Extensions.KeyUsage, true, new KeyUsage(KeyUsage.KeyCertSign | KeyUsage.CrlSign));
        return generator.Generate(new Asn1SignatureFactory("SHA256WITHRSA", issuerKey));
    }

    private static AsymmetricCipherKeyPair GenerateKeys()
    {
        var generator = new RsaKeyPairGenerator();
        generator.Init(new KeyGenerationParameters(new SecureRandom(), 2048));
        return generator.GenerateKeyPair();
    }

    private static X509Certificate GenerateCertificate(AsymmetricCipherKeyPair keys)
    {
        var generator = new X509V3CertificateGenerator();
        var subject = new X509Name("CN=itmc.example.com");
        generator.SetSerialNumber(BigInteger.One);
        generator.SetIssuerDN(subject);
        generator.SetSubjectDN(subject);
        generator.SetNotBefore(DateTime.UtcNow.AddDays(-1));
        generator.SetNotAfter(DateTime.UtcNow.AddDays(30));
        generator.SetPublicKey(keys.Public);
        generator.AddExtension(X509Extensions.BasicConstraints, true, new BasicConstraints(false));
        generator.AddExtension(X509Extensions.SubjectAlternativeName, false,
            new GeneralNames(new GeneralName(GeneralName.DnsName, "itmc.example.com")));
        return generator.Generate(new Asn1SignatureFactory("SHA256WITHRSA", keys.Private));
    }

    private static void WritePem(string file, object value)
    {
        using var writer = File.CreateText(file);
        new PemWriter(writer).WriteObject(value);
    }
}
