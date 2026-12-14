using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using MatDesktop;
using MatDriveDesktop.Core.Sync;

namespace MatDriveDesktop.Tray;

/// <summary>
/// The icons of MatDrive's tray (TRAY-02 with a sign in the dot): the mark with the state as a dot at the bottom right in a cut-out of the mark (seen on a light and a dark
/// task bar), and in the dot a sign cut out – a check (aktuell), two turning arrows (synchronisiert, <see cref="Frames"/> pictures), a pause sign (pausiert), a dash
/// (offline), an exclamation mark (Fehler), a ring without a sign (nicht angemeldet), a ring with a dot in it (Einrichtung nicht abgeschlossen). On Windows the dot has the colour of the state; a macOS template image is black
/// on transparent (the menu bar paints it light or dark), so there the sign carries the state. Drawn at run time from the one mark – no asset per state.
/// </summary>
internal static class TrayIcons
{
    public const int Size = 64;

    /// <summary>The pictures of the turning arrows.</summary>
    public const int Frames = 4;

    public static RenderTargetBitmap Draw(Bitmap mark, SyncState state, bool template, int frame = 0)
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(Size, Size), new Vector(96, 96));
        using var context = bitmap.CreateDrawingContext();
        var full = new Rect(0, 0, Size, Size);
        var center = new Point(Size * 0.74, Size * 0.74);
        var radius = Size * 0.25;
        var gap = Size * 0.07;
        var cut = new EllipseGeometry(new Rect(center.X - radius - gap, center.Y - radius - gap, (radius + gap) * 2, (radius + gap) * 2));
        using (context.PushGeometryClip(new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(full), cut)))
        {
            context.DrawImage(mark, full);
        }

        var dot = new EllipseGeometry(new Rect(center.X - radius, center.Y - radius, radius * 2, radius * 2));
        var sign = Sign(state, center, radius, frame);
        Geometry badge = sign is null ? dot : new CombinedGeometry(GeometryCombineMode.Exclude, dot, sign);
        context.DrawGeometry(new SolidColorBrush(Colour(state, template)), null, badge);
        return bitmap;
    }

    public static WindowIcon Icon(Bitmap mark, SyncState state, bool template, int frame = 0)
    {
        using var bitmap = Draw(mark, state, template, frame);
        using var stream = new MemoryStream();
        bitmap.Save(stream);
        stream.Position = 0;
        return new WindowIcon(new MemoryStream(stream.ToArray()));
    }

    /// <summary>The colour of the dot: the status tokens of light mode (the task bar is light or dark whatever the window is); a template: any opaque colour.</summary>
    private static Color Colour(SyncState state, bool template)
    {
        if (template)
        {
            return MatTheme.ToColor(MatTokens.Light.Text);
        }

        var palette = MatPalette.For(MatTheme.Options?.Accent ?? App.Accent, dark: false, MatTheme.Options?.OnAccent);
        var token = state switch
        {
            SyncState.UpToDate => "--mat-success",
            SyncState.Syncing or SyncState.Starting => "--mat-info",
            SyncState.Paused or SyncState.Offline or SyncState.SetupRequired => "--mat-warning",
            SyncState.Error => "--mat-danger",
            _ => "--mat-text-faint",
        };
        return MatTheme.ToColor(palette[token]);
    }

    /// <summary>The sign cut out of the dot (null: a plain ring for "nicht angemeldet" is the dot minus its middle).</summary>
    private static Geometry? Sign(SyncState state, Point c, double r, int frame)
    {
        var u = r / 10.0; // the dot is 20 units wide
        Geometry Path(string data) => new PathGeometry { Figures = PathFigures.Parse(data) }.WithTransform(new MatrixTransform(
            Matrix.CreateScale(u, u) * Matrix.CreateTranslation(c.X - 10 * u, c.Y - 10 * u)));
        return state switch
        {
            SyncState.UpToDate => Path("M5,10.2 L8.4,13.6 L15,7 L16.8,8.8 L8.4,17.2 L3.2,12 Z"),
            SyncState.Syncing or SyncState.Starting => Arrows(c, r, frame),
            SyncState.Paused => Path("M6.2,5.5 H9 V14.5 H6.2 Z M11,5.5 H13.8 V14.5 H11 Z"),
            SyncState.Offline => Path("M4.5,8.6 H15.5 V11.4 H4.5 Z"),
            SyncState.Error => Path("M8.6,4.2 H11.4 V11.8 H8.6 Z M8.6,13.4 H11.4 V16.2 H8.6 Z"),
            SyncState.SetupRequired => new GeometryGroup
            {
                FillRule = FillRule.EvenOdd,
                Children =
                {
                    new EllipseGeometry(new Rect(c.X - r * 0.55, c.Y - r * 0.55, r * 1.1, r * 1.1)),
                    new EllipseGeometry(new Rect(c.X - r * 0.22, c.Y - r * 0.22, r * 0.44, r * 0.44)),
                },
            },
            _ => new EllipseGeometry(new Rect(c.X - r * 0.55, c.Y - r * 0.55, r * 1.1, r * 1.1)),
        };
    }

    /// <summary>Two arrows on a circle, turned by a quarter of a half turn per picture.</summary>
    private static Geometry Arrows(Point c, double r, int frame)
    {
        var outer = r * 0.66;
        var inner = r * 0.40;
        var group = new GeometryGroup { FillRule = FillRule.NonZero };
        for (var half = 0; half < 2; half++)
        {
            var start = half * 180 + 20;
            var end = start + 125;
            group.Children.Add(Segment(c, outer, inner, start, end));
            group.Children.Add(Head(c, (outer + inner) / 2, r * 0.30, end));
        }

        group.Transform = new RotateTransform(frame % Frames * 45, c.X, c.Y);
        return group;
    }

    private static Geometry Segment(Point c, double outer, double inner, double from, double to)
    {
        var figure = new PathFigure { StartPoint = At(c, outer, from), IsClosed = true, IsFilled = true };
        figure.Segments!.Add(new ArcSegment { Point = At(c, outer, to), Size = new Size(outer, outer), SweepDirection = SweepDirection.Clockwise });
        figure.Segments.Add(new LineSegment { Point = At(c, inner, to) });
        figure.Segments.Add(new ArcSegment { Point = At(c, inner, from), Size = new Size(inner, inner), SweepDirection = SweepDirection.CounterClockwise });
        return new PathGeometry { Figures = [figure] };
    }

    private static Geometry Head(Point c, double radius, double size, double angle)
    {
        var tip = At(c, radius, angle + 32);
        var left = At(c, radius + size, angle);
        var right = At(c, radius - size, angle);
        var figure = new PathFigure { StartPoint = tip, IsClosed = true, IsFilled = true };
        figure.Segments!.Add(new LineSegment { Point = left });
        figure.Segments.Add(new LineSegment { Point = right });
        return new PathGeometry { Figures = [figure] };
    }

    private static Point At(Point c, double radius, double degrees)
    {
        var radians = degrees * Math.PI / 180;
        return new Point(c.X + radius * Math.Cos(radians), c.Y + radius * Math.Sin(radians));
    }

    private static Geometry WithTransform(this Geometry geometry, Transform transform)
    {
        geometry.Transform = transform;
        return geometry;
    }
}
