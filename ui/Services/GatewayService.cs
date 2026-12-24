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
