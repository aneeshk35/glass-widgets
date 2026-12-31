namespace GlassWidgets;

/// <summary>How Clean Up lines widgets up.</summary>
public enum Arrangement
{
    /// <summary>Each widget goes to the free spot nearest where it is.</summary>
    Nearest,
    /// <summary>One balanced block in the middle of the screen.</summary>
    Centered,
    Left,
    Right,
}

public readonly record struct Box(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public bool Meets(Box o) => X < o.Right && o.X < Right && Y < o.Bottom && o.Y < Bottom;
    public double Overlap(Box o) => Math.Max(0, Math.Min(Right, o.Right) - Math.Max(X, o.X)) * Math.Max(0, Math.Min(Bottom, o.Bottom) - Math.Max(Y, o.Y));
}

/// <summary>
/// The invisible grid on one screen. Cells are one small widget; a medium one takes two across. The grid sits in
/// the middle of the screen, so the margins match on both sides. y grows downward.
/// </summary>
public sealed class DesktopGrid
{
    public const double Unit = 164, Gap = 30, Step = Unit + Gap;

    public readonly record struct Cell(int Column, int Row);
    public sealed record Item(string Id, int Columns, Box Frame);

    public int Columns { get; }
    public int Rows { get; }
    private readonly double _left, _top;

    /// <summary>`visible` is the screen without the taskbar.</summary>
    public DesktopGrid(Box visible, double margin = 16)
    {
        double w = visible.Width - margin * 2, h = visible.Height - margin * 2;
        Columns = Math.Max(1, (int)((w + Gap) / Step));
        Rows = Math.Max(1, (int)((h + Gap) / Step));
        _left = Math.Round(visible.X + visible.Width / 2 - (Columns * Step - Gap) / 2);
        _top = Math.Round(visible.Y + visible.Height / 2 - (Rows * Step - Gap) / 2);
    }

    public Box Frame(Cell c, int span) => new(_left + c.Column * Step, _top + c.Row * Step, span * Step - Gap, Unit);

    public static IEnumerable<Cell> Covered(Cell c, int span) => Enumerable.Range(0, span).Select(i => new Cell(c.Column + i, c.Row));

    private bool Fits(Cell c, int span, HashSet<Cell> taken) =>
        c.Column >= 0 && c.Row >= 0 && c.Row < Rows && c.Column + span <= Columns && Covered(c, span).All(x => !taken.Contains(x));

    private IEnumerable<Cell> All() => Enumerable.Range(0, Rows).SelectMany(r => Enumerable.Range(0, Columns).Select(c => new Cell(c, r)));

    /// <summary>Cells that frames already cover, even partly.</summary>
    public HashSet<Cell> TakenBy(IEnumerable<Box> frames)
    {
        var list = frames.ToList();
        return All().Where(c => list.Any(f => f.Meets(Frame(c, 1)))).ToHashSet();
    }

    /// <summary>
    /// For a full screen: a little off the top right corner, and never right on top of another. Not compared exactly:
    /// Windows rounds places to whole pixels, so with scaling a widget isn't quite where it was put.
    /// </summary>
    public static Box Staggered(Box visible, double width, double height, IReadOnlyCollection<Box> others)
    {
        Box Corner(int i) => new(visible.Right - width - 24 - i % 12 * 28 - i / 12 * 9, visible.Y + 24 + i % 12 * 28, width, height);
        return Enumerable.Range(0, 100).Select(Corner).FirstOrDefault(c => !others.Any(o => Math.Abs(o.X - c.X) < 4 && Math.Abs(o.Y - c.Y) < 4), Corner(0));
    }

    /// <summary>The free spot closest to `frame`, or null when the screen is full.</summary>
    public Cell? Nearest(Box frame, int span, HashSet<Cell> taken)
    {
        (Cell Cell, double Distance)? best = null;
        foreach (var c in All())
        {
            if (!Fits(c, span, taken)) continue;
            var f = Frame(c, span);
            var d = Math.Pow(f.X - frame.X, 2) + Math.Pow(f.Y - frame.Y, 2);
            if (best == null || d < best.Value.Distance - 0.5) best = (c, d);
        }
        return best?.Cell;
    }

    /// <summary>The first free spot, from the top of the side `side` names.</summary>
    public Cell? FirstFree(int span, HashSet<Cell> taken, Arrangement side = Arrangement.Right)
    {
        var starts = Enumerable.Range(0, Math.Max(0, Columns - span) + 1);
        foreach (var c in side == Arrangement.Left ? starts : starts.Reverse())
            for (var r = 0; r < Rows; r++)
                if (Fits(new Cell(c, r), span, taken)) return new Cell(c, r);
        return null;
    }

    /// <summary>Where every item goes. Items there's no room for are left out.</summary>
    public Dictionary<string, Cell> Place(IReadOnlyList<Item> items, Arrangement how, HashSet<Cell>? already = null)
    {
        var taken = new HashSet<Cell>(already ?? []);
        var result = new Dictionary<string, Cell>();
        void Put(Item item, Cell cell) { result[item.Id] = cell; taken.UnionWith(Covered(cell, item.Columns)); }

        if (how == Arrangement.Nearest)
        {
            double Off(Item i) => Nearest(i.Frame, i.Columns, []) is { } c ? Math.Abs(Frame(c, i.Columns).X - i.Frame.X) + Math.Abs(Frame(c, i.Columns).Y - i.Frame.Y) : 0;
            // Wide ones first (they're harder to fit), then whichever is already closest to its spot.
            foreach (var item in items.OrderByDescending(i => i.Columns).ThenBy(Off).ToList())
                if (Nearest(item.Frame, item.Columns, taken) is { } cell) Put(item, cell);
        }
        else if (how is Arrangement.Left or Arrangement.Right)
        {
            // Columns two cells wide; small widgets pair up, so there are no holes in the middle.
            var bricks = new List<List<Item>>();
            List<Item>? single = null;
            foreach (var item in items)
            {
                if (item.Columns >= 2) bricks.Add([item]);
                else if (single != null) { single.Add(item); single = null; }
                else bricks.Add(single = [item]);
            }
            if (single != null) { bricks.Remove(single); bricks.Add(single); }      // one left on its own goes last
            var i = 0;
            for (var band = 0; band < Columns / 2 && i < bricks.Count; band++)
            {
                var c = how == Arrangement.Left ? band * 2 : Columns - 2 - band * 2;
                for (var r = 0; r < Rows && i < bricks.Count; r++)
                {
                    Cell a = new(c, r), b = new(c + 1, r);
                    if (taken.Contains(a) || taken.Contains(b)) continue;
                    var brick = bricks[i++];
                    if (brick.Count == 1 && brick[0].Columns == 1) Put(brick[0], how == Arrangement.Left ? a : b);
                    else for (var k = 0; k < brick.Count; k++) Put(brick[k], k == 0 ? a : b);
                }
            }
            foreach (var item in bricks.Skip(i).SelectMany(b => b))
                if (FirstFree(item.Columns, taken, how) is { } cell) Put(item, cell);
        }
        else if (taken.Count == 0 && BalancedRows(items) is { } lines)
        {
            var first = (Rows - lines.Count) / 2;
            for (var r = 0; r < lines.Count; r++)
            {
                var c = (Columns - lines[r].Sum(i => i.Columns)) / 2;
                foreach (var item in lines[r]) { Put(item, new Cell(c, first + r)); c += item.Columns; }
            }
        }
        else
        {
            var middle = Frame(new Cell(Columns / 2, Rows / 2), 1);
            foreach (var item in items.OrderByDescending(i => i.Columns).ToList())
                if (Nearest(middle, item.Columns, taken) is { } cell) Put(item, cell);
        }
        return result;
    }

    /// <summary>
    /// Splits items into rows that are each centered on the grid: every row's width is odd when the screen has an odd
    /// number of columns, and even when it's even, so no row sits half a cell off. Of the ways that work, picks the
    /// one closest to a neat wide rectangle.
    /// </summary>
    private List<List<Item>>? BalancedRows(IReadOnlyList<Item> items)
    {
        var cells = items.Sum(i => i.Columns);
        if (cells == 0 || cells > Columns * Rows) return null;
        List<Item> wide = items.Where(i => i.Columns == 2).ToList(), small = items.Where(i => i.Columns == 1).ToList();
        var odd = Columns % 2 == 1;
        (List<List<Item>> Rows, double Score)? best = null;
        for (var count = 1; count <= Rows; count++)
        {
            var widths = Enumerable.Repeat(odd ? 1 : 2, count).ToArray();
            var rest = cells - widths.Sum();
            var shorter = !odd && cells % 2 == 1;       // one row has to be a cell short
            if (shorter) rest++;
            if (rest < 0 || rest % 2 != 0) continue;
            for (var i = 0; rest > 0 && widths.Any(w => w + 2 <= Columns); i++)
                if (widths[i % count] + 2 <= Columns) { widths[i % count] += 2; rest -= 2; }
            if (rest != 0) continue;
            if (shorter) widths[count - 1]--;
            // Every odd row needs a small widget of its own.
            if (small.Count < widths.Count(w => w % 2 == 1)) continue;
            var wides = new Queue<Item>(wide);
            var smalls = new Queue<Item>(small);
            var lines = new List<List<Item>>();
            for (var r = 0; r < count; r++)
            {
                var left = widths[r];
                var line = new List<Item>();
                // Spread the wide ones over the rows still to come.
                var share = (int)Math.Ceiling(wides.Count / (double)(count - r));
                while (line.Count < share && left >= 2 && wides.Count > 0) { line.Add(wides.Dequeue()); left -= 2; }
                var owed = widths.Skip(r + 1).Count(w => w % 2 == 1);
                while (left > 0 && smalls.Count > owed) { line.Add(smalls.Dequeue()); left--; }
                while (left >= 2 && wides.Count > 0) { line.Add(wides.Dequeue()); left -= 2; }
                if (left != 0) break;
                // Alternate which side the wide ones sit on, so the seams don't line up like a wall.
                if (r % 2 == 1) line.Reverse();
                lines.Add(line);
            }
            if (lines.Count != count || wides.Count > 0 || smalls.Count > 0) continue;
            double longest = widths.Max(), uneven = widths.Max() - widths.Min();
            var score = Math.Abs(Math.Log(longest / count / 1.6)) + uneven * 0.35;
            if (best == null || score < best.Value.Score) best = (lines, score);
        }
        return best?.Rows;
    }
}

/// <summary>Every arrangement for many widget mixes and screens.</summary>
internal sealed class DesktopGridSelfTest : SelfTest
{
    public override Task Run()
    {
        Box[] screens = [new(0, 0, 1920, 1032), new(0, 0, 1536, 816), new(-2560, 200, 2560, 1392), new(0, 0, 1280, 672), new(0, 0, 500, 400)];
        var random = new Random(7);
        foreach (var scale in new[] { 1, 1.25, 1.5, 1.75 })
        {
            var placed = new List<Box>();
            for (var i = 0; i < 40; i++)
            {
                var b = DesktopGrid.Staggered(new(0, 0, 1920 / scale, 1032 / scale), i % 2 == 0 ? 164 : 358, 164, placed);
                // Where it ends up once Windows has rounded its window, which starts 22 further out.
                double Real(double v) => Math.Round((v - 22) * scale) / scale + 22;
                b = b with { X = Real(b.X), Y = Real(b.Y) };
                Check(!placed.Any(o => Math.Abs(o.X - b.X) < 3 && Math.Abs(o.Y - b.Y) < 3), $"a full screen at {scale} hides one widget behind another");
                placed.Add(b);
            }
        }
        foreach (var screen in screens)
        {
            var grid = new DesktopGrid(screen);
            Box l = grid.Frame(new(0, 0), 1), r = grid.Frame(new(grid.Columns - 1, grid.Rows - 1), 1);
            Check(Math.Abs(l.X - screen.X - (screen.Right - r.Right)) <= 2, $"side margins differ on {screen}");
            Check(l.X >= screen.X && l.Y >= screen.Y && r.Right <= screen.Right && r.Bottom <= screen.Bottom, $"grid leaves the screen {screen}");
            for (var smalls = 0; smalls <= 12; smalls++)
                for (var wides = 0; wides <= 9; wides++)
                {
                    if (smalls + wides == 0) continue;
                    var items = Enumerable.Range(0, smalls + wides).Select(i => new DesktopGrid.Item($"{i}", i < smalls ? 1 : 2,
                        new Box(screen.X + random.Next((int)screen.Width), screen.Y + random.Next((int)screen.Height), i < smalls ? 164 : 358, 164))).ToList();
                    foreach (var how in Enum.GetValues<Arrangement>())
                    {
                        var placed = grid.Place(items, how);
                        var used = new HashSet<DesktopGrid.Cell>();
                        foreach (var item in items.Where(i => placed.ContainsKey(i.Id)))
                            foreach (var c in DesktopGrid.Covered(placed[item.Id], item.Columns))
                                Check(used.Add(c) && c.Column < grid.Columns && c.Row < grid.Rows && c is { Column: >= 0, Row: >= 0 }, $"{how} overlaps or leaves the grid: {smalls} small, {wides} wide");
                        // Half-full screens always have room for everything.
                        if (grid.Columns >= 2 && (smalls + 2 * wides) * 2 <= grid.Columns / 2 * 2 * grid.Rows) Equal(placed.Count, items.Count, $"{how} left some out");
                        if (how != Arrangement.Nearest) continue;
                        // Cleaning up a clean desktop moves nothing.
                        var settled = items.Where(i => placed.ContainsKey(i.Id)).Select(i => i with { Frame = grid.Frame(placed[i.Id], i.Columns) }).ToList();
                        var again = grid.Place(settled, how);
                        Check(settled.All(i => again[i.Id] == placed[i.Id]), "nearest isn't stable");
                    }
                }
        }
        return Task.CompletedTask;
    }
}
