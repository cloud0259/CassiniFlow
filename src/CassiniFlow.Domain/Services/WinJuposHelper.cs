using System.Globalization;
using System.Text.RegularExpressions;
using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.WinJupos;

/// <summary>
/// Utilitaire pur du domaine pour l'extraction d'horodatage depuis les noms de fichiers astronomiques
/// (FireCapture, SharpCap, IC Capture, WinJUPOS) et la génération de noms normalisés WinJUPOS (<c>YYYY-MM-DD-HHMM_S</c>).
/// </summary>
public static partial class WinJuposHelper
{
    [GeneratedRegex(@"(\d{4})[-_]?(\d{2})[-_]?(\d{2})[-_T\s]?(\d{2})[-_:]?(\d{2})(?:[-_:]?(\d{2})|[._](\d))")]
    private static partial Regex StandardIsoOrFireCaptureRegex();

    [GeneratedRegex(@"(\d{2})[-_]?(\d{2})[-_]?(\d{2,4})[-_\s]+(\d{2})[-_:]?(\d{2})[-_:]?(\d{2})")]
    private static partial Regex DmyRegex();

    /// <summary>
    /// Tente d'extraire la date/heure UTC à partir d'un chemin ou nom de fichier d'acquisition astronomique.
    /// </summary>
    public static bool TryExtractDateTime(string filePath, bool convertLocalToUtc, out DateTime extractedUtc)
    {
        string name = Path.GetFileNameWithoutExtension(filePath);
        extractedUtc = DateTime.UtcNow;

        var m = StandardIsoOrFireCaptureRegex().Match(name);
        if (m.Success)
        {
            int year = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            int month = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            int day = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            int hour = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
            int minute = int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture);
            int second = m.Groups[6].Success
                ? int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture)
                : int.Parse(m.Groups[7].Value, CultureInfo.InvariantCulture) * 6; // dixièmes de minute

            if (IsValidDate(year, month, day, hour, minute, second, out var dt))
            {
                extractedUtc = convertLocalToUtc
                    ? DateTime.SpecifyKind(dt, DateTimeKind.Local).ToUniversalTime()
                    : DateTime.SpecifyKind(dt, DateTimeKind.Utc);
                return true;
            }
        }

        var m2 = DmyRegex().Match(name);
        if (m2.Success)
        {
            int day = int.Parse(m2.Groups[1].Value, CultureInfo.InvariantCulture);
            int month = int.Parse(m2.Groups[2].Value, CultureInfo.InvariantCulture);
            int year = int.Parse(m2.Groups[3].Value, CultureInfo.InvariantCulture);
            if (year < 100) year += 2000;
            int hour = int.Parse(m2.Groups[4].Value, CultureInfo.InvariantCulture);
            int minute = int.Parse(m2.Groups[5].Value, CultureInfo.InvariantCulture);
            int second = int.Parse(m2.Groups[6].Value, CultureInfo.InvariantCulture);

            if (IsValidDate(year, month, day, hour, minute, second, out var dt))
            {
                extractedUtc = convertLocalToUtc
                    ? DateTime.SpecifyKind(dt, DateTimeKind.Local).ToUniversalTime()
                    : DateTime.SpecifyKind(dt, DateTimeKind.Utc);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Formate un instant UTC selon le préfixe standard WinJUPOS : <c>YYYY-MM-DD-HHMM_S</c>,
    /// où <c>S</c> représente les dixièmes de minute (<c>0..9</c>).
    /// </summary>
    public static string FormatWinJuposPrefix(DateTime utcTime)
    {
        var u = utcTime.ToUniversalTime();
        int tenthsOfMinute = (int)Math.Round((u.Second + u.Millisecond / 1000.0) / 6.0);
        if (tenthsOfMinute >= 10)
        {
            u = u.AddMinutes(1);
            tenthsOfMinute = 0;
        }
        return $"{u:yyyy-MM-dd-HHmm}_{tenthsOfMinute}";
    }

    /// <summary>
    /// Formate un nom de fichier SER complet compatible WinJUPOS (ex. <c>2026-11-29-1430_5-Jupiter.ser</c>).
    /// </summary>
    public static string FormatWinJuposSerFileName(DateTime utcTime, string? targetName, string? suffix = null)
    {
        string prefix = FormatWinJuposPrefix(utcTime);
        string cleanTarget = SanitizeToken(targetName);
        string cleanSuffix = SanitizeToken(suffix);

        return (cleanTarget.Length, cleanSuffix.Length) switch
        {
            (> 0, > 0) => $"{prefix}-{cleanTarget}-{cleanSuffix}.ser",
            (> 0, 0) => $"{prefix}-{cleanTarget}.ser",
            (0, > 0) => $"{prefix}-{cleanSuffix}.ser",
            _ => $"{prefix}.ser"
        };
    }

    /// <summary>
    /// Calcule l'horodatage de référence WinJUPOS d'une séquence de trames selon le mode choisi.
    /// </summary>
    public static DateTime ComputeReferenceTime(
        DateTime startUtc,
        IReadOnlyList<AstroFrame> outputFrames,
        int totalInputFrames,
        decimal fallbackFps,
        WinJuposTimeReference mode)
    {
        if (outputFrames.Count == 0) return startUtc;

        if (mode == WinJuposTimeReference.FirstOutputFrameTime)
        {
            return outputFrames[0].TimestampUtc ?? startUtc.AddSeconds(outputFrames[0].FrameIndex / (double)Math.Max(1m, fallbackFps));
        }

        if (mode == WinJuposTimeReference.EarliestFrameTime)
        {
            var minFrame = outputFrames.MinBy(f => f.FrameIndex)!;
            return minFrame.TimestampUtc ?? startUtc.AddSeconds(minFrame.FrameIndex / (double)Math.Max(1m, fallbackFps));
        }

        // Par défaut : MidPointTime
        if (outputFrames[0].TimestampUtc.HasValue && outputFrames[^1].TimestampUtc.HasValue)
        {
            long minTicks = outputFrames.Min(f => f.TimestampUtc ?? startUtc).Ticks;
            long maxTicks = outputFrames.Max(f => f.TimestampUtc ?? startUtc).Ticks;
            return new DateTime((minTicks + maxTicks) / 2, DateTimeKind.Utc);
        }

        double durationSec = totalInputFrames / (double)Math.Max(1m, fallbackFps);
        return startUtc.AddSeconds(durationSec * 0.5);
    }

    private static string SanitizeToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        Span<char> invalid = Path.GetInvalidFileNameChars();
        string trimmed = raw.Trim();
        var chars = new char[trimmed.Length];
        int len = 0;

        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (char.IsWhiteSpace(c))
            {
                chars[len++] = '_';
            }
            else if (invalid.IndexOf(c) < 0)
            {
                chars[len++] = c;
            }
        }

        return new string(chars, 0, len).Trim('_', '-');
    }

    private static bool IsValidDate(int y, int m, int d, int h, int min, int s, out DateTime dt)
    {
        dt = default;
        if (y is < 1990 or > 2100 || m is < 1 or > 12 || d is < 1 or > 31 || h is < 0 or > 23 || min is < 0 or > 59 || s is < 0 or > 59)
            return false;
        try
        {
            dt = new DateTime(y, m, d, h, min, s);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
