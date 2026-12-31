namespace GlassWidgets.Features.Day;

/// <summary>Several named countdowns. Each counts to an end time, so sleep and restarts don't matter.</summary>
public sealed class MultiTimerStore : WidgetStore
{
    public sealed record Item
    {
        public Guid Id { get; init; } = Guid.NewGuid();
        public string Name { get; init; } = "";
        public double Length { get; init; }
        /// <summary>Set while it runs.</summary>
        public DateTime? End { get; init; }
        /// <summary>Seconds left while paused.</summary>
        public double? Left { get; init; }
        public DateTime? Finished { get; init; }

        [System.Text.Json.Serialization.JsonIgnore]
        public string Title => Name.Length == 0 ? TimerText.Describe((int)Length) : Name;
        public double SecondsLeft(DateTime now) => End is { } e ? Math.Max(0, (e - now).TotalSeconds) : Left ?? 0;
    }

    public enum Added { Yes, NoLength, Full }

    public const int Most = 50;

    public List<Item> Items { get; private set; } = [];
    public bool Sound { get; private set; } = true;
    /// <summary>The gallery's picture stands still at this moment.</summary>
    public DateTime? Still { get; }

    private readonly DayAlarm _alarm;
    private DateTime _since = DateTime.UtcNow;

    public MultiTimerStore(bool sample) : base(sample, "multiTimer")
    {
        _alarm = new DayAlarm(CatchUp);
        if (sample)
        {
            var now = DateTime.UtcNow;
            Still = now;
            Items = [new() { Name = "Tea", Length = 240, End = now.AddSeconds(163) }, new() { Name = "Laundry", Length = 2700, End = now.AddSeconds(1504) },
                new() { Name = "Deploy window", Length = 4800, Left = 3125 }];
            return;
        }
        Items = Load<List<Item>>("items", []);
        Sound = Load("sound", true);
    }

    public bool Running => Items.Any(i => i.End != null);
    public override TimeSpan Interval => Never;
    public override bool RunsWhenCovered => Running;
    public override TimeSpan GlanceInterval => NextTick ?? TimeSpan.FromSeconds(30);
    /// <summary>When a countdown on show changes next, or null while none runs.</summary>
    public TimeSpan? NextTick => Still == null && Items.Min(i => i.End) is { } end ? DayCountdown.ToNext(end, DateTime.UtcNow) : null;

    protected override void ActiveChanged(bool active)
    {
        DaySystem.ClockChanged -= CatchUp;
        if (!active) { _alarm.Set(null); return; }
        _since = DateTime.UtcNow;
        DaySystem.Watch();
        DaySystem.ClockChanged += CatchUp;
        CatchUp();
    }

    /// <summary>Adds a timer from typed text.</summary>
    public Added Add(string text)
    {
        if (IsSample || TimerText.Parse(text) is not { } t) return Added.NoLength;
        if (Items.Count >= Most) return Added.Full;
        Change([.. Items, new Item { Name = t.Name, Length = t.Seconds, End = DateTime.UtcNow.AddSeconds(t.Seconds) }]);
        return Added.Yes;
    }

    public void PauseOrResume(Guid id) => Edit(id, i => i.End is { } end ? i with { Left = Math.Max(1, (end - DateTime.UtcNow).TotalSeconds), End = null }
        : i.Left is { } left ? i with { End = DateTime.UtcNow.AddSeconds(left), Left = null } : i);
    public void Restart(Guid id) => Edit(id, i => i with { Finished = null, Left = null, End = DateTime.UtcNow.AddSeconds(i.Length) });
    public void Remove(Guid id) => Change([.. Items.Where(i => i.Id != id)]);
    public void SetSound(bool on) { Save("sound", on); Publish(() => Sound = on); }

    private void Edit(Guid id, Func<Item, Item> work) => Change([.. Items.Select(i => i.Id == id ? work(i) : i)]);

    private void Change(List<Item> items)
    {
        if (IsSample) return;
        items = Sorted(items);
        if (!items.SequenceEqual(Items)) { Save("items", items); Publish(() => Items = items); }
        Arm();
        UpdateActive();
    }

    /// <summary>One wake-up, for whichever ends next.</summary>
    private void Arm() => _alarm.Set(Active ? Items.Min(i => i.End) : null);

    private void CatchUp()
    {
        var now = DateTime.UtcNow;
        var (items, done) = Settle(Items, now);
        if (done.Count == 0) { Arm(); return; }
        Change(items);
        var fresh = done.Where(d => DaySystem.IsFresh(d.Finished!.Value, now, _since)).ToList();
        if (fresh.Count > 0) DaySystem.Announce("Timers", Message(fresh), Sound);
    }

    /// <summary>Without the names people type, since a message can show on the lock screen.</summary>
    public static string Message(List<Item> done) => done.Count == 1 ? $"Your {TimerText.Describe((int)done[0].Length)} timer is done" : $"{done.Count} timers are done";

    /// <summary>Marks what has run out, and says which did just now.</summary>
    public static (List<Item> Items, List<Item> Done) Settle(List<Item> items, DateTime now)
    {
        var all = items.Select(i => i.End <= now ? i with { End = null, Finished = i.End } : i).ToList();
        return (all, [.. all.Where((a, i) => a.Finished != null && items[i].Finished == null)]);
    }

    /// <summary>Finished ones on top until they're cleared, then the next to finish, then paused ones.</summary>
    public static List<Item> Sorted(List<Item> items) =>
        [.. items.OrderBy(i => i.Finished != null ? 0 : i.End != null ? 1 : 2).ThenBy(i => i.Finished is { } f ? -f.Ticks : i.End is { } e ? e.Ticks : i.Left ?? 0)];

    /// <summary>The ones with room in the widget. Finished ones come first, but leave two lines for what's still going.</summary>
    public static List<Item> Shown(List<Item> items, int most)
    {
        var going = items.Where(i => i.Finished == null).ToList();
        return [.. items.Where(i => i.Finished != null).Take(Math.Max(most - going.Count, most - 2)).Concat(going).Take(most)];
    }

    public static string DoneText(Item i, DateTime now) => i.Finished is { } at && (now - at).TotalSeconds >= 60 ? $"Done {DateText.Short(at, now)} ago" : "Done";

    public override Glance Glance(DateTime now)
    {
        if (Items.Find(i => i.Finished != null) is { } done) return new("", $"{DayText.Short(done.Title, 18)} is done", Art: new Art.Icon("bell"), Alert: true);
        if (Items.Count == 0) return new("", "no timers", Art: new Art.Icon("stopwatch"));
        var next = Items[0];
        var left = next.SecondsLeft(Still ?? now);
        var title = DayText.Short(next.Title, 18);
        return new(DayCountdown.Text(left), next.End == null ? $"{title}, paused" : Items.Count > 1 ? $"{title}, +{Items.Count - 1} more" : title,
            Art: new Art.Ring(next.Length > 0 ? left / next.Length : 0));
    }
}
