using System.Text;
using System.Text.RegularExpressions;

namespace CaddyGateway.Ui.Services;

public sealed partial class EnvFileService
{
    private readonly UiSettings _settings;

    public EnvFileService(UiSettings settings)
    {
        _settings = settings;
    }

    public async Task<Dictionary<string, string>> ReadAsync(CancellationToken ct = default)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(_settings.EnvFilePath))
        {
            return result;
        }

        var lines = await File.ReadAllLinesAsync(_settings.EnvFilePath, ct);
        foreach (var line in lines)
        {
            var m = LineRegex().Match(line);
            if (m.Success)
            {
                result[m.Groups[1].Value] = Unquote(m.Groups[2].Value.Trim());
            }
        }

        return result;
    }

    public async Task WriteUpdatesAsync(IReadOnlyDictionary<string, string> updates, CancellationToken ct = default)
    {
        var path = _settings.EnvFilePath;
        var lines = File.Exists(path)
            ? (await File.ReadAllLinesAsync(path, ct)).ToList()
            : new List<string>();
        var pending = new Dictionary<string, string>(updates, StringComparer.Ordinal);

        for (var i = 0; i < lines.Count; i++)
        {
            var m = LineRegex().Match(lines[i]);
            if (!m.Success)
            {
                continue;
            }

            var key = m.Groups[1].Value;
            if (pending.Remove(key, out var value))
            {
                lines[i] = $"{key}={Quote(value)}";
            }
        }

        if (pending.Count > 0)
        {
            if (lines.Count > 0 && lines[^1].Length > 0)
            {
                lines.Add("");
            }
            lines.Add("# Добавлено из веб-интерфейса");
            foreach (var (key, value) in pending)
            {
                lines.Add($"{key}={Quote(value)}");
            }
        }

        var content = string.Join('\n', lines) + "\n";
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(false), ct);
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            return value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        }
        return value;
    }

    private static string Quote(string value)
    {
        value = value.Replace("\r", "").Replace("\n", "");
        if (value.Length == 0 || value.Any(char.IsWhiteSpace) || value.Contains('#') || value.Contains('"'))
        {
            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }
        return value;
    }

    [GeneratedRegex(@"^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=(.*)$")]
    private static partial Regex LineRegex();
}
