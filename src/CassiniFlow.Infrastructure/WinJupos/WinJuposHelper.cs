using CassiniFlow.Domain.Models;
using DomainWinJupos = CassiniFlow.Domain.WinJupos.WinJuposHelper;

namespace CassiniFlow.Infrastructure.WinJupos;

/// <summary>
/// Façade de rétrocompatibilité déléguant vers <see cref="DomainWinJupos"/>.
/// </summary>
public static class WinJuposHelper
{
    public static bool TryExtractDateTime(string filePath, bool convertLocalToUtc, out DateTime extractedUtc)
        => DomainWinJupos.TryExtractDateTime(filePath, convertLocalToUtc, out extractedUtc);

    /// <summary>
    /// Formats a UTC DateTime into WinJUPOS standard prefix: YYYY-MM-DD-HHMM_S
    /// where S is tenths of a minute (0..9).
    /// </summary>
    public static string FormatWinJuposPrefix(DateTime utcTime)
        => DomainWinJupos.FormatWinJuposPrefix(utcTime);

    /// <summary>
    /// Formats a complete WinJUPOS SER filename (e.g. <c>2026-11-29-1430_5-Jupiter.ser</c>).
    /// </summary>
    public static string FormatWinJuposSerFileName(DateTime utcTime, string? targetName, string? suffix = null)
        => DomainWinJupos.FormatWinJuposSerFileName(utcTime, targetName, suffix);

    public static DateTime ComputeReferenceTime(
        DateTime startUtc,
        IReadOnlyList<AstroFrame> outputFrames,
        int totalInputFrames,
        decimal fallbackFps,
        WinJuposTimeReference mode)
        => DomainWinJupos.ComputeReferenceTime(startUtc, outputFrames, totalInputFrames, fallbackFps, mode);
}
