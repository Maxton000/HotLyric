using BlueFire.Toolkit.WinUI3.Text;
using HotLyric.Win32.Utils.LyricFiles;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Windows.Foundation;
using Windows.UI;

namespace HotLyric.Win32.Controls.LyricControlDrawingData
{
    internal class LyricDrawingTextClassic : LyricDrawingText
    {
        private readonly ICanvasResourceCreator resourceCreator;
        private readonly double scale;
        private List<CanvasCachedGeometry> geometries;
        private Rect bounds;

        // 逐字歌词（增强 LRC）的每个词/字的起止时间与在整行中的 x 范围（几何坐标）
        private List<WordRange> wordRanges = new List<WordRange>();

        public LyricDrawingTextClassic(
            ICanvasResourceCreator resourceCreator,
            FormattedText formattedText,
            float strokeWidth,
            double scale,
            LyricDrawingLineTextSizeType sizeType,
            ILyricLine? lyricLine = null)
        {
            this.resourceCreator = resourceCreator;
            StrokeWidth = strokeWidth;
            this.scale = scale;
            geometries = new List<CanvasCachedGeometry>();

            CanvasGeometry? geometry = null;

            using var textLayout = formattedText.CreateCanvasTextLayout(resourceCreator);

            geometry = CanvasGeometry.CreateText(textLayout);

            if (geometry != null)
            {
                geometry = geometry.Transform(Matrix3x2.CreateScale((float)scale));
                bounds = geometry.ComputeStrokeBounds(strokeWidth);

                var offsetX = 0f;
                var offsetY = 0f;

                if (sizeType == LyricDrawingLineTextSizeType.DrawSize)
                {
                    offsetX = -(float)bounds.Left;
                    offsetY = -(float)bounds.Top;

                    using (var old = geometry)
                    using (var old2 = old.Transform(Matrix3x2.CreateTranslation(offsetX, offsetY)))
                    using (var rectGeo = CanvasGeometry.CreateRectangle(resourceCreator, new Rect(0, 0, bounds.Width, bounds.Height)))
                    {
                        geometry = old2.CombineWith(
                            rectGeo,
                            Matrix3x2.Identity,
                            CanvasGeometryCombine.Intersect);
                    }
                    bounds.X = 0;
                    bounds.Y = 0;
                }

                BuildWordRanges(textLayout, offsetX, scale, lyricLine);

                geometries.Add(CanvasCachedGeometry.CreateFill(geometry));

                if (strokeWidth > 0)
                {
                    geometries.Add(CanvasCachedGeometry.CreateStroke(geometry, strokeWidth, new CanvasStrokeStyle()
                    {
                        TransformBehavior = strokeWidth > 1 ? CanvasStrokeTransformBehavior.Normal : CanvasStrokeTransformBehavior.Hairline
                    }));
                }

                geometry.Dispose();
            }
        }

        public float StrokeWidth { get; }

        private struct WordRange
        {
            public TimeSpan Start;
            public TimeSpan End;
            public double XStart;
            public double XEnd;
        }

        /// <summary>
        /// 构建逐字高亮范围：仅当该行带逐字时间（多个 span，或单个 span 的时间/范围不等同于整行）时启用。
        /// 位置通过 CanvasTextLayout.GetCharacterRegions 取每个词/字的实际排版边界，与整行文本完全对齐。
        /// </summary>
        private void BuildWordRanges(CanvasTextLayout textLayout, float offsetX, double geometryScale, ILyricLine? lyricLine)
        {
            wordRanges = new List<WordRange>();
            if (lyricLine == null) return;

            IReadOnlyList<ILyricLineSpan>? spans;
            try
            {
                spans = lyricLine.AllSpans;
            }
            catch
            {
                // 某些示例/装饰用途的 ILyricLine（如主题预览的 SampleLine）不实现逐字 span
                return;
            }
            if (spans == null || spans.Count == 0) return;

            var textLength = lyricLine.Text?.Length ?? 0;
            if (textLength <= 0) return;

            var hasWordTiming = spans.Count > 1;
            if (!hasWordTiming)
            {
                var only = spans[0];
                hasWordTiming = !(only.CharacterIndex == 0
                    && only.CharacterLength == textLength
                    && only.StartTime == lyricLine.StartTime
                    && only.EndTime == lyricLine.EndTime);
            }
            if (!hasWordTiming) return;

            foreach (var span in spans)
            {
                if (span == null) continue;
                var start = Math.Clamp(span.CharacterIndex, 0, textLength);
                var length = Math.Clamp(span.CharacterLength, 0, textLength - start);
                if (length <= 0) continue;

                CanvasTextLayoutRegion[]? regions;
                try
                {
                    regions = textLayout.GetCharacterRegions(start, length);
                }
                catch
                {
                    continue;
                }
                if (regions == null || regions.Length == 0) continue;

                var minX = double.MaxValue;
                var maxX = double.MinValue;
                foreach (var region in regions)
                {
                    var b = region.LayoutBounds;
                    if (b.Width <= 0 && b.Height <= 0) continue;
                    if (b.Left < minX) minX = b.Left;
                    if (b.Right > maxX) maxX = b.Right;
                }
                if (maxX < minX) continue;

                wordRanges.Add(new WordRange
                {
                    Start = span.StartTime,
                    End = span.EndTime,
                    XStart = minX * geometryScale + offsetX,
                    XEnd = maxX * geometryScale + offsetX,
                });
            }

            wordRanges.Sort((a, b) => a.Start.CompareTo(b.Start));
        }

        private double GetWordHighlightX(TimeSpan time, out bool finished)
        {
            finished = false;
            if (wordRanges.Count == 0) return bounds.Left;

            var x = bounds.Left;
            foreach (var range in wordRanges)
            {
                if (time < range.Start) break;

                if (range.End <= range.Start || time >= range.End)
                {
                    if (range.XEnd > x) x = range.XEnd;
                    continue;
                }

                var p = (time - range.Start).TotalMilliseconds / (range.End - range.Start).TotalMilliseconds;
                p = Math.Max(0, Math.Min(1, p));
                return range.XStart + (range.XEnd - range.XStart) * p;
            }

            finished = wordRanges.All(c => time >= c.End);
            return x;
        }

        protected override void DrawCore(CanvasDrawingSession drawingSession, in LyricDrawingParameters parameters)
        {
            if (geometries.Count == 0) return;

            var colors = parameters.Colors;
            var fillGeometry = geometries[0];
            var strokeGeometry = geometries.Count > 1 ? geometries[1] : null;

            // 阴影只按整行绘制一次，且始终使用统一、较浅的阴影色，不随已唱/未唱或高亮进度变化，
            // 避免已唱部分阴影被叠加加深、一行唱完后阴影突然变浅。
            DrawGlow(drawingSession, fillGeometry, GetUnifiedGlowColor(colors), parameters.LowFrameRateMode);

            if (parameters.ProgressAnimationMode == LyricControlProgressAnimationMode.Disabled)
            {
                DrawTextOnly(drawingSession, fillGeometry, strokeGeometry, colors.FillColor1, colors.StrokeColor1);
                return;
            }

            if (wordRanges.Count > 0)
            {
                var highlightX = GetWordHighlightX(parameters.Time, out var finished);

                if (finished || highlightX >= bounds.Right - 0.01)
                {
                    DrawTextOnly(drawingSession, fillGeometry, strokeGeometry, colors.FillColor2, colors.StrokeColor2);
                    return;
                }

                if (highlightX <= bounds.Left + 0.01)
                {
                    DrawTextOnly(drawingSession, fillGeometry, strokeGeometry, colors.FillColor1, colors.StrokeColor1);
                    return;
                }

                // 未唱部分铺底 + 已唱部分裁剪覆盖（只覆盖文字本身，不再叠阴影）
                DrawTextOnly(drawingSession, fillGeometry, strokeGeometry, colors.FillColor1, colors.StrokeColor1);

                var left = bounds.Left - 100 * scale;
                var top = bounds.Top - 100 * scale;
                var width = highlightX - bounds.Left + 100 * scale;
                var height = bounds.Height + 200 * scale;

                if (width > 0 && height > 0)
                {
                    using (var layer = drawingSession.CreateLayer(1, new Rect(left, top, width, height)))
                    {
                        DrawTextOnly(drawingSession, fillGeometry, strokeGeometry, colors.FillColor2, colors.StrokeColor2);
                    }
                }
                return;
            }

            // 无逐字时间的普通 LRC：取消按整行时长匀速扫过的样式。
            // 当前播放行静态显示为已播放配色；下一行 / 翻译行静态显示为未播放配色。
            if (parameters.IsSecondary)
            {
                DrawTextOnly(drawingSession, fillGeometry, strokeGeometry, colors.FillColor1, colors.StrokeColor1);
            }
            else
            {
                DrawTextOnly(drawingSession, fillGeometry, strokeGeometry, colors.FillColor2, colors.StrokeColor2);
            }
        }

        private static Color GetUnifiedGlowColor(LyricDrawingTextColors colors)
        {
            var c1 = colors.GlowColor1;
            var c2 = colors.GlowColor2;

            // 取两者中更浅的一方，并收敛到约一半透明度，使阴影始终较浅
            var lighter = c1.A <= c2.A ? c1 : c2;
            if (lighter.A == 0) return Color.FromArgb(0, 0, 0, 0);

            var alpha = (byte)Math.Max(1, Math.Min(255, (int)Math.Round(lighter.A * 0.5)));
            return Color.FromArgb(alpha, lighter.R, lighter.G, lighter.B);
        }

        private void DrawGlow(CanvasDrawingSession drawingSession, CanvasCachedGeometry fillGeometry, Color glowColor, bool lowFrameRateMode)
        {
            if (lowFrameRateMode || glowColor.A == 0) return;

            using (var commandList = new CanvasCommandList(drawingSession))
            {
                using (var ds = commandList.CreateDrawingSession())
                {
                    ds.DrawCachedGeometry(fillGeometry, glowColor);
                }

                using (var effect = new GaussianBlurEffect()
                {
                    Source = commandList,
                    BlurAmount = (float)scale / 3 * 2,
                    Optimization = EffectOptimization.Speed,
                })
                {
                    drawingSession.DrawImage(effect);
                }
            }
        }

        private static void DrawTextOnly(CanvasDrawingSession drawingSession, CanvasCachedGeometry fillGeometry, CanvasCachedGeometry? strokeGeometry, Color fillColor, Color strokeColor)
        {
            drawingSession.DrawCachedGeometry(fillGeometry, fillColor);

            if (strokeGeometry != null)
            {
                drawingSession.DrawCachedGeometry(strokeGeometry, strokeColor);
            }
        }

        protected override void DisposeCore(bool disposing)
        {
            var list = geometries;
            geometries = null!;

            foreach (var item in list)
            {
                item?.Dispose();
            }
        }
    }
}
