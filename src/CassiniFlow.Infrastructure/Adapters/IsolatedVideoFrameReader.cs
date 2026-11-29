using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;
using CassiniFlow.Infrastructure.Codecs;
using OpenCvSharp;

namespace CassiniFlow.Infrastructure.Adapters;

/// <summary>
/// Lecteur de trames isolé par instance (SER mmap ou OpenCV VideoCapture dédié)
/// évitant toute contention avec le cache de prévisualisation statique de UniversalMediaReader.
/// </summary>
public sealed class IsolatedVideoFrameReader : IMediaFrameReader
{
    private readonly string _filePath;
    private readonly SerFile? _serFile;
    private readonly VideoCapture? _videoCapture;
    private readonly Mat? _reusableMat;
    private readonly object _readLock = new();
    private int _nextSequentialIndex;
    private bool _disposed;

    public MediaInfo Info { get; }

    public IsolatedVideoFrameReader(string filePath, MediaInfo info)
    {
        _filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        Info = info ?? throw new ArgumentNullException(nameof(info));

        string ext = Path.GetExtension(filePath);
        if (ext.Equals(".ser", StringComparison.OrdinalIgnoreCase))
        {
            _serFile = new SerFile(filePath);
        }
        else if (UniversalMediaReader.IsOpenCvNativeAvailable)
        {
            try
            {
                var cap = UniversalMediaReader.OpenVideoCapture(filePath);
                if (cap.IsOpened())
                {
                    _videoCapture = cap;
                    _reusableMat = new Mat();
                }
                else
                {
                    cap.Dispose();
                }
            }
            catch
            {
                // Fallback vers UniversalMediaReader.ReadSingleFrame
            }
        }
    }

    public AstroFrame ReadFrame(int frameIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int maxIdx = Math.Max(0, Info.FrameCount - 1);
        int target = Math.Clamp(frameIndex, 0, maxIdx);

        if (_serFile is not null)
        {
            return _serFile.ReadFrame(target);
        }

        if (_videoCapture is not null && _reusableMat is not null)
        {
            lock (_readLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (target != _nextSequentialIndex)
                {
                    _videoCapture.PosFrames = target;
                }

                if (!_videoCapture.Read(_reusableMat) || _reusableMat.Empty())
                {
                    _videoCapture.PosFrames = target;
                    if (!_videoCapture.Read(_reusableMat) || _reusableMat.Empty())
                    {
                        return UniversalMediaReader.ReadSingleFrame(_filePath, target);
                    }
                }

                _nextSequentialIndex = target + 1;
                return UniversalMediaReader.MatToAstroFrame(_reusableMat, target);
            }
        }

        return UniversalMediaReader.ReadSingleFrame(_filePath, target);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_readLock)
        {
            _reusableMat?.Dispose();
            _videoCapture?.Dispose();
            _serFile?.Dispose();
        }
    }
}
