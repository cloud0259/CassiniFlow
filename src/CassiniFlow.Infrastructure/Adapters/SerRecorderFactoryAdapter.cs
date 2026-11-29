using System.Globalization;
using System.Text;
using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Infrastructure.Codecs;

namespace CassiniFlow.Infrastructure.Adapters;

/// <summary>
/// Fabrique d'enregistreurs SER initialisés sur la géométrie réelle de la première trame capturée,
/// et générateur de fichiers sidecar <c>.CameraSettings.txt</c> compatibles SharpCap.
/// </summary>
public sealed class SerRecorderFactoryAdapter : ISerRecorderFactory, ICameraSettingsSidecarWriter
{
    public ISerFrameRecorder Create(string outputPath, AstroFrame sampleFrame, string instrumentName)
    {
        return Create(outputPath, sampleFrame, new SerRecordingMetadata(
            InstrumentName: string.IsNullOrWhiteSpace(instrumentName) ? "Camera" : instrumentName));
    }

    public ISerFrameRecorder Create(string outputPath, AstroFrame sampleFrame, SerRecordingMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(sampleFrame);
        ArgumentNullException.ThrowIfNull(metadata);

        DateTime startUtc = (metadata.StartTimeUtc ?? DateTime.UtcNow).ToUniversalTime();
        long utcTicks = startUtc.Ticks;
        long localTicks = startUtc.ToLocalTime().Ticks;
        int depth = sampleFrame.OriginalBitDepth <= 8 ? 8 : 16;
        bool isBayer = sampleFrame.Channels == 1 && sampleFrame.IsBayerRaw;
        string instrument = string.IsNullOrWhiteSpace(metadata.InstrumentName) ? "Camera" : metadata.InstrumentName;
        string observer = string.IsNullOrWhiteSpace(metadata.Observer) ? "CassiniFlow Live" : metadata.Observer;
        string telescope = string.IsNullOrWhiteSpace(metadata.Telescope) ? "Planetary Live" : metadata.Telescope;

        var writer = new SerStreamWriter(
            outputPath: outputPath,
            width: sampleFrame.Width,
            height: sampleFrame.Height,
            channels: sampleFrame.Channels,
            pixelDepthPerPlane: depth,
            isBayerRaw: isBayer,
            bayerPattern: sampleFrame.BayerPattern,
            observer: observer,
            instrument: instrument,
            telescope: telescope,
            dateTimeTicks: localTicks,
            dateTimeUtcTicks: utcTicks);

        return new SerFrameRecorderWrapper(writer);
    }

    public void WriteCameraSettingsSidecar(string serFilePath, SerRecordingMetadata metadata)
    {
        WriteSidecar(serFilePath, metadata);
    }

    public string WriteSidecar(string serOutputPath, SerRecordingMetadata metadata)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serOutputPath);
        ArgumentNullException.ThrowIfNull(metadata);

        string dir = Path.GetDirectoryName(serOutputPath) ?? string.Empty;
        string baseName = Path.GetFileNameWithoutExtension(serOutputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string sidecarPath = Path.Combine(dir, $"{baseName}.CameraSettings.txt");

        string instrument = string.IsNullOrWhiteSpace(metadata.InstrumentName) ? "Camera" : metadata.InstrumentName.Trim();
        string observer = string.IsNullOrWhiteSpace(metadata.Observer) ? "CassiniFlow Live" : metadata.Observer.Trim();
        string telescope = string.IsNullOrWhiteSpace(metadata.Telescope) ? "Planetary Live" : metadata.Telescope.Trim();
        int bitDepth = metadata.BitDepth <= 8 ? 8 : 16;
        bool isBayerRaw = metadata.Channels == 1 && metadata.IsBayerRaw;
        string colorSpace = metadata.Channels == 3
            ? (bitDepth <= 8 ? "RGB24" : "RGB48")
            : (isBayerRaw
                ? (bitDepth <= 8 ? "RAW8" : "RAW16")
                : (bitDepth <= 8 ? "MONO8" : "MONO16"));
        DateTime startUtc = (metadata.StartTimeUtc ?? DateTime.UtcNow).ToUniversalTime();
        int binning = Math.Max(1, metadata.Binning);

        var sb = new StringBuilder(512);
        // L'ordre des clés est calibré pour AstroMetadataExtractor.ParseSidecarContent :
        // Camera/Instrument avant toute autre clé, Exposure avec suffixe "ms", Gain numérique,
        // Bayer émis uniquement si IsBayerRaw == true, et aucun mot-clé *Time*/*Date*/*Start* sur DurationSeconds.
        sb.Append('[').Append(instrument).AppendLine("]");
        sb.Append("Camera=").AppendLine(instrument);
        sb.Append("Instrument=").AppendLine(instrument);
        sb.Append("Telescope=").AppendLine(telescope);
        sb.Append("Observer=").AppendLine(observer);
        if (!string.IsNullOrWhiteSpace(metadata.TargetName))
        {
            sb.Append("Target=").AppendLine(metadata.TargetName.Trim());
        }
        sb.AppendLine("FrameType=Light");
        sb.AppendLine("Output Format=SER file (*.ser)");
        sb.Append("Colour Space=").AppendLine(colorSpace);
        if (isBayerRaw)
        {
            sb.Append("Bayer=").AppendLine(metadata.BayerPattern.ToString().ToUpperInvariant());
        }
        sb.Append("Binning=").AppendLine(binning.ToString(CultureInfo.InvariantCulture));
        sb.Append("BitDepth=").AppendLine(bitDepth.ToString(CultureInfo.InvariantCulture));
        sb.Append("Capture Area=")
            .Append(metadata.Width.ToString(CultureInfo.InvariantCulture))
            .Append('x')
            .AppendLine(metadata.Height.ToString(CultureInfo.InvariantCulture));
        sb.Append("Exposure=").Append(metadata.ExposureMs.ToString("0.######", CultureInfo.InvariantCulture)).AppendLine("ms");
        sb.Append("Gain=").AppendLine(metadata.Gain.ToString(CultureInfo.InvariantCulture));
        sb.Append("Offset=").AppendLine(metadata.Offset.ToString(CultureInfo.InvariantCulture));
        sb.Append("White Bal (R)=").AppendLine(metadata.WhiteBalanceR.ToString(CultureInfo.InvariantCulture));
        sb.Append("White Bal (B)=").AppendLine(metadata.WhiteBalanceB.ToString(CultureInfo.InvariantCulture));
        sb.Append("TemperatureC=").AppendLine(metadata.SensorTemperatureC.ToString("0.0", CultureInfo.InvariantCulture));
        sb.Append("StartUTC=").AppendLine(startUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
        if (metadata.EndTimeUtc.HasValue)
        {
            sb.Append("EndUTC=").AppendLine(metadata.EndTimeUtc.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
        }
        sb.Append("FrameCount=").AppendLine(metadata.FramesRecorded.ToString(CultureInfo.InvariantCulture));
        sb.Append("DurationSeconds=").AppendLine(metadata.DurationSeconds.ToString("0.###", CultureInfo.InvariantCulture));
        sb.Append("SeeingTrigger=").AppendLine(metadata.UseSeeingMonitorTrigger ? "True" : "False");
        sb.Append("LimitMode=").AppendLine(metadata.LimitMode.ToString());

        File.WriteAllText(sidecarPath, sb.ToString(), Encoding.UTF8);
        return sidecarPath;
    }

    private sealed class SerFrameRecorderWrapper(SerStreamWriter writer) : ISerFrameRecorder
    {
        public void WriteFrame(AstroFrame frame) => writer.WriteFrame(frame);
        public void Finish() => writer.Finish();
        public void Dispose() => writer.Dispose();
    }
}
