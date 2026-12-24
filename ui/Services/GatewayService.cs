using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace CaddyGateway.Ui.Services;

public sealed class GatewayService
{
    private readonly HttpClient _admin;
    private readonly UiSettings _settings;

    public GatewayService(UiSettings settings)
    {
        _settings = settings;
        _admin = new HttpClient
        {
            BaseAddress = new Uri(settings.AdminUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public async Task<(bool Ok, string ConfigJson, string Error)> GetConfigAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _admin.GetAsync("config/", ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                return (false, "", $"HTTP {(int)response.StatusCode}: {Truncate(body, 500)}");
            }

            try
            {
                using var doc = JsonDocument.Parse(body);
                return (true, JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true }), "");
            }
            catch (JsonException)
            {
                return (true, body, "");
            }
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }

    public async Task<(bool Ok, string Message)> ApplyCaddyfileAsync(string caddyfile, CancellationToken ct = default)
    {
        try
        {
            using var content = new StringContent(caddyfile, Encoding.UTF8, "text/caddyfile");
            using var response = await _admin.PostAsync("load", content, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
            {
                return (true, "Конфигурация загружена");
            }

            return (false, $"HTTP {(int)response.StatusCode}: {Truncate(body, 4000)}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Ok, List<UpstreamStatus> Upstreams, string Error)> GetUpstreamsAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _admin.GetAsync("reverse_proxy/upstreams", ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                return (false, [], $"HTTP {(int)response.StatusCode}: {Truncate(body, 500)}");
            }

            var list = JsonSerializer.Deserialize<List<UpstreamStatus>>(
                body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
            return (true, list, "");
        }
        catch (Exception ex)
        {
            return (false, [], ex.Message);
        }
    }

    public async Task<(bool Ok, PrometheusMetrics Metrics, string Error)> GetMetricsAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _admin.GetAsync("metrics", ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                return (false, new PrometheusMetrics(), $"HTTP {(int)response.StatusCode}: {Truncate(body, 500)}");
            }

            return (true, PrometheusMetrics.Parse(body), "");
        }
        catch (Exception ex)
        {
            return (false, new PrometheusMetrics(), ex.Message);
        }
    }

    public async Task<string> ReadCaddyfileAsync(CancellationToken ct = default)
    {
        return await File.ReadAllTextAsync(_settings.CaddyfilePath, ct);
    }

    public async Task WriteCaddyfileAsync(string content, CancellationToken ct = default)
    {
        await File.WriteAllTextAsync(_settings.CaddyfilePath, content, new UTF8Encoding(false), ct);
    }

    public async Task<List<CertificateInfo>> CheckCertificatesAsync(CancellationToken ct = default)
    {
        var result = new List<CertificateInfo>();
        foreach (var host in _settings.HostList)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(6));
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(_settings.TlsHost, _settings.TlsPort, cts.Token);
                await using var ssl = new SslStream(tcp.GetStream(), false);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    RemoteCertificateValidationCallback = (_, _, _, _) => true
                }, cts.Token);
                var raw = ssl.RemoteCertificate?.GetRawCertData()
                    ?? throw new InvalidOperationException("Сертификат не получен");
                using var cert = X509CertificateLoader.LoadCertificate(raw);
                var notAfter = cert.NotAfter.ToUniversalTime();
                var days = (int)Math.Floor((notAfter - DateTime.UtcNow).TotalDays);
                result.Add(new CertificateInfo(host, cert.Subject, cert.Issuer, notAfter, days, true, null));
            }
            catch (Exception ex)
            {
                result.Add(new CertificateInfo(host, "", "", null, null, false, ex.Message));
            }
        }

        return result;
    }

    private static string Truncate(string value, int max)
    {
        return value.Length <= max ? value : value[..max] + "…";
    }
}

public sealed record CertificateInfo(
    string Host,
    string Subject,
    string Issuer,
    DateTime? NotAfter,
    int? DaysLeft,
    bool Ok,
    string? Error);

public sealed class UpstreamStatus
{
    public string Address { get; set; } = "";
    public int NumRequests { get; set; }
    public int Fails { get; set; }
}

public sealed class PrometheusMetrics
{
    public bool? ConfigReloadSuccessful { get; private set; }
    public DateTime? ConfigReloadTimeUtc { get; private set; }
    public Dictionary<string, bool> UpstreamHealthy { get; } = new(StringComparer.OrdinalIgnoreCase);
    public long AdminRequestsTotal { get; private set; }
    public double? GoMemAllocBytes { get; private set; }
    public double? GoGoroutines { get; private set; }

    public static PrometheusMetrics Parse(string text)
    {
        var result = new PrometheusMetrics();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var brace = line.IndexOf('{');
            var space = line.LastIndexOf(' ');
            if (space <= 0)
            {
                continue;
            }

            var valueText = line[(space + 1)..].Trim();
            if (!double.TryParse(valueText, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var value))
            {
                continue;
            }

            var metricName = brace > 0 && brace < space ? line[..brace] : line[..space];
            var labels = brace > 0 && brace < space ? line[(brace + 1)..line.IndexOf('}', brace)] : "";
            switch (metricName)
            {
                case "caddy_config_last_reload_successful":
                    result.ConfigReloadSuccessful = value >= 0.5;
                    break;
                case "caddy_config_last_reload_success_timestamp_seconds":
                    result.ConfigReloadTimeUtc = DateTimeOffset.FromUnixTimeSeconds((long)value).UtcDateTime;
                    break;
                case "caddy_reverse_proxy_upstreams_healthy":
                {
                    var upstream = ExtractLabel(labels, "upstream");
                    if (upstream.Length > 0)
                    {
                        result.UpstreamHealthy[upstream] = value >= 0.5;
                    }
                    break;
                }
                case "caddy_admin_http_requests_total":
                    result.AdminRequestsTotal += (long)value;
                    break;
                case "go_memstats_alloc_bytes":
                    result.GoMemAllocBytes = value;
                    break;
                case "go_goroutines":
                    result.GoGoroutines = value;
                    break;
            }
        }

        return result;
    }

    private static string ExtractLabel(string labels, string name)
    {
        var key = name + "=\"";
        var start = labels.IndexOf(key, StringComparison.Ordinal);
        if (start < 0)
        {
            return "";
        }

        start += key.Length;
        var end = labels.IndexOf('"', start);
        return end < 0 ? "" : labels[start..end];
    }
}
