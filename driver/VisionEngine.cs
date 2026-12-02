using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace WinCuaDriver
{
    /// <summary>
    /// Zero-dependency pure C# computer vision helpers (LockBits grayscale NCC template matching + frame stability diff).
    /// </summary>
    public static class VisionEngine
    {
        public static object FindImageTemplate(string haystackPath, string templatePath, double threshold = 0.86, int maxMatches = 5, double scaleX = 1.0, double scaleY = 1.0, int offsetX = 0, int offsetY = 0)
        {
            if (!File.Exists(haystackPath))
                throw new CuaException("FILE_NOT_FOUND", $"Window screenshot not found: {haystackPath}");
            if (!File.Exists(templatePath))
                throw new CuaException("FILE_NOT_FOUND", $"Template image not found: {templatePath}");

            threshold = Math.Clamp(threshold, 0.50, 0.999);
            maxMatches = Math.Clamp(maxMatches, 1, 20);

            var (hGray, hW, hH) = LoadGrayscale(haystackPath);
            var (tGray, tW, tH) = LoadGrayscale(templatePath);

            if (tW > hW || tH > hH || tW < 4 || tH < 4)
            {
                return new { ok = true, found = false, count = 0, matches = Array.Empty<object>(), reason = $"Template ({tW}x{tH}) invalid for target ({hW}x{hH})." };
            }

            // Precompute template mean & energy for fast zero-mean normalized cross-correlation (ZNCC)
            int tLen = tW * tH;
            int sampleStep = (tW >= 24 && tH >= 24) ? 2 : 1;
            var sampleOffsets = new List<(int tx, int ty, double tv)>(tLen / (sampleStep * sampleStep) + 1);
            double tSum = 0;
            for (int ty = 0; ty < tH; ty += sampleStep)
            {
                int row = ty * tW;
                for (int tx = 0; tx < tW; tx += sampleStep)
                {
                    double v = tGray[row + tx];
                    tSum += v;
                    sampleOffsets.Add((tx, ty, v));
                }
            }
            int nSamples = sampleOffsets.Count;
            double tMean = tSum / nSamples;
            double tNormSq = 0;
            var tCentered = new (int tx, int ty, double dt)[nSamples];
            for (int i = 0; i < nSamples; i++)
            {
                double dt = sampleOffsets[i].tv - tMean;
                tCentered[i] = (sampleOffsets[i].tx, sampleOffsets[i].ty, dt);
                tNormSq += dt * dt;
            }
            bool flatTemplate = tNormSq < 1e-6;
            double tNorm = Math.Sqrt(Math.Max(1e-9, tNormSq));

            double ScoreAt(int ox, int oy)
            {
                double hSum = 0;
                for (int i = 0; i < nSamples; i++)
                {
                    var (tx, ty, _) = tCentered[i];
                    hSum += hGray[(oy + ty) * hW + (ox + tx)];
                }
                double hMean = hSum / nSamples;

                if (flatTemplate)
                {
                    double diffSum = 0;
                    for (int i = 0; i < nSamples; i++)
                    {
                        var (tx, ty, _) = tCentered[i];
                        diffSum += Math.Abs(hGray[(oy + ty) * hW + (ox + tx)] - tMean);
                    }
                    return 1.0 - (diffSum / (nSamples * 255.0));
                }

                double dot = 0;
                double hNormSq = 0;
                for (int i = 0; i < nSamples; i++)
                {
                    var (tx, ty, dt) = tCentered[i];
                    double dh = hGray[(oy + ty) * hW + (ox + tx)] - hMean;
                    dot += dh * dt;
                    hNormSq += dh * dh;
                }
                if (hNormSq < 1e-6) return 0.0;
                return dot / (Math.Sqrt(hNormSq) * tNorm);
            }

            // Stage 1: Coarse search
            int coarseStep = (tW >= 28 && tH >= 28) ? 3 : ((tW >= 14 && tH >= 14) ? 2 : 1);
            double coarseThreshold = Math.Max(0.45, threshold - 0.14);
            var peaks = new List<(int x, int y, double score)>();

            int maxX = hW - tW;
            int maxY = hH - tH;
            for (int y = 0; y <= maxY; y += coarseStep)
            {
                for (int x = 0; x <= maxX; x += coarseStep)
                {
                    double s = ScoreAt(x, y);
                    if (s >= coarseThreshold)
                    {
                        peaks.Add((x, y, s));
                    }
                }
            }

            // Keep top coarse candidates & refine at 1px precision
            var refined = new List<(int x, int y, double score)>();
            foreach (var p in peaks.OrderByDescending(k => k.score).Take(48))
            {
                int bestX = p.x, bestY = p.y;
                double bestS = p.score;
                if (coarseStep > 1)
                {
                    int x0 = Math.Max(0, p.x - coarseStep);
                    int x1 = Math.Min(maxX, p.x + coarseStep);
                    int y0 = Math.Max(0, p.y - coarseStep);
                    int y1 = Math.Min(maxY, p.y + coarseStep);
                    for (int ry = y0; ry <= y1; ry++)
                    {
                        for (int rx = x0; rx <= x1; rx++)
                        {
                            double rs = ScoreAt(rx, ry);
                            if (rs > bestS)
                            {
                                bestS = rs;
                                bestX = rx;
                                bestY = ry;
                            }
                        }
                    }
                }
                if (bestS >= threshold)
                {
                    refined.Add((bestX, bestY, bestS));
                }
            }

            // Non-maximum suppression
            var finalHits = new List<object>();
            var accepted = new List<(int x, int y)>();
            int minDistX = Math.Max(4, tW / 2);
            int minDistY = Math.Max(4, tH / 2);
            foreach (var r in refined.OrderByDescending(k => k.score))
            {
                if (accepted.Any(a => Math.Abs(a.x - r.x) < minDistX && Math.Abs(a.y - r.y) < minDistY))
                    continue;
                accepted.Add((r.x, r.y));
                int wx = (int)Math.Round(offsetX + r.x * scaleX);
                int wy = (int)Math.Round(offsetY + r.y * scaleY);
                int ww = Math.Max(1, (int)Math.Round(tW * scaleX));
                int wh = Math.Max(1, (int)Math.Round(tH * scaleY));
                finalHits.Add(new
                {
                    x = wx,
                    y = wy,
                    width = ww,
                    height = wh,
                    cx = wx + ww / 2,
                    cy = wy + wh / 2,
                    score = Math.Round(r.score, 4)
                });
                if (finalHits.Count >= maxMatches) break;
            }

            return new
            {
                ok = true,
                found = finalHits.Count > 0,
                count = finalHits.Count,
                threshold,
                matches = finalHits
            };
        }

        public static object CompareFrames(string pathA, string pathB)
        {
            var gA = LoadThumbnail32(pathA);
            var gB = LoadThumbnail32(pathB);
            double diffSum = 0;
            int changedCells = 0;
            for (int i = 0; i < gA.Length; i++)
            {
                double d = Math.Abs(gA[i] - gB[i]) / 255.0;
                diffSum += d;
                if (d > 0.04) changedCells++;
            }
            double mad = diffSum / gA.Length;
            return new
            {
                ok = true,
                diffRatio = Math.Round(mad, 5),
                changedCells,
                totalCells = gA.Length
            };
        }

        private static byte[] LoadThumbnail32(string path)
        {
            using var src = new Bitmap(path);
            using var thumb = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(thumb))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g.DrawImage(src, 0, 0, 32, 32);
            }
            var (gray, _, _) = ExtractGrayscale(thumb);
            return gray;
        }

        private static (byte[] gray, int width, int height) LoadGrayscale(string path)
        {
            using var src = new Bitmap(path);
            using var bmp = src.PixelFormat == PixelFormat.Format32bppArgb
                ? new Bitmap(src)
                : src.Clone(new Rectangle(0, 0, src.Width, src.Height), PixelFormat.Format32bppArgb);
            return ExtractGrayscale(bmp);
        }

        private static (byte[] gray, int width, int height) ExtractGrayscale(Bitmap bmp)
        {
            int w = bmp.Width;
            int h = bmp.Height;
            var gray = new byte[w * h];
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = Math.Abs(data.Stride);
                var row = new byte[stride];
                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, stride);
                    int outRow = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int idx = x * 4;
                        // Rec.601 luma from BGRA
                        gray[outRow + x] = (byte)((row[idx] * 29 + row[idx + 1] * 150 + row[idx + 2] * 77) >> 8);
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return (gray, w, h);
        }
    }
}
