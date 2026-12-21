using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace InspectionWidget.Presentation.Visual
{
    public enum VectorIconKind
    {
        Camera,
        Check,
        Refresh,
        Folder,
        Usb,
        Zip,
        Link,
        Key,
        Warning,
        ChevronDown,
        ChevronRight,
        Close
    }

    /// <summary>
    /// 16/20 逻辑网格抗锯齿矢量图标绘制器（零字符字体依赖、零乱码、零常驻位图泄漏）。
    /// 同时提供系统无障碍降级探测（减少动画 / 高对比度 / 远程会话）。
    /// </summary>
    public static class VectorIcons
    {
        public static bool IsHighContrast()
        {
            try { return SystemInformation.HighContrast; }
            catch { return false; }
        }

        public static bool ShouldReduceMotion(bool appReduceMotion)
        {
            if (appReduceMotion) return true;
            try
            {
                if (SystemInformation.HighContrast) return true;
                if (SystemInformation.TerminalServerSession) return true;
                if (!SystemInformation.DragFullWindows) return true;
            }
            catch
            {
            }
            return false;
        }

        public static void Draw(Graphics g, VectorIconKind kind, Rectangle bounds, Color color, float strokeWidth = 1.5f)
        {
            if (g == null || bounds.Width <= 4 || bounds.Height <= 4)
                return;
            SmoothingMode prev = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float size = Math.Min(bounds.Width, bounds.Height);
            float x = bounds.X + (bounds.Width - size) / 2f;
            float y = bounds.Y + (bounds.Height - size) / 2f;
            float s = size / 16f;
            float sw = Math.Max(1.1f, strokeWidth * s);

            using (var pen = new Pen(color, sw))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;

                switch (kind)
                {
                    case VectorIconKind.Camera:
                        g.DrawRectangle(pen, x + 2f * s, y + 4.5f * s, 12f * s, 8.5f * s);
                        g.DrawLine(pen, x + 5.5f * s, y + 4.5f * s, x + 6.5f * s, y + 2.8f * s);
                        g.DrawLine(pen, x + 6.5f * s, y + 2.8f * s, x + 9.5f * s, y + 2.8f * s);
                        g.DrawLine(pen, x + 9.5f * s, y + 2.8f * s, x + 10.5f * s, y + 4.5f * s);
                        g.DrawEllipse(pen, x + 5.75f * s, y + 6.5f * s, 4.5f * s, 4.5f * s);
                        break;

                    case VectorIconKind.Check:
                        g.DrawLines(pen, new[]
                        {
                            new PointF(x + 3f * s, y + 8.5f * s),
                            new PointF(x + 6.5f * s, y + 12f * s),
                            new PointF(x + 13f * s, y + 4.5f * s)
                        });
                        break;

                    case VectorIconKind.Refresh:
                        g.DrawArc(pen, x + 3f * s, y + 3f * s, 10f * s, 10f * s, -45f, 280f);
                        g.DrawLines(pen, new[]
                        {
                            new PointF(x + 10.5f * s, y + 2.5f * s),
                            new PointF(x + 13f * s, y + 4.8f * s),
                            new PointF(x + 10f * s, y + 5.8f * s)
                        });
                        break;

                    case VectorIconKind.Folder:
                        g.DrawLines(pen, new[]
                        {
                            new PointF(x + 2f * s, y + 4f * s),
                            new PointF(x + 6.2f * s, y + 4f * s),
                            new PointF(x + 7.6f * s, y + 5.6f * s),
                            new PointF(x + 14f * s, y + 5.6f * s),
                            new PointF(x + 14f * s, y + 12.6f * s),
                            new PointF(x + 2f * s, y + 12.6f * s),
                            new PointF(x + 2f * s, y + 4f * s)
                        });
                        break;

                    case VectorIconKind.Usb:
                        g.DrawLine(pen, x + 8f * s, y + 2.5f * s, x + 8f * s, y + 13f * s);
                        g.DrawLines(pen, new[]
                        {
                            new PointF(x + 6.2f * s, y + 4.5f * s),
                            new PointF(x + 8f * s, y + 2.3f * s),
                            new PointF(x + 9.8f * s, y + 4.5f * s)
                        });
                        g.DrawLines(pen, new[]
                        {
                            new PointF(x + 8f * s, y + 10.2f * s),
                            new PointF(x + 4.8f * s, y + 8f * s),
                            new PointF(x + 4.8f * s, y + 6.2f * s)
                        });
                        g.DrawLines(pen, new[]
                        {
                            new PointF(x + 8f * s, y + 8.6f * s),
                            new PointF(x + 11.2f * s, y + 6.8f * s),
                            new PointF(x + 11.2f * s, y + 5.4f * s)
                        });
                        break;

                    case VectorIconKind.Zip:
                        g.DrawRectangle(pen, x + 3f * s, y + 2.5f * s, 10f * s, 11f * s);
                        for (float yy = 4.2f; yy <= 9.5f; yy += 2.2f)
                            g.DrawLine(pen, x + 7.2f * s, y + yy * s, x + 8.8f * s, y + yy * s);
                        g.DrawRectangle(pen, x + 6.8f * s, y + 10.2f * s, 2.4f * s, 2.4f * s);
                        break;

                    case VectorIconKind.Link:
                        g.DrawArc(pen, x + 2.2f * s, y + 5.8f * s, 6f * s, 5.2f * s, 90f, 180f);
                        g.DrawArc(pen, x + 7.8f * s, y + 5.0f * s, 6f * s, 5.2f * s, 270f, 180f);
                        g.DrawLine(pen, x + 5.5f * s, y + 8.2f * s, x + 10.5f * s, y + 7.8f * s);
                        break;

                    case VectorIconKind.Key:
                        g.DrawEllipse(pen, x + 2.5f * s, y + 5.2f * s, 5.5f * s, 5.5f * s);
                        g.DrawLine(pen, x + 8f * s, y + 8f * s, x + 13.8f * s, y + 8f * s);
                        g.DrawLine(pen, x + 11.8f * s, y + 8f * s, x + 11.8f * s, y + 10.5f * s);
                        break;

                    case VectorIconKind.Warning:
                        g.DrawEllipse(pen, x + 2f * s, y + 2f * s, 12f * s, 12f * s);
                        g.DrawLine(pen, x + 8f * s, y + 5f * s, x + 8f * s, y + 9.2f * s);
                        using (var br = new SolidBrush(color))
                            g.FillEllipse(br, x + 7.1f * s, y + 10.7f * s, 1.8f * s, 1.8f * s);
                        break;

                    case VectorIconKind.ChevronDown:
                        g.DrawLines(pen, new[]
                        {
                            new PointF(x + 4f * s, y + 6.2f * s),
                            new PointF(x + 8f * s, y + 10.2f * s),
                            new PointF(x + 12f * s, y + 6.2f * s)
                        });
                        break;

                    case VectorIconKind.ChevronRight:
                        g.DrawLines(pen, new[]
                        {
                            new PointF(x + 6.2f * s, y + 4f * s),
                            new PointF(x + 10.2f * s, y + 8f * s),
                            new PointF(x + 6.2f * s, y + 12f * s)
                        });
                        break;

                    case VectorIconKind.Close:
                        g.DrawLine(pen, x + 4f * s, y + 4f * s, x + 12f * s, y + 12f * s);
                        g.DrawLine(pen, x + 12f * s, y + 4f * s, x + 4f * s, y + 12f * s);
                        break;
                }
            }
            g.SmoothingMode = prev;
        }
    }
}
