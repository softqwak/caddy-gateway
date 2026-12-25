namespace CaddyGateway.Ui.Services;

public sealed class UiSettings
{
    public string Username => Get("UI_USERNAME", "admin");
    public string Password => Get("UI_PASSWORD", "");
    public string AdminUrl => Get("GATEWAY_ADMIN_URL", "http://gateway:2019");
    public string TlsHost => Get("GATEWAY_TLS_HOST", "gateway");
    public int TlsPort => int.TryParse(Get("GATEWAY_TLS_PORT", "443"), out var p) ? p : 443;
    public string CaddyfilePath => Get("CADDYFILE_PATH", "/config/Caddyfile");
    public string EnvFilePath => Get("ENV_FILE_PATH", "/config/.env");
    public string AccessLogPath => Get("ACCESS_LOG_PATH", "/logs/access.log");

    public string SiteHost => Get("SITE_HOST", "");
    public string AppHost => Get("APP_HOST", "");
    public string HubHost => Get("HUB_HOST", "");
    public string RedirectHost => Get("REDIRECT_HOST", "");
    public string UiHost => Get("UI_HOST", "");

    public string ApiUpstream => Get("API_UPSTREAM", "");
    public string FrontendUpstream => Get("FRONTEND_UPSTREAM", "");
    public string HubUpstream => Get("HUB_UPSTREAM", "");
    public string HubAskUrl => Get("HUB_ASK_URL", "");

    public IReadOnlyList<HostSetting> Hosts =>
        new HostSetting[]
        {
            new("Основной сайт", SiteHost),
            new("Приложение", AppHost),
            new("Хаб и поддомены", HubHost),
            new("Домен-редирект", RedirectHost),
            new("Панель шлюза", UiHost),
        }.Where(x => !string.IsNullOrWhiteSpace(x.Value)).ToList();

    public IReadOnlyList<string> HostList => Hosts.Select(x => x.Value).ToList();

    private static string Get(string name, string fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }
}

public sealed record HostSetting(string Label, string Value);
