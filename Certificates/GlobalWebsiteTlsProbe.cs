using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace MCPanel;

/// <summary>
/// Verifies the actual TLS endpoint, not just the configured certificate or
/// the exit code of nginx/frpc. No certificate validation bypass is used.
/// </summary>
internal static class GlobalWebsiteTlsProbe
{
    internal const string HealthPath = "/.__mcpanel_https_probe";
    internal static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(60);

    internal static async Task VerifyAsync(string connectHost, int port, string domain,
        string expectedThumbprint, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        // Bounded total budget: deployments hold the shared Nginx/FRP
        // configuration locks while probing.
        var budget = System.Diagnostics.Stopwatch.StartNew();
        for (int attempt = 0; attempt < 5 && (attempt == 0 || budget.Elapsed < TotalBudget); attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var client = new TcpClient();
                await WithTimeout(client.ConnectAsync(connectHost, port), cancellationToken);
                using var tls = new SslStream(client.GetStream(), false);
                await WithTimeout(tls.AuthenticateAsClientAsync(domain, null, SslProtocols.Tls12, false), cancellationToken);
                if (tls.RemoteCertificate is null) throw new InvalidOperationException("HTTPS 入口没有提供证书。");
                using var actual = new X509Certificate2(tls.RemoteCertificate);
                if (!string.Equals(actual.Thumbprint, expectedThumbprint, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("HTTPS 入口仍在提供其他证书。");

                var authority = domain + (port == 443 ? "" : ":" + port);
                var request = Encoding.ASCII.GetBytes("GET " + HealthPath + " HTTP/1.1\r\nHost: " + authority +
                    "\r\nConnection: close\r\nUser-Agent: MCGoPanel-HTTPS-Check\r\n\r\n");
                await WithTimeout(tls.WriteAsync(request, 0, request.Length, cancellationToken), cancellationToken);
                using var reader = new StreamReader(tls, Encoding.ASCII, false, 1024, true);
                var lineTask = reader.ReadLineAsync();
                await WithTimeout(lineTask, cancellationToken);
                var status = await lineTask;
                if (status is null || !(status.StartsWith("HTTP/1.1 204 ", StringComparison.Ordinal) ||
                    status.StartsWith("HTTP/1.0 204 ", StringComparison.Ordinal)))
                    throw new InvalidOperationException("HTTPS 已连接，但统一网站入口探测失败。");
                return;
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                lastError = e;
                if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }
        throw new InvalidOperationException("HTTPS 入口未通过证书、域名和路由验证，请检查 DNS、监听端口与 FRPS HTTPS 入口。", lastError);
    }

    private static async Task WithTimeout(Task task, CancellationToken token)
    {
        var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(8), token));
        if (completed == task) { await task; return; }
        token.ThrowIfCancellationRequested();
        // The caller disposes the underlying connection; observe any late fault.
        _ = task.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        throw new TimeoutException("HTTPS 探测连接超时。");
    }
}
