using CassiniFlow.Domain.Models;

namespace CassiniFlow.Domain.Services;

/// <summary>
/// Processeur non destructif d'effets d'affichage (Display FX), recadrage ROI logiciel
/// et lecture de pixels sous le curseur pour le Live Stacking.
/// </summary>
public static unsafe class LiveDisplayFxProcessor
{
    /// <summary>
    /// Applique les effets d'affichage non destructifs (canaux, négatif, flip, rotation, image fantôme)
    /// sans modifier <paramref name="frame"/> ni les données empilées.
    /// </summary>
    public static AstroFrame ApplyDisplayFx(AstroFrame frame, LiveDisplayFxSettings fx, AstroFrame? ghostFrame = null)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(fx);

        bool applyGhost = fx.EnableGhostOverlay && ghostFrame is not null && fx.GhostOpacityPercent > 0;
        if (fx.IsIdentity && !applyGhost)
        {
            return frame;
        }

        int srcW = frame.Width;
        int srcH = frame.Height;
        int ch = frame.Channels;
        if (srcW <= 0 || srcH <= 0 || (ch != 1 && ch != 3) || frame.Data.Length < srcW * srcH * ch)
        {
            return frame;
        }

        bool rotQuarter = fx.Rotation is LiveDisplayRotation.Rotate90 or LiveDisplayRotation.Rotate270;
        int dstW = rotQuarter ? srcH : srcW;
        int dstH = rotQuarter ? srcW : srcH;

        var dst = new AstroFrame(dstW, dstH, ch, frame.OriginalBitDepth)
        {
            FrameIndex = frame.FrameIndex,
            IsBayerRaw = false,
            BayerPattern = frame.BayerPattern,
            TimestampUtc = frame.TimestampUtc,
            QualityScore = frame.QualityScore,
            DetectedCentroidX = frame.DetectedCentroidX,
            DetectedCentroidY = frame.DetectedCentroidY
        };

        bool invert = fx.InvertNegative;
        bool flipH = fx.FlipHorizontal;
        bool flipV = fx.FlipVertical;
        LiveDisplayRotation rot = fx.Rotation;
        LiveChannelDisplayMode chMode = fx.ChannelMode;

        fixed (ushort* pSrc = frame.Data)
        fixed (ushort* pDst = dst.Data)
        {
            for (int sy = 0; sy < srcH; sy++)
            {
                int my = flipV ? (srcH - 1 - sy) : sy;
                for (int sx = 0; sx < srcW; sx++)
                {
                    int mx = flipH ? (srcW - 1 - sx) : sx;

                    int dx, dy;
                    switch (rot)
                    {
                        case LiveDisplayRotation.Rotate90:
                            dx = srcH - 1 - my;
                            dy = mx;
                            break;
                        case LiveDisplayRotation.Rotate180:
                            dx = srcW - 1 - mx;
                            dy = srcH - 1 - my;
                            break;
                        case LiveDisplayRotation.Rotate270:
                            dx = my;
                            dy = srcW - 1 - mx;
                            break;
                        default:
                            dx = mx;
                            dy = my;
                            break;
                    }

                    if (ch == 1)
                    {
                        ushort v = pSrc[sy * srcW + sx];
                        if (invert) v = (ushort)(65535 - v);
                        pDst[dy * dstW + dx] = v;
                    }
                    else
                    {
                        int sIdx = (sy * srcW + sx) * 3;
                        ushort r = pSrc[sIdx];
                        ushort g = pSrc[sIdx + 1];
                        ushort b = pSrc[sIdx + 2];

                        switch (chMode)
                        {
                            case LiveChannelDisplayMode.RedOnly:
                                g = 0; b = 0;
                                break;
                            case LiveChannelDisplayMode.GreenOnly:
                                r = 0; b = 0;
                                break;
                            case LiveChannelDisplayMode.BlueOnly:
                                r = 0; g = 0;
                                break;
                            case LiveChannelDisplayMode.RedAsMono:
                                g = r; b = r;
                                break;
                            case LiveChannelDisplayMode.GreenAsMono:
                                r = g; b = g;
                                break;
                            case LiveChannelDisplayMode.BlueAsMono:
                                r = b; g = b;
                                break;
                        }

                        if (invert)
                        {
                            r = (ushort)(65535 - r);
                            g = (ushort)(65535 - g);
                            b = (ushort)(65535 - b);
                        }

                        int dIdx = (dy * dstW + dx) * 3;
                        pDst[dIdx] = r;
                        pDst[dIdx + 1] = g;
                        pDst[dIdx + 2] = b;
                    }
                }
            }
        }

        if (applyGhost && ghostFrame is not null)
        {
            BlendGhostFrameInPlace(dst, ghostFrame, fx.GhostOpacityPercent);
        }

        return dst;
    }

    private static void BlendGhostFrameInPlace(AstroFrame dst, AstroFrame ghost, int opacityPercent)
    {
        int dstW = dst.Width;
        int dstH = dst.Height;
        int dstCh = dst.Channels;
        int gW = ghost.Width;
        int gH = ghost.Height;
        int gCh = ghost.Channels;
        if (gW <= 0 || gH <= 0 || (gCh != 1 && gCh != 3) || ghost.Data.Length < gW * gH * gCh)
        {
            return;
        }

        double alpha = Math.Clamp(opacityPercent, 0, 100) / 100.0;
        double invAlpha = 1.0 - alpha;
        int offX = (dstW - gW) / 2;
        int offY = (dstH - gH) / 2;

        fixed (ushort* pDst = dst.Data)
        fixed (ushort* pGhost = ghost.Data)
        {
            for (int dy = 0; dy < dstH; dy++)
            {
                int gy = dy - offY;
                if ((uint)gy >= (uint)gH) continue;

                for (int dx = 0; dx < dstW; dx++)
                {
                    int gx = dx - offX;
                    if ((uint)gx >= (uint)gW) continue;

                    if (dstCh == 1)
                    {
                        ushort gv = gCh == 1
                            ? pGhost[gy * gW + gx]
                            : (ushort)((pGhost[(gy * gW + gx) * 3] * 77 + pGhost[(gy * gW + gx) * 3 + 1] * 150 + pGhost[(gy * gW + gx) * 3 + 2] * 29) >> 8);
                        int dIdx = dy * dstW + dx;
                        pDst[dIdx] = (ushort)Math.Clamp((int)(pDst[dIdx] * invAlpha + gv * alpha + 0.5), 0, 65535);
                    }
                    else
                    {
                        int dIdx = (dy * dstW + dx) * 3;
                        ushort gr, gg, gb;
                        if (gCh == 3)
                        {
                            int gIdx = (gy * gW + gx) * 3;
                            gr = pGhost[gIdx];
                            gg = pGhost[gIdx + 1];
                            gb = pGhost[gIdx + 2];
                        }
                        else
                        {
                            gr = gg = gb = pGhost[gy * gW + gx];
                        }

                        pDst[dIdx] = (ushort)Math.Clamp((int)(pDst[dIdx] * invAlpha + gr * alpha + 0.5), 0, 65535);
                        pDst[dIdx + 1] = (ushort)Math.Clamp((int)(pDst[dIdx + 1] * invAlpha + gg * alpha + 0.5), 0, 65535);
                        pDst[dIdx + 2] = (ushort)Math.Clamp((int)(pDst[dIdx + 2] * invAlpha + gb * alpha + 0.5), 0, 65535);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Recadre une trame selon une ROI logicielle bornée, en préservant la parité Bayer si la trame est brute.
    /// </summary>
    public static AstroFrame ApplySoftwareRoiCrop(AstroFrame frame, int x, int y, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(frame);

        int srcW = frame.Width;
        int srcH = frame.Height;
        int ch = frame.Channels;
        if (srcW <= 0 || srcH <= 0) return frame;

        int w = Math.Clamp(width, 16, srcW);
        int h = Math.Clamp(height, 16, srcH);
        int rx = Math.Clamp(x, 0, srcW - w);
        int ry = Math.Clamp(y, 0, srcH - h);

        if (frame.IsBayerRaw && ch == 1)
        {
            rx &= ~1;
            ry &= ~1;
            if (w > 16 && (w & 1) == 1) w--;
            if (h > 16 && (h & 1) == 1) h--;
        }

        if (rx == 0 && ry == 0 && w == srcW && h == srcH)
        {
            return frame;
        }

        var cropped = new AstroFrame(w, h, ch, frame.OriginalBitDepth)
        {
            FrameIndex = frame.FrameIndex,
            IsBayerRaw = frame.IsBayerRaw,
            BayerPattern = frame.BayerPattern,
            TimestampUtc = frame.TimestampUtc,
            QualityScore = frame.QualityScore
        };

        int rowElements = w * ch;
        int srcStride = srcW * ch;
        for (int row = 0; row < h; row++)
        {
            int srcOffset = (ry + row) * srcStride + rx * ch;
            int dstOffset = row * rowElements;
            Array.Copy(frame.Data, srcOffset, cropped.Data, dstOffset, rowElements);
        }

        return cropped;
    }

    /// <summary>
    /// Lit la valeur exacte d'un pixel et la moyenne sur un voisinage 3×3 (en % de dynamique 16-bit).
    /// </summary>
    public static PixelReadoutInfo SamplePixelReadout(AstroFrame frame, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(frame);

        int w = frame.Width;
        int h = frame.Height;
        int ch = frame.Channels;
        if (w <= 0 || h <= 0 || (ch != 1 && ch != 3) || frame.Data.Length < w * h * ch)
        {
            return new PixelReadoutInfo(0, 0, w, h, ch == 3, 0, 0, 0, 0.0);
        }

        int px = Math.Clamp(x, 0, w - 1);
        int py = Math.Clamp(y, 0, h - 1);

        ushort r, g, b;
        if (ch == 1)
        {
            r = g = b = frame.Data[py * w + px];
        }
        else
        {
            int idx = (py * w + px) * 3;
            r = frame.Data[idx];
            g = frame.Data[idx + 1];
            b = frame.Data[idx + 2];
        }

        double sum = 0;
        int count = 0;
        for (int dy = -1; dy <= 1; dy++)
        {
            int ny = py + dy;
            if ((uint)ny >= (uint)h) continue;
            for (int dx = -1; dx <= 1; dx++)
            {
                int nx = px + dx;
                if ((uint)nx >= (uint)w) continue;
                if (ch == 1)
                {
                    sum += frame.Data[ny * w + nx];
                }
                else
                {
                    int nIdx = (ny * w + nx) * 3;
                    sum += (frame.Data[nIdx] * 0.299 + frame.Data[nIdx + 1] * 0.587 + frame.Data[nIdx + 2] * 0.114);
                }
                count++;
            }
        }

        double meanPercent = count > 0 ? (sum / count) * 100.0 / 65535.0 : 0.0;
        return new PixelReadoutInfo(px, py, w, h, ch == 3, r, g, b, meanPercent);
    }
}
