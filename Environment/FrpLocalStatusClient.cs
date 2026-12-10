using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Tomlyn.Model;

namespace MCPanel;

internal sealed record FrpProxyRuntimeStatus(string Name, string Type, string Status,
    string Error, string LocalAddress, string RemoteAddress, string Plugin, string Source)
{
    internal bool Running => Status == "running";
    internal bool Healthy => Running && Error.Length == 0;

    internal bool Preserves(FrpProxyRuntimeStatus previous) =>
        Running && (!previous.Healthy || Healthy) &&
        Type == previous.Type && LocalAddress == previous.LocalAddress &&
        RemoteAddress == previous.RemoteAddress && Plugin == previous.Plugin && Source == previous.Source;
}

/// <summary>
/// Use FRPC's structured status endpoint, not localized/column-formatted
/// CLI output. Only connect directly to the authenticated loopback listener.
/// </summary>
internal sealed class FrpLocalStatusClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _address;
    private readonly AuthenticationHeaderValue _authorization;

    internal FrpLocalStatusClient(TomlTable model, HttpMessageHandler? testHandler = null)
    {
        if (!FrpGlobalHttpsConfigPlanner.HasLocalAdminListener(model))
            throw new InvalidOperationException("需要带认证的 FRPC 本地管理接口。");
        var web = (TomlTable)model["webServer"];
        if (web.TryGetValue("tls", out var tls) && tls is TomlTable settings && settings.Count > 0)
            throw new InvalidOperationException("当前自动配置仅支持 FRPC HTTP 回环管理接口；已配置管理端 HTTPS 时不会自动降级。");
        _address = new Uri("http://127.0.0.1:" +
            ((long)web["port"]).ToString(System.Globalization.CultureInfo.InvariantCulture) + "/api/status");
        _authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(
            Encoding.UTF8.GetBytes((string)web["user"] + ":" + (string)web["password"])));
        _http = new HttpClient(testHandler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false, UseDefaultCredentials = false
        })
        { Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = 2 * 1024 * 1024 };
    }

    internal async Task<IReadOnlyDictionary<string, FrpProxyRuntimeStatus>> QueryAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _address);
        request.Headers.Authorization = _authorization;
        try
        {
            using var response = await _http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException();
            return Parse(await response.Content.ReadAsStringAsync());
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            // Never include response bodies, credentials, or server errors.
            throw new InvalidOperationException("无法确认 FRPC 本地代理状态，请检查管理端口、认证与客户端版本。");
        }
    }

    internal static IReadOnlyDictionary<string, FrpProxyRuntimeStatus> Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidOperationException();
            var result = new Dictionary<string, FrpProxyRuntimeStatus>(StringComparer.Ordinal);
            foreach (var group in root.EnumerateObject())
            {
                if (group.Value.ValueKind == JsonValueKind.Null) continue;
                foreach (var item in group.Value.EnumerateArray())
                {
                    string Required(string key) => item.GetProperty(key).GetString() ??
                        throw new InvalidOperationException();
                    string Optional(string key) => item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
                        ? v.GetString()! : "";
                    var status = new FrpProxyRuntimeStatus(Required("name"), Required("type"), Required("status"),
                        Required("err"), Optional("local_addr"), Optional("remote_addr"), Optional("plugin"), Optional("source"));
                    if (status.Name.Length == 0 || status.Status.Length == 0 || result.ContainsKey(status.Name))
                        throw new InvalidOperationException();
                    result.Add(status.Name, status);
                }
            }
            return result;
        }
        catch (Exception) { throw new InvalidOperationException("FRPC 状态响应格式无效或代理名称重复。"); }
    }

    internal static bool Matches(IReadOnlyDictionary<string, FrpProxyRuntimeStatus> actual,
        IEnumerable<FrpProxyRuntimeStatus> preserve, string? target = null)
    {
        if (target is not null && (!actual.TryGetValue(target, out var selected) || !selected.Healthy ||
            selected.Type != "https" || selected.Source == "store")) return false;
        return preserve.All(prior => actual.TryGetValue(prior.Name, out var after) && after.Preserves(prior));
    }

    public void Dispose() => _http.Dispose();
}
