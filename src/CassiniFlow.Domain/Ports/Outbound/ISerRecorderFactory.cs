using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Ports.Outbound;

/// <summary>
/// Port sortant pour l'enregistrement continu de trames brutes au format SER.
/// </summary>
public interface ISerFrameRecorder : IDisposable
{
    void WriteFrame(AstroFrame frame);
    void Finish();
}

/// <summary>
/// Fabrique de flux d'enregistrement SER initialisés à partir de la géométrie réelle de la première trame.
/// </summary>
public interface ISerRecorderFactory
{
    ISerFrameRecorder Create(string outputPath, AstroFrame sampleFrame, string instrumentName);
}
