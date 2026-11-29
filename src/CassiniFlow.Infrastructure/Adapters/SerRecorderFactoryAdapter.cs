using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Infrastructure.Codecs;

namespace CassiniFlow.Infrastructure.Adapters;

/// <summary>
/// Fabrique d'enregistreurs SER initialisés sur la géométrie réelle de la première trame capturée.
/// </summary>
public sealed class SerRecorderFactoryAdapter : ISerRecorderFactory
{
    public ISerFrameRecorder Create(string outputPath, AstroFrame sampleFrame, string instrumentName)
    {
        long nowTicks = DateTime.UtcNow.Ticks;
        int depth = sampleFrame.OriginalBitDepth <= 8 ? 8 : 16;
        bool isBayer = sampleFrame.Channels == 1 && sampleFrame.IsBayerRaw;

        var writer = new SerStreamWriter(
            outputPath: outputPath,
            width: sampleFrame.Width,
            height: sampleFrame.Height,
            channels: sampleFrame.Channels,
            pixelDepthPerPlane: depth,
            isBayerRaw: isBayer,
            bayerPattern: sampleFrame.BayerPattern,
            observer: "CassiniFlow Live",
            instrument: string.IsNullOrWhiteSpace(instrumentName) ? "Camera" : instrumentName,
            telescope: "Planetary Live",
            dateTimeTicks: nowTicks,
            dateTimeUtcTicks: nowTicks);

        return new SerFrameRecorderWrapper(writer);
    }

    private sealed class SerFrameRecorderWrapper(SerStreamWriter writer) : ISerFrameRecorder
    {
        public void WriteFrame(AstroFrame frame) => writer.WriteFrame(frame);
        public void Finish() => writer.Finish();
        public void Dispose() => writer.Dispose();
    }
}
