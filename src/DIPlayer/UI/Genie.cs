using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace DIPlayer.UI;

/// <summary>
/// A macOS-style "genie": a snapshot of a full-window surface is mapped onto a strip mesh and
/// funnelled into a small target rectangle. The bottom rows reach the target first and narrow
/// earliest, so the surface bends like liquid being poured into the dock.
/// t = 0 is the full surface, t = 1 is fully inside the target.
/// </summary>
public sealed class Genie
{
    const int Rows = 110, Columns = 10;
    readonly Viewport3D view;
    readonly MeshGeometry3D mesh = new();
    readonly ImageBrush brush = new() { Stretch = Stretch.Fill };
    readonly OrthographicCamera camera = new() { LookDirection = new Vector3D(0, 0, -1), UpDirection = new Vector3D(0, 1, 0), NearPlaneDistance = .1, FarPlaneDistance = 100 };
    readonly Point3D[] points = new Point3D[(Rows + 1) * (Columns + 1)];
    Size area;
    Rect target;

    public Genie(Viewport3D view)
    {
        this.view = view;
        var textures = new PointCollection();
        var triangles = new Int32Collection();
        for (int row = 0; row <= Rows; row++)
            for (int column = 0; column <= Columns; column++)
            {
                textures.Add(new Point(column / (double)Columns, row / (double)Rows));
                if (row == Rows || column == Columns) continue;
                int a = row * (Columns + 1) + column, b = a + 1, c = a + Columns + 1, d = c + 1;
                triangles.Add(a); triangles.Add(b); triangles.Add(c);
                triangles.Add(b); triangles.Add(d); triangles.Add(c);
            }
        mesh.TextureCoordinates = textures;
        mesh.TriangleIndices = triangles;
        var material = new DiffuseMaterial(brush);
        var group = new Model3DGroup();
        group.Children.Add(new AmbientLight(Colors.White));
        group.Children.Add(new GeometryModel3D(mesh, material) { BackMaterial = material });
        view.Camera = camera;
        view.Children.Clear();
        view.Children.Add(new ModelVisual3D { Content = group });
    }

    public bool Visible => view.Visibility == Visibility.Visible;

    public void Show(ImageSource image, Size area, Rect target, double t)
    {
        this.area = area;
        this.target = target;
        brush.ImageSource = image;
        // Screen pixels map 1:1 onto the X/-Y plane.
        camera.Position = new Point3D(area.Width / 2, -area.Height / 2, 10);
        camera.Width = area.Width;
        Update(t);
        view.Visibility = Visibility.Visible;
    }

    public void Hide()
    {
        view.Visibility = Visibility.Collapsed;
        brush.ImageSource = null;
    }

    static double Clamp01(double value) => Math.Clamp(value, 0, 1);
    static double Smooth(double x) { x = Clamp01(x); return x * x * (3 - 2 * x); }
    static double EaseInOut(double x) { x = Clamp01(x); return x < .5 ? 4 * x * x * x : 1 - Math.Pow(-2 * x + 2, 3) / 2; }

    public void Update(double t)
    {
        t = Clamp01(t);
        double width = area.Width, height = area.Height;
        double targetTop = target.Top, targetHeight = Math.Max(2, target.Height);
        // Phase one bends the sides in, phase two slides everything down into the target.
        double bend = Smooth(t / .45);
        for (int row = 0; row <= Rows; row++)
        {
            double v = row / (double)Rows;
            // Lower rows set off sooner, so the surface pours from the bottom.
            double travel = EaseInOut((t - (1 - v) * .38) / .62);
            double startY = v * height;
            double endY = targetTop + v * targetHeight;
            double y = startY + (endY - startY) * travel;
            // The closer a row is to the target (vertically), the narrower it gets.
            double depth = Clamp01(y / Math.Max(1, targetTop));
            double squeeze = Math.Max(travel, bend * Math.Pow(depth, 2.2));
            double left = target.Left * squeeze;
            double right = width + (target.Right - width) * squeeze;
            for (int column = 0; column <= Columns; column++)
                points[row * (Columns + 1) + column] = new Point3D(left + (right - left) * column / Columns, -y, 0);
        }
        mesh.Positions = new Point3DCollection(points);
    }
}
