using CassiniFlow.Domain.Models;
using CassiniFlow.Domain.Ports.Outbound;
using OpenCvSharp;

namespace CassiniFlow.Infrastructure.Adapters;

/// <summary>
/// Adaptateur OpenCV pour la corrélation de phase sub-pixel avec mise en cache des matrices par géométrie.
/// </summary>
public sealed class OpenCvSurfaceCorrelator : ISurfaceCorrelator, IDisposable
{
    private readonly object _cacheLock = new();
    private Mat? _mat1;
    private Mat? _mat2;
    private Mat? _hanning;
    private int _cachedW;
    private int _cachedH;

    public SurfaceCorrelationResult ComputeShift(AstroFrame current, AstroFrame reference)
    {
        if (current.Width != reference.Width || current.Height != reference.Height || current.Width < 16 || current.Height < 16)
        {
            return new SurfaceCorrelationResult(false, 0, 0, 0);
        }

        lock (_cacheLock)
        {
            try
            {
                int w = current.Width;
                int h = current.Height;

                if (_mat1 is null || _mat2 is null || _hanning is null || _cachedW != w || _cachedH != h)
                {
                    _mat1?.Dispose();
                    _mat2?.Dispose();
                    _hanning?.Dispose();

                    _mat1 = new Mat(h, w, MatType.CV_32FC1);
                    _mat2 = new Mat(h, w, MatType.CV_32FC1);
                    _hanning = new Mat();
                    Cv2.CreateHanningWindow(_hanning, new Size(w, h), MatType.CV_32F);
                    _cachedW = w;
                    _cachedH = h;
                }

                FastCrossCorrelation.FillFloatLuminanceMat(current, _mat1);
                FastCrossCorrelation.FillFloatLuminanceMat(reference, _mat2);

                var shift = Cv2.PhaseCorrelate(_mat1, _mat2, _hanning, out double response);
                bool valid = !double.IsNaN(shift.X) && !double.IsNaN(shift.Y) && !double.IsNaN(response) && response >= 0.12;
                return new SurfaceCorrelationResult(valid, shift.X, shift.Y, response);
            }
            catch
            {
                return new SurfaceCorrelationResult(false, 0, 0, 0);
            }
        }
    }

    public void Dispose()
    {
        lock (_cacheLock)
        {
            _mat1?.Dispose();
            _mat2?.Dispose();
            _hanning?.Dispose();
            _mat1 = null;
            _mat2 = null;
            _hanning = null;
        }
    }
}
