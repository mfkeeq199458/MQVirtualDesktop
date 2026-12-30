using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Image = System.Windows.Controls.Image;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace MQVirtualDesktop;

// 只变换本地只读图像。指针和底图一起缩放，不改变采集尺寸及远端输入坐标。
internal sealed class PreviewZoom
{
    readonly Grid viewport;
    readonly Image image;
    readonly TextBlock indicator;
    readonly MatrixTransform transform = new();
    Point? drag;
    // 平移量按自适应图像宽高归一化，布局中间帧的裁剪不改变原观察中心。
    internal readonly record struct Position(double Scale, double X, double Y);
    internal Position Current { get; private set; } = new(1, 0, 0);

    internal PreviewZoom(Grid viewport, Image image, TextBlock indicator, Action toggle)
    {
        this.viewport = viewport;
        this.image = image;
        this.indicator = indicator;
        image.RenderTransformOrigin = new Point(.5, .5);
        image.RenderTransform = transform;
        viewport.MouseWheel += Wheel;
        viewport.MouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2)
            {
                e.Handled = true;
                toggle();
            }
            else if (e.ChangedButton == MouseButton.Middle && transform.Matrix.M11 > 1 && viewport.CaptureMouse())
            {
                drag = e.GetPosition(viewport);
                viewport.Cursor = System.Windows.Input.Cursors.SizeAll;
                e.Handled = true;
            }
        };
        viewport.MouseMove += (_, e) =>
        {
            if (drag is not Point from) return;
            if (e.MiddleButton != MouseButtonState.Pressed) { EndDrag(); return; }
            var to = e.GetPosition(viewport);
            var matrix = transform.Matrix;
            matrix.Translate(to.X - from.X, to.Y - from.Y);
            Apply(matrix);
            drag = to;
            e.Handled = true;
        };
        viewport.MouseUp += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle && drag != null) { EndDrag(); e.Handled = true; }
        };
        viewport.LostMouseCapture += (_, _) => EndDrag();
        viewport.SizeChanged += (_, _) => Restore(Current);
        image.SizeChanged += (_, _) => Restore(Current);
    }

    void EndDrag()
    {
        drag = null;
        viewport.Cursor = null;
        if (viewport.IsMouseCaptured) viewport.ReleaseMouseCapture();
    }

    internal void Reset()
    {
        Restore(new(1, 0, 0));
    }

    internal void Restore(Position position)
    {
        EndDrag();
        Current = position;
        Render(Fit(position, image.RenderSize, viewport.RenderSize));
    }

    internal static Matrix Fit(Position position, Size content, Size bounds)
    {
        return Constrain(new Matrix(position.Scale, 0, 0, position.Scale,
            position.X * content.Width, position.Y * content.Height), content, bounds);
    }

    void Wheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || image.Source == null || e.Delta == 0) return;
        e.Handled = true;
        var at = e.GetPosition(viewport);
        var next = ZoomAt(transform.Matrix, at - new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2), e.Delta);
        if (next.M11 <= 1) Reset();
        else Apply(next);
    }

    internal static Matrix ZoomAt(Matrix current, System.Windows.Vector offset, int delta)
    {
        double scale = Math.Clamp(current.M11 * Math.Pow(1.2, delta / 120.0), 1, 8);
        if (scale <= 1.000001) return Matrix.Identity;
        double ratio = scale / current.M11;
        return new(scale, 0, 0, scale, offset.X + (current.OffsetX - offset.X) * ratio,
            offset.Y + (current.OffsetY - offset.Y) * ratio);
    }

    internal static Matrix Constrain(Matrix matrix, Size content, Size bounds)
    {
        double x = Math.Max(0, (content.Width * matrix.M11 - bounds.Width) / 2);
        double y = Math.Max(0, (content.Height * matrix.M22 - bounds.Height) / 2);
        matrix.OffsetX = Math.Clamp(matrix.OffsetX, -x, x);
        matrix.OffsetY = Math.Clamp(matrix.OffsetY, -y, y);
        return matrix;
    }

    void Apply(Matrix matrix)
    {
        var size = image.RenderSize;
        if (size.Width <= 0 || size.Height <= 0) return;
        matrix = Constrain(matrix, size, viewport.RenderSize);
        Current = new(matrix.M11, matrix.OffsetX / size.Width, matrix.OffsetY / size.Height);
        Render(matrix);
    }

    void Render(Matrix matrix)
    {
        transform.Matrix = matrix;
        indicator.Visibility = matrix.M11 > 1 ? Visibility.Visible : Visibility.Collapsed;
        indicator.Text = $"{matrix.M11 * 100:0}%";
    }
}
