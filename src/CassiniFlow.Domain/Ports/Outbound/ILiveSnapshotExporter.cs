using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Ports.Outbound;

/// <summary>
/// Port sortant pour l'export d'instantanés 16-bit (FITS/TIFF) et PNG 8-bit.
/// </summary>
public interface ILiveSnapshotExporter
{
    void ExportRaw16(string path, AstroFrame frame, bool preferFits);
    void ExportTiff16(string path, AstroFrame frame);
    void ExportPng8(string path, AstroFrame frame);
}
