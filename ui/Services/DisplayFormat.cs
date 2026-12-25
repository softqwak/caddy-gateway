using System.Globalization;

namespace CaddyGateway.Ui.Services;

public static class DisplayFormat
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly TimeZoneInfo MoscowZone = ResolveMoscowZone();

    /// <summary>Переводит время UTC в московское для отображения в интерфейсе.</summary>
    public static DateTime ToMoscow(DateTime value)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
        return TimeZoneInfo.ConvertTimeFromUtc(utc, MoscowZone);
    }

    /// <summary>Форматирует время из UTC в московское; для null возвращает прочерк.</summary>
    public static string MoscowTime(DateTime? value, string format = "HH:mm:ss") =>
        value is { } time ? ToMoscow(time).ToString(format, Invariant) : "—";

    public static string Count(long value) => value.ToString("N0", Invariant).Replace(",", " ");

    public static string Count(double value) => Count((long)Math.Round(value));

    public static string CompactCount(double value)
    {
        if (!double.IsFinite(value))
        {
            return "0";
        }

        var abs = Math.Abs(value);
        if (abs >= 1_000_000_000)
        {
            return (value / 1_000_000_000).ToString("0.##", Invariant) + "B";
        }
        if (abs >= 1_000_000)
        {
            return (value / 1_000_000).ToString("0.##", Invariant) + "M";
        }
        if (abs >= 1_000)
        {
            return (value / 1_000).ToString("0.##", Invariant) + "k";
        }
        return abs >= 10
            ? value.ToString("0", Invariant)
            : value.ToString("0.##", Invariant);
    }

    public static string Bytes(double bytes)
    {
        if (!double.IsFinite(bytes) || bytes <= 0)
        {
            return "0 Б";
        }

        return bytes switch
        {
            >= 1024.0 * 1024 * 1024 * 1024 => (bytes / (1024.0 * 1024 * 1024 * 1024)).ToString("0.##", Invariant) + " ТБ",
            >= 1024.0 * 1024 * 1024 => (bytes / (1024.0 * 1024 * 1024)).ToString("0.##", Invariant) + " ГБ",
            >= 1024.0 * 1024 => (bytes / (1024.0 * 1024)).ToString("0.0", Invariant) + " МБ",
            >= 1024.0 => (bytes / 1024.0).ToString("0.0", Invariant) + " КБ",
            _ => bytes.ToString("0", Invariant) + " Б",
        };
    }

    public static string Duration(double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds <= 0)
        {
            return "0 мс";
        }

        return milliseconds switch
        {
            >= 60_000 => (milliseconds / 60_000).ToString("0.##", Invariant) + " мин",
            >= 1_000 => (milliseconds / 1_000).ToString("0.##", Invariant) + " с",
            >= 100 => milliseconds.ToString("0", Invariant) + " мс",
            _ => milliseconds.ToString("0.#", Invariant) + " мс",
        };
    }

    public static string Percent(double value) => value.ToString("0.0", Invariant) + "%";

    public static string Share(double value) => value.ToString("0.0", Invariant) + "%";

    private static TimeZoneInfo ResolveMoscowZone()
    {
        foreach (var id in new[] { "Europe/Moscow", "Russian Standard Time" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
            }
            catch (InvalidTimeZoneException)
            {
            }
        }

        return TimeZoneInfo.CreateCustomTimeZone("MSK", TimeSpan.FromHours(3), "Москва", "Москва");
    }
}
