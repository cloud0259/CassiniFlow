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
/// Port sortant dédié à l'écriture du fichier sidecar <c>.CameraSettings.txt</c> compatible SharpCap / AstroMetadataExtractor.
/// </summary>
public interface ICameraSettingsSidecarWriter
{
    string WriteSidecar(string serOutputPath, SerRecordingMetadata metadata);
}

/// <summary>
/// Fabrique de flux d'enregistrement SER initialisés à partir de la géométrie réelle de la première trame.
/// </summary>
public interface ISerRecorderFactory
{
    ISerFrameRecorder Create(string outputPath, AstroFrame sampleFrame, string instrumentName);

    ISerFrameRecorder Create(string outputPath, AstroFrame sampleFrame, SerRecordingMetadata metadata)
        => Create(outputPath, sampleFrame, metadata.InstrumentName);

    void WriteCameraSettingsSidecar(string serFilePath, SerRecordingMetadata metadata) { }
}
