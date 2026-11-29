using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Services;

/// <summary>
/// Moteur du domaine accumulant en continu les trames de calibration (Dark, Flat, Flat-Dark)
/// afin de calculer la trame maîtresse (Master Frame) moyenne sans surcharge mémoire.
/// </summary>
public sealed class MasterFrameAccumulator
{
    private long[]? _sum;
    private int _count;
    private int _width;
    private int _height;
    private int _channels;
    private int _bitDepth = 8;
    private bool _isBayerRaw;
    private BayerPattern _bayerPattern = BayerPattern.Rggb;
    private readonly AstroFrame? _darkSubtractor;

    public int Count => _count;

    public MasterFrameAccumulator(AstroFrame? darkSubtractor = null)
    {
        _darkSubtractor = darkSubtractor;
    }

    /// <summary>
    /// Réinitialise l'accumulateur pour une nouvelle série de calibration en conservant le buffer interne si compatible.
    /// </summary>
    public void Reset()
    {
        _count = 0;
        _width = 0;
        _height = 0;
        _channels = 0;
        _bitDepth = 8;
        _isBayerRaw = false;
        _bayerPattern = BayerPattern.Rggb;
        if (_sum is not null)
        {
            Array.Clear(_sum, 0, _sum.Length);
        }
    }

    public unsafe void AddFrame(AstroFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        int len = frame.Data.Length;
        if (len <= 0 || frame.Width <= 0 || frame.Height <= 0 || frame.Channels <= 0)
        {
            return;
        }

        if (_count == 0)
        {
            _width = frame.Width;
            _height = frame.Height;
            _channels = frame.Channels;
            _bitDepth = frame.OriginalBitDepth;
            _isBayerRaw = frame.IsBayerRaw;
            _bayerPattern = frame.BayerPattern;

            if (_sum is null || _sum.Length != len)
            {
                _sum = new long[len];
            }
            else
            {
                Array.Clear(_sum, 0, len);
            }
        }
        else if (frame.Width != _width || frame.Height != _height || frame.Channels != _channels)
        {
            return;
        }

        fixed (ushort* pFrame = frame.Data)
        fixed (long* pSum = _sum)
        {
            if (_darkSubtractor is not null
                && _darkSubtractor.Width == frame.Width
                && _darkSubtractor.Height == frame.Height
                && _darkSubtractor.Channels == frame.Channels
                && _darkSubtractor.Data.Length == len)
            {
                fixed (ushort* pDark = _darkSubtractor.Data)
                {
                    for (int i = 0; i < len; i++)
                    {
                        int val = pFrame[i] - pDark[i];
                        pSum[i] += val > 0 ? val : 0;
                    }
                }
            }
            else
            {
                for (int i = 0; i < len; i++)
                {
                    pSum[i] += pFrame[i];
                }
            }
        }
        _count++;
    }

    public unsafe AstroFrame? ProduceMasterFrame()
    {
        if (_count == 0 || _sum == null) return null;

        var master = new AstroFrame(_width, _height, _channels, _bitDepth)
        {
            IsBayerRaw = _isBayerRaw,
            BayerPattern = _bayerPattern
        };
        int len = _sum.Length;
        double invCount = 1.0 / _count;

        fixed (long* pSum = _sum)
        fixed (ushort* pMaster = master.Data)
        {
            for (int i = 0; i < len; i++)
            {
                pMaster[i] = (ushort)Math.Clamp((long)Math.Round(pSum[i] * invCount), 0, 65535);
            }
        }

        return master;
    }
}

