using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Infrastructure.Codecs;

namespace CassiniFlow.Infrastructure.Adapters;

/// <summary>
/// Adaptateur d'export d'instantanés Live Stacking (FITS 16-bit, TIFF 16-bit, PNG 8-bit).
/// </summary>
public sealed class LiveSnapshotExporterAdapter : ILiveSnapshotExporter
{
    public void ExportRaw16(string path, AstroFrame frame, bool preferFits)
    {
        if (preferFits)
        {
            FitsFile.WriteFrame(path, frame);
        }
        else
        {
            UniversalMediaReader.WriteSingleImageFile(path, frame, is16Bit: true);
        }
    }

    public void ExportTiff16(string path, AstroFrame frame)
    {
        UniversalMediaReader.WriteSingleImageFile(path, frame, is16Bit: true);
    }

    public void ExportPng8(string path, AstroFrame frame)
    {
        UniversalMediaReader.WriteSingleImageFile(path, frame, is16Bit: false);
    }
}
