using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MCPanel;

internal sealed record CloudflareChallengeLease(string ZoneId, string RecordId);

/// <summary>
/// Only creates and removes the exact ACME TXT record. Never changes an
/// A/AAAA/CNAME record, changes proxy mode, or deletes unrelated TXT values.
/// </summary>
internal sealed class CloudflareDnsChallengeClient : IDisposable
{
    private static readonly Regex Identifier = new(@"\A[0-9a-fA-F]{32}\z", RegexOptions.CultureInvariant);
    private readonly HttpClient _http;
    private readonly string _token;
    private readonly bool _ownsClient;

    internal CloudflareDnsChallengeClient(string token, HttpClient? client = null)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 512 || token.Any(char.IsWhiteSpace))
            throw new InvalidOperationException("Cloudflare API Token 格式无效。");
        _token = token;
        _ownsClient = client is null;
        _http = client ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseDefaultCredentials = false })
        {
            Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 1024 * 1024
        };
    }

    internal async Task<string> FindZoneIdAsync(string zoneName, string domain, CancellationToken token)
    {
        zoneName = GlobalWebsiteRoutePlanner.NormalizeDomain(zoneName);
        domain = GlobalWebsiteRoutePlanner.NormalizeDomain(domain);
        if (domain != zoneName && !domain.EndsWith("." + zoneName, StringComparison.Ordinal))
            throw new InvalidOperationException("证书域名不属于指定的 Cloudflare DNS 区域。");
        var result = await SendAsync(HttpMethod.Get, "zones?name=" + Uri.EscapeDataString(zoneName) + "&status=active", null, token);
        var matching = result.EnumerateArray().Where(zone =>
            zone.TryGetProperty("name", out var name) && string.Equals(name.GetString(), zoneName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matching.Length != 1)
            throw new InvalidOperationException("没有找到唯一的 Cloudflare DNS 区域，请核对区域名称与 Token 的 Zone Read 权限。");
        return ValidateId(matching[0].GetProperty("id").GetString());
    }

    internal async Task<CloudflareChallengeLease> CreateAsync(string zoneId, string domain,
        string txt, CancellationToken token)
    {
        zoneId = ValidateId(zoneId);
        domain = GlobalWebsiteRoutePlanner.NormalizeDomain(domain);
        if (string.IsNullOrWhiteSpace(txt) || txt.Length > 128 ||
            txt.Any(c => !(char.IsLetterOrDigit(c) || c == '-' || c == '_')))
            throw new InvalidOperationException("ACME DNS-01 验证值格式无效。");
        var recordName = "_acme-challenge." + domain;
        var result = await SendAsync(HttpMethod.Post, $"zones/{zoneId}/dns_records",
            new { type = "TXT", name = recordName, content = txt, ttl = 60,
                comment = "MCGoPanel ACME DNS-01" }, token);
        return new CloudflareChallengeLease(zoneId, ValidateId(result.GetProperty("id").GetString()));
    }

    internal async Task DeleteAsync(CloudflareChallengeLease lease, CancellationToken token)
    {
        await SendAsync(HttpMethod.Delete,
            $"zones/{ValidateId(lease.ZoneId)}/dns_records/{ValidateId(lease.RecordId)}", null, token,
            missingIsSuccess: true);
    }

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, object? payload, CancellationToken token,
        bool missingIsSuccess = false)
    {
        using var request = new HttpRequestMessage(method, new Uri("https://api.cloudflare.com/client/v4/" + path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        if (payload is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, token);
        if (missingIsSuccess && response.StatusCode == System.Net.HttpStatusCode.NotFound) return default;
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Cloudflare DNS 请求失败（HTTP {(int)response.StatusCode}），请核对 Token 权限及区域。");
        // Never propagate Cloudflare's raw response or request headers.
        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = json.RootElement;
            if (!root.TryGetProperty("success", out var ok) || ok.ValueKind != JsonValueKind.True ||
                !root.TryGetProperty("result", out var result))
                throw new InvalidOperationException();
            return result.Clone();
        }
        catch (Exception) { throw new InvalidOperationException("Cloudflare DNS 返回无法确认的响应。"); }
    }

    private static string ValidateId(string? id)
    {
        if (id is null || !Identifier.IsMatch(id))
            throw new InvalidOperationException("Cloudflare 区域或记录 ID 无效。");
        return id;
    }

    public void Dispose() { if (_ownsClient) _http.Dispose(); }
}
