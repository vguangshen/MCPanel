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
