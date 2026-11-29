using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Infrastructure.Adapters;
using CassiniFlow.Infrastructure.Codecs;
using CassiniFlow.Infrastructure.Metadata;

namespace CassiniFlow.Infrastructure.Factories;

public sealed class MediaReaderFactory : IMediaReaderFactory
{
    public IMediaFrameReader CreateReader(string filePath)
    {
        var info = Inspect(filePath);
        return new IsolatedVideoFrameReader(filePath, info);
    }

    public MediaInfo Inspect(string filePath)
    {
        var summary = UniversalMediaReader.InspectFile(filePath);
        string ext = Path.GetExtension(filePath);
        bool isBayer = false;
        BayerPattern bayer = BayerPattern.Rggb;
        int bitDepth = 8;

        if (ext.Equals(".ser", StringComparison.OrdinalIgnoreCase))
        {
            using var ser = new SerFile(filePath);
            isBayer = ser.Header.IsBayer;
            bayer = ser.Header.ToBayerPattern();
            bitDepth = ser.Header.PixelDepthPerPlane > 8 ? 16 : 8;
        }
        else if (ext.Equals(".fit", StringComparison.OrdinalIgnoreCase)
              || ext.Equals(".fits", StringComparison.OrdinalIgnoreCase))
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var meta = FitsFile.ReadMetadata(fs);
            bitDepth = Math.Abs(meta.BitPix) > 8 ? 16 : 8;
            isBayer = !string.IsNullOrEmpty(meta.BayerPat);
            if (isBayer)
            {
                bayer = FitsFile.ParseBayerPattern(meta.BayerPat);
            }
        }
        else if (AstroMetadataExtractor.TryDetectSidecarBayerPattern(filePath, out var sidecarBayer))
        {
            isBayer = true;
            bayer = sidecarBayer;
        }

        return new MediaInfo(
            summary.FilePath,
            summary.FormatBadge,
            summary.FrameCount,
            summary.Width,
            summary.Height,
            bitDepth,
            summary.Fps,
            isBayer,
            bayer);
    }

    public (AstroFrame Frame, int OriginalWidth, int OriginalHeight) ReadPreviewFrame(string filePath, int frameIndex, int maxDimension)
    {
        var preview = UniversalMediaReader.ReadPreviewFrame(filePath, frameIndex, maxDimension);
        return (preview.Frame, preview.OriginalWidth, preview.OriginalHeight);
    }
}
