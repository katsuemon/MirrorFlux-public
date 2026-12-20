namespace LayerRendering;

internal sealed class VectorMaskRasterizer(bool initiallyFilled)
{
    internal readonly record struct Point(double X, double Y)
    {
        public static Point Mid(Point a, Point b) => new((a.X + b.X) * .5, (a.Y + b.Y) * .5);
    }

    private readonly record struct Edge(Point Top, Point Bottom, int Group);
    private readonly List<Edge> edges = [];
    private readonly List<int> operations = [];
    public bool Outside => initiallyFilled && !operations.Contains(3);

    public void StartPath(int operation)
    {
        if (operation == ushort.MaxValue && operations.Count != 0) return;
        if (operation == ushort.MaxValue) operation = 1;
        if ((uint)operation > 3) throw new InvalidDataException("ベクトルマスクのパス演算が不正です。");
        operations.Add(operation);
    }

    public void Line(Point a, Point b)
    {
        if (a.Y == b.Y) return;
        edges.Add(a.Y < b.Y ? new(a, b, operations.Count - 1) : new(b, a, operations.Count - 1));
    }

    public void Cubic(Point a, Point b, Point c, Point d, int depth = 0)
    {
        if ((a == b && c == d) || depth >= 20 ||
            (Math.Abs(3*b.X - 2*a.X - d.X) <= .05 && Math.Abs(3*b.Y - 2*a.Y - d.Y) <= .05 &&
             Math.Abs(3*c.X - a.X - 2*d.X) <= .05 && Math.Abs(3*c.Y - a.Y - 2*d.Y) <= .05))
        {
            Line(a, d);
            return;
        }
        var ab = Point.Mid(a, b);
        var bc = Point.Mid(b, c);
        var cd = Point.Mid(c, d);
        var abc = Point.Mid(ab, bc);
        var bcd = Point.Mid(bc, cd);
        var mid = Point.Mid(abc, bcd);
        Cubic(a, ab, abc, mid, depth + 1);
        Cubic(mid, bcd, cd, d, depth + 1);
    }

    private bool Filled(bool[] inside)
    {
        bool fill = initiallyFilled;
        for (int i = 0; i < operations.Count; i++)
        {
            fill = operations[i] switch
            {
                0 => fill ^ inside[i],
                1 => fill || inside[i],
                2 => fill && !inside[i],
                _ => fill && inside[i]
            };
        }
        return fill;
    }

    public byte[] Rasterize(int left, int top, int width, int height, bool inverted, CancellationToken token)
    {
        const int samples = 16;
        edges.Sort((a, b) => a.Top.Y.CompareTo(b.Top.Y));
        var active = new List<Edge>();
        var crossings = new List<(double X, int Group)>();
        var inside = new bool[operations.Count];
        var coverage = new double[checked(width + 1)];
        var pixels = new byte[checked(width * height)];
        int next = 0;
        bool outside = Outside;

        void AddBoundary(double x, int sign)
        {
            double clipped = Math.Clamp(x - left, 0, width);
            int column = (int)clipped;
            if (column == width) return;
            double fraction = clipped - column;
            coverage[column] += sign * (1 - fraction);
            coverage[column + 1] += sign * fraction;
        }

        for (int row = 0; row < height; row++)
        {
            token.ThrowIfCancellationRequested();
            Array.Clear(coverage);
            for (int s = 0; s < samples; s++)
            {
                double y = top + row + (s + .5) / samples;
                for (int i = active.Count - 1; i >= 0; i--)
                    if (active[i].Bottom.Y <= y) active.RemoveAt(i);
                while (next < edges.Count && edges[next].Top.Y <= y)
                {
                    var edge = edges[next++];
                    if (edge.Bottom.Y > y) active.Add(edge);
                }
                crossings.Clear();
                foreach (var edge in active)
                {
                    double t = (y - edge.Top.Y) / (edge.Bottom.Y - edge.Top.Y);
                    crossings.Add((edge.Top.X + t * (edge.Bottom.X - edge.Top.X), edge.Group));
                }
                crossings.Sort();
                Array.Clear(inside);
                bool filled = outside;
                if (filled) coverage[0]++;
                for (int i = 0; i < crossings.Count;)
                {
                    double x = crossings[i].X;
                    do { inside[crossings[i++].Group] ^= true; }
                    while (i < crossings.Count && crossings[i].X == x);
                    bool current = Filled(inside);
                    if (filled != current) AddBoundary(x, current ? 1 : -1);
                    filled = current;
                }
            }
            double sum = 0;
            for (int x = 0; x < width; x++)
            {
                sum += coverage[x];
                int value = (int)Math.Clamp(sum * (255.0 / samples) + .5, 0, 255);
                pixels[row * width + x] = (byte)(inverted ? 255 - value : value);
            }
        }
        return pixels;
    }
}
