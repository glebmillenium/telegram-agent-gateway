using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace GatewayTray;

internal static class TrayArtwork
{
    public static readonly Color Healthy = Color.FromArgb(77, 231, 168);
    public static readonly Color Attention = Color.FromArgb(255, 189, 90);
    public static readonly Color Offline = Color.FromArgb(255, 88, 108);

    public static Icon Create(Color status)
    {
        using var bitmap = Draw(SystemInformation.SmallIconSize.Width, status);
        var handle = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    internal static Bitmap Draw(int size, Color status)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var canvas = Graphics.FromImage(bitmap);
        canvas.SmoothingMode = SmoothingMode.AntiAlias;
        canvas.ScaleTransform(size / 24f, size / 24f);

        const float near = 0.65f;
        const float diameter = 10.5f;
        const float far = 24f - near - diameter;
        using var tile = new GraphicsPath();
        tile.AddArc(near, near, diameter, diameter, 180, 90);
        tile.AddArc(far, near, diameter, diameter, 270, 90);
        tile.AddArc(far, far, diameter, diameter, 0, 90);
        tile.AddArc(near, far, diameter, diameter, 90, 90);
        tile.CloseFigure();
        using var face = new LinearGradientBrush(new RectangleF(0, 0, 24, 24),
            Color.FromArgb(49, 69, 113), Color.FromArgb(20, 31, 58), 60f);
        using var outline = new Pen(Color.FromArgb(97, 121, 166), 0.85f);
        canvas.FillPath(face, tile);
        canvas.DrawPath(outline, tile);

        using var plane = new SolidBrush(Color.FromArgb(238, 251, 255));
        canvas.FillPolygon(plane, new PointF[] {
            new(4.0f, 10.3f), new(19.5f, 4.8f), new(15.9f, 16.2f),
            new(11.8f, 13.2f), new(9.3f, 15.5f), new(9.7f, 12.5f)
        });
        using var fold = new SolidBrush(Color.FromArgb(123, 174, 239));
        canvas.FillPolygon(fold, new PointF[] {
            new(9.7f, 12.5f), new(17.0f, 6.65f), new(11.8f, 13.2f), new(9.3f, 15.5f)
        });

        using var badge = new SolidBrush(Color.FromArgb(16, 26, 49));
        using var lamp = new SolidBrush(status);
        canvas.FillEllipse(badge, 15.15f, 15.15f, 8.35f, 8.35f);
        canvas.FillEllipse(lamp, 16.5f, 16.5f, 5.65f, 5.65f);
        return bitmap;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint handle);
}
