using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MarchCenter.AccountApi;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MCPanel.Tests;

public sealed partial class ReliabilityTests
{
    [TestMethod]
    public void AccountApiDatabaseConnectWaitStaysBelowThePlatformTimeout()
    {
        // The platform gives up after 10 s; SqlClient's default 15 s connect
        // wait turned an unreachable database into a bare platform timeout.
        var sql = new System.Data.SqlClient.SqlConnectionStringBuilder(
            AccountRepository.WithBoundedConnectTimeout("SqlServer", "Server=10.0.0.1;Database=Exam;User Id=sa;Password=x"));
        Assert.AreEqual(AccountRepository.MaxConnectTimeoutSeconds, sql.ConnectTimeout);
        Assert.AreEqual("Exam", sql.InitialCatalog);
        Assert.IsTrue(AccountRepository.MaxConnectTimeoutSeconds < 10);

        var shorter = new System.Data.SqlClient.SqlConnectionStringBuilder(
            AccountRepository.WithBoundedConnectTimeout("SqlServer", "Server=10.0.0.1;Connect Timeout=3"));
        Assert.AreEqual(3, shorter.ConnectTimeout, "A shorter configured wait is kept.");

        var mysql = new MySqlConnector.MySqlConnectionStringBuilder(
            AccountRepository.WithBoundedConnectTimeout("MySql", "Server=10.0.0.1;Database=exam;User ID=root;Password=x;Connection Timeout=60"));
        Assert.AreEqual((uint)AccountRepository.MaxConnectTimeoutSeconds, mysql.ConnectionTimeout);
    }

    [TestMethod]
    public async Task AccountApiReportsDatabaseFailuresInsteadOfAGenericInternalError()
    {
        // Manual credential extraction used to turn every database failure into
        // "账号管理服务内部错误", which MCGO further masks as "服务器内部错误".
        var port = ReserveFreeTcpPort();
        var deadPort = ReserveFreeTcpPort();
        var options = CreateAccountApiTestOptions(port);
        options.Systems["sqlserver"] = new SystemProfile
        {
            Enabled = true,
            DisplayName = "SQL Server",
            AdapterType = "sqlserver",
            Provider = "SqlServer",
            ConnectionString = $"Server=127.0.0.1,{deadPort};Database=Exam;User Id=sa;Password=TopSecret123;Connect Timeout=2",
            CommandTimeoutSeconds = 2
        };
        using var host = new AccountApiHost(options);
        host.Start();

        var body = JsonSerializer.Serialize(new
        {
            system = "net",
            username = "teacher01",
            databaseName = "Exam",
            accountTable = "Users",
            usernameColumn = "LoginName",
            passwordColumn = "Password",
            passwordAlgorithm = "md5-lower"
        });
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        using var request = CreateSignedPost(port, options.Authentication.SigningSecret, "/api/v1/accounts/issue-credential", body);
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode, text);
        using var document = JsonDocument.Parse(text);
        Assert.AreEqual("database_error", document.RootElement.GetProperty("code").GetString());
        var message = document.RootElement.GetProperty("error").GetString() ?? string.Empty;
        StringAssert.StartsWith(message, "数据库操作失败");
        Assert.IsFalse(text.Contains("TopSecret123", StringComparison.Ordinal), "错误信息不能泄露数据库密码。");
        Assert.IsFalse(string.IsNullOrEmpty(document.RootElement.GetProperty("requestId").GetString()));
    }

    [TestMethod]
    public void AccountApiFailureDescriptionRemovesConnectionSecrets()
    {
        var text = AccountApiHost.DescribeFailure(
            "数据库操作失败",
            "update_password",
            new InvalidOperationException("Login failed; Server=db;User Id=sa;Password=abc123;\r\nretry"));
        StringAssert.StartsWith(text, "数据库操作失败（阶段 update_password）：");
        Assert.IsFalse(text.Contains("abc123", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("\n", StringComparison.Ordinal));
        Assert.IsTrue(text.Contains("Password=***", StringComparison.Ordinal));

        var longText = AccountApiHost.DescribeFailure("x", "request", new Exception(new string('a', 500)));
        Assert.IsTrue(longText.Length < 220);
        Assert.IsFalse(longText.Contains("阶段", StringComparison.Ordinal));
    }

    private static HttpRequestMessage CreateSignedPost(int port, string secret, string path, string body)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var nonce = Guid.NewGuid().ToString("N");
        var payload = timestamp + "\n" + nonce + "\nPOST\n" + path + "\n" + body;
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var signature = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}{path}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("X-MarchCenter-Timestamp", timestamp);
        request.Headers.TryAddWithoutValidation("X-MarchCenter-Nonce", nonce);
        request.Headers.TryAddWithoutValidation("X-MarchCenter-Signature", signature);
        return request;
    }
}
