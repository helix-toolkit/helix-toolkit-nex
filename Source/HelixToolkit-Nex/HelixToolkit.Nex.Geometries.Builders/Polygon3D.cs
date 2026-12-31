namespace HelixToolkit.Nex.Geometries;

/// <summary>
/// Represents a 3D polygon.
/// </summary>
public sealed class Polygon3D
{
    /// <summary>
    /// Initializes a new instance of the <see cref = "Polygon3D" /> class.
    /// </summary>
    public Polygon3D()
    {
        this.Points = new List<Vector3>();
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Polygon3D"/> class.
    /// </summary>
    /// <param name="pts">
    /// The PTS.
    /// </param>
    public Polygon3D(IList<Vector3> pts)
    {
        this.Points = pts;
    }

    /// <summary>
    /// Gets or sets the points.
    /// </summary>
    /// <value>The points.</value>
    public IList<Vector3> Points { get; set; }

    //// http://en.wikipedia.org/wiki/Polygon_triangulation
    //// http://en.wikipedia.org/wiki/Monotone_polygon
    //// http://www.codeproject.com/KB/recipes/hgrd.aspx LGPL
    //// http://www.springerlink.com/content/g805787811vr1v9v/

    /// <summary>
    /// Flattens this polygon.
    /// </summary>
    /// <returns>
    /// The 2D polygon.
    /// </returns>
    public Polygon Flatten()
    {
        // http://forums.xna.com/forums/P/16529/86802.aspx
        // http://stackoverflow.com/questions/1023948/rotate-Normal-vector-onto-axis-plane
        var up = this.GetNormal();
        if (up == Vector3.Zero)
        {
            up = Vector3.UnitZ; // No area, any plane will do
        }
        var right = Vector3.Cross(
            up,
            Math.Abs(up.X) > Math.Abs(up.Z) ? Vector3.UnitZ : Vector3.UnitX
        );
        var backward = Vector3.Cross(right, up);
        var m = new Matrix4x4(
            backward.X,
            right.X,
            up.X,
            0,
            backward.Y,
            right.Y,
            up.Y,
            0,
            backward.Z,
            right.Z,
            up.Z,
            0,
            0,
            0,
            0,
            1
        );

        // make first point origin
        var offs = Vector3.Transform(Points[0], m);
        m.M41 = -offs.X;
        m.M42 = -offs.Y;

        var polygon = new Polygon { Points = new List<Vector2>(this.Points.Count) };
        foreach (var p in this.Points)
        {
            var pp = Vector3.Transform(p, m);
            polygon.Points.Add(new Vector2(pp.X, pp.Y));
        }

        return polygon;
    }

    /// <summary>
    /// Gets the Normal of the polygon.
    /// </summary>
    /// <returns>
    /// The Normal, or zero if the polygon has no area.
    /// </returns>
    public Vector3 GetNormal()
    {
        if (this.Points.Count < 3)
        {
            throw new InvalidOperationException(
                "At least three points required in the polygon to find a Normal."
            );
        }

        // The sum over all edges also works for concave polygons and repeated or collinear points
        var sum = Vector3.Zero;
        for (var i = 1; i + 1 < this.Points.Count; i++)
        {
            sum += Vector3.Cross(
                this.Points[i] - this.Points[0],
                this.Points[i + 1] - this.Points[0]
            );
        }

        var length = sum.Length();
        return length > 0 ? sum / length : Vector3.Zero;
    }

    /// <summary>
    /// Determines whether this polygon is planar.
    /// </summary>
    /// <returns>
    /// The is planar.
    /// </returns>
    public bool IsPlanar()
    {
        if (this.Points.Count <= 2)
        {
            return true;
        }

        var v1 = this.Points[1] - this.Points[0];
        var normal = new Vector3();
        for (var i = 2; i < this.Points.Count; i++)
        {
            Vector3 n = Vector3.Cross(v1, this.Points[i] - this.Points[0]);
            n = Vector3.Normalize(n);

            if (i == 2)
            {
                normal = n;
            }
            else
            {
                float d = Math.Abs(Vector3.Dot(n, normal) - 1);

                if (d > 1e-6f)
                {
                    return false;
                }
            }
        }

        return true;
    }
}
