using System.Text;

namespace GlassWidgets.Features.Day;

/// <summary>One time an event takes place. UTC, except that an all-day one starts at midnight where you are.</summary>
public sealed record IcsEvent(string Uid, string Title, DateTime Start, DateTime End, bool AllDay, int People, MeetingLink? Link);

/// <summary>
/// A calendar file (iCalendar, RFC 5545), as Google, Outlook, iCloud and others publish it. Keeps only what can matter
/// around the time it's read: a busy calendar holds many thousands of events, nearly all of them long over.
/// </summary>
public sealed class IcsCalendar
{
    private const int MostEvents = 20_000, MostLine = 64 << 10, MostDates = 5000;

    /// <summary>What the calendar calls itself, or null. In a Google calendar it's often the owner's address.</summary>
    public string? Name { get; private set; }
    /// <summary>Repeating events left out because their rule is one this can't work out, or takes far too much work.</summary>
    public int Unreadable { get; private set; }

    private readonly DateTime _from, _to;
    private readonly HashSet<string> _owners;
    private readonly List<Entry> _entries = [];
    private readonly Dictionary<string, IcsZone> _written = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IcsZone> _zones = new(StringComparer.OrdinalIgnoreCase);
    private readonly IcsBudget _zoneWork = new(1_000_000);
    /// <summary>Where `_zones` was filled: a zone nobody knows is taken for that one.</summary>
    private TimeZoneInfo? _home;
    private bool _cutShort;

    private sealed class Entry
    {
        public string Uid = "", Title = "";
        public int Sequence, People;
        public IcsTime? Start, End, Replaces;
        public TimeSpan? Duration;
        public string? RuleText;
        public IcsRule? Rule;
        public List<IcsTime> Except = [];
        public List<(IcsTime Start, IcsTime? End, TimeSpan? Duration)> Extra = [];
        public bool Cancelled, Declined;
        public MeetingLink? Link;
        // Only while it's read
        public string? Location, Notes, Html;
        public List<string> Links = [];

        public bool Off => Cancelled || Declined;
    }

    private IcsCalendar(DateTime from, DateTime to, IEnumerable<string> owners) { (_from, _to) = (from, to); _owners = new(owners, StringComparer.OrdinalIgnoreCase); }

    /// <summary>
    /// Reads a file for use between two times (UTC). `owners` are the addresses that mean you, to know what you declined.
    /// Null when it isn't a calendar.
    /// </summary>
    public static IcsCalendar? Read(byte[] data, DateTime from, DateTime to, params string[] owners)
    {
        var c = new IcsCalendar(from, to, owners);
        return c.Parse(data) ? c : null;
    }

    // ---- Lines

    /// <summary>
    /// The file's lines with folded ones put back together. Joined as bytes, because some programs fold in the middle of
    /// a letter. What's past a sensible length (a picture inside the file, say) is dropped.
    /// </summary>
    private static IEnumerable<string> Lines(byte[] data)
    {
        var line = new byte[MostLine];
        var n = 0;
        var i = data is [0xEF, 0xBB, 0xBF, ..] ? 3 : 0;
        while (i < data.Length)
        {
            var b = data[i];
            if (b is not ((byte)'\r' or (byte)'\n')) { if (n < line.Length) line[n++] = b; i++; continue; }
            i += b == '\r' && i + 1 < data.Length && data[i + 1] == '\n' ? 2 : 1;
            if (i < data.Length && data[i] is (byte)' ' or (byte)'\t') { i++; continue; }
            if (n > 0) yield return Encoding.UTF8.GetString(line, 0, n);
            n = 0;
        }
        if (n > 0) yield return Encoding.UTF8.GetString(line, 0, n);
    }

    /// <summary>NAME;PARAM=VALUE;PARAM="QUOTED:VALUE":the rest</summary>
    private readonly struct Line
    {
        public readonly string Name = "", Value = "";
        private readonly List<(string Key, string Value)>? _parameters;

        public Line(string text)
        {
            var quoted = false;
            int from = 0, colon = -1;
            var parts = new List<string>(4);
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '"') quoted = !quoted;
                else if (!quoted && c is ';' or ':')
                {
                    parts.Add(text[from..i]);
                    from = i + 1;
                    if (c == ':') { colon = i; break; }
                }
            }
            if (colon < 0) return;
            Name = parts[0].Trim().ToUpperInvariant();
            Value = text[(colon + 1)..];
            foreach (var p in parts.Skip(1))
                if (p.IndexOf('=') is var cut and > 0) (_parameters ??= []).Add((p[..cut].Trim().ToUpperInvariant(), p[(cut + 1)..].Trim().Trim('"')));
        }

        public string? this[string key] { get { foreach (var (k, v) in _parameters ?? []) if (k == key) return v; return null; } }
    }

    /// <summary>\n, \, \; and \\ as they were meant.</summary>
    public static string Unescape(string s)
    {
        if (!s.Contains('\\')) return s;
        var b = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\' || i + 1 == s.Length) { b.Append(s[i]); continue; }
            b.Append(s[++i] is 'n' or 'N' ? '\n' : s[i]);
        }
        return b.ToString();
    }

    // ---- Reading

    private bool Parse(byte[] data)
    {
        var inside = new Stack<string>();
        var isCalendar = false;
        Entry? entry = null;
        IcsZone? zone = null;
        IcsZone.Change? change = null;
        foreach (var text in Lines(data))
        {
            var line = new Line(text);
            if (!isCalendar)
            {
                // A sign-in page or a picture instead of a calendar.
                if (line.Name != "BEGIN" || !line.Value.Trim().Equals("VCALENDAR", StringComparison.OrdinalIgnoreCase)) return false;
                isCalendar = true;
            }
            if (line.Name == "BEGIN")
            {
                var kind = line.Value.Trim().ToUpperInvariant();
                // An event that never ended is dropped rather than mixed with the next.
                if (kind is "VEVENT" or "VTIMEZONE" or "VCALENDAR") while (inside.Count > 0 && inside.Peek() != "VCALENDAR") inside.Pop();
                if (inside.Count < 20) inside.Push(kind);
                if (kind == "VEVENT") entry = new Entry();
                else if (kind == "VTIMEZONE") (zone, change) = (new IcsZone { Work = _zoneWork }, null);
                else if (kind is "STANDARD" or "DAYLIGHT") change = new IcsZone.Change();
                continue;
            }
            if (line.Name == "END")
            {
                var kind = line.Value.Trim().ToUpperInvariant();
                if (inside.Count == 0 || inside.Peek() != kind) continue;
                inside.Pop();
                if (kind == "VEVENT" && entry != null) { Keep(entry); entry = null; }
                else if (kind == "VTIMEZONE" && zone is { Id.Length: > 0, Changes.Count: > 0 }) { _written[zone.Id] = zone; zone = null; }
                else if (kind is "STANDARD" or "DAYLIGHT" && zone != null && change is { IsComplete: true } && zone.Changes.Count < 200) zone.Changes.Add(change);
                continue;
            }
            switch (inside.TryPeek(out var now) ? now : "")
            {
                // An event's own fields only: an alarm inside it has a DURATION and a DESCRIPTION too.
                case "VEVENT" when entry != null: Field(entry, line); break;
                case "VCALENDAR" when line.Name == "X-WR-CALNAME":
                    Name = Unescape(line.Value).Trim();
                    if (Name.Contains('@')) _owners.Add(Name);
                    break;
                case "VTIMEZONE" when zone != null && line.Name == "TZID": zone.Id = line.Value.Trim(); break;
                case "STANDARD" or "DAYLIGHT" when change != null: change.Field(line.Name, line.Value); break;
            }
        }
        return isCalendar;
    }

    private void Field(Entry e, Line l)
    {
        switch (l.Name)
        {
            case "UID": e.Uid = l.Value.Trim(); break;
            case "SEQUENCE": e.Sequence = int.TryParse(l.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 0; break;
            case "SUMMARY": e.Title = Unescape(l.Value).ReplaceLineEndings(" ").Trim(); break;
            case "DTSTART": e.Start = IcsTime.Parse(l.Value, l["TZID"]); break;
            case "DTEND": e.End = IcsTime.Parse(l.Value, l["TZID"]); break;
            case "DURATION": e.Duration = IcsTime.Duration(l.Value); break;
            case "RECURRENCE-ID": e.Replaces = IcsTime.Parse(l.Value, l["TZID"]); break;
            case "RRULE": e.RuleText = l.Value; break;
            case "EXDATE":
                foreach (var part in l.Value.Split(',')) if (e.Except.Count < MostDates && IcsTime.Parse(part, l["TZID"]) is { } t) e.Except.Add(t);
                break;
            case "RDATE":
                foreach (var part in l.Value.Split(','))
                {
                    var ends = part.Split('/');
                    if (e.Extra.Count >= MostDates || IcsTime.Parse(ends[0], l["TZID"]) is not { } t) continue;
                    e.Extra.Add((t, ends.Length > 1 ? IcsTime.Parse(ends[1], l["TZID"]) : null, ends.Length > 1 ? IcsTime.Duration(ends[1]) : null));
                }
                break;
            case "STATUS": e.Cancelled = l.Value.Trim().Equals("CANCELLED", StringComparison.OrdinalIgnoreCase); break;
            case "ATTENDEE":
                if (l["CUTYPE"]?.ToUpperInvariant() is not ("ROOM" or "RESOURCE")) e.People++;
                if (l["PARTSTAT"]?.Equals("DECLINED", StringComparison.OrdinalIgnoreCase) == true && (_owners.Contains(Address(l.Value)) || (l["EMAIL"] is { } mail && _owners.Contains(mail)))) e.Declined = true;
                break;
            case "LOCATION": e.Location = Unescape(l.Value); break;
            case "DESCRIPTION": e.Notes = Unescape(l.Value); break;
            // The notes again as HTML, sometimes with the link only there.
            case "X-ALT-DESC": e.Html = Unescape(l.Value); break;
            case "URL" or "CONFERENCE" or "X-GOOGLE-CONFERENCE" or "X-MICROSOFT-SKYPETEAMSMEETINGURL" or "X-MICROSOFT-ONLINEMEETINGEXTERNALLINK":
                if (e.Links.Count < 10) e.Links.Add(l.Value.Trim());
                break;
        }
    }

    private static string Address(string value)
    {
        value = value.Trim();
        return value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? value[7..] : value;
    }

    /// <summary>Keeps an event if any of it can fall in the time asked about. Zones aren't known yet, so by a day and a bit more.</summary>
    private void Keep(Entry e)
    {
        if (e.Start is not { } start || _entries.Count >= MostEvents) return;
        DateTime from = _from.AddDays(-1.5), to = _to.AddDays(1.5);
        var long_ = Length(e);
        bool Near(DateTime wall) => wall < to && wall + long_ >= from;
        if (e.Replaces is { } r)
        {
            // Also when it moved away from here: the time it had before is free now.
            if (!Near(start.Wall) && !(r.Wall < to && r.Wall >= from.AddDays(-31))) return;
        }
        else if (e.RuleText != null)
        {
            if (start.Wall >= to) return;
            e.Rule = IcsRule.Parse(e.RuleText);
            var over = e.Rule?.Until is { } until && until.Wall.AddDays(1) + long_ < from;
            if (over && !e.Extra.Any(x => Near(x.Start.Wall))) return;
            if (e.Rule == null && !e.Off) Unreadable++;
        }
        else if (!Near(start.Wall) && !e.Extra.Any(x => Near(x.Start.Wall))) return;
        if (e.Title.Length > 300) e.Title = e.Title[..300];
        e.Link = MeetingLink.Find(e.Links, e.Location, e.Notes) ?? MeetingLink.First(e.Html);
        (e.Location, e.Notes, e.Html, e.Links, e.RuleText) = (null, null, null, [], null);
        _entries.Add(e);
    }

    /// <summary>How long it lasts by the clock on the wall, as far as that can be told without its zones.</summary>
    private static TimeSpan Length(Entry e)
    {
        var t = e is { Start: { } s, End: { } end } ? end.Wall - s.Wall : e.Duration ?? (e.Start is { IsDate: true } ? TimeSpan.FromDays(1) : TimeSpan.Zero);
        return Sensible(t);
    }

    /// <summary>An end in the year 9999 means there is none, and counting back from now by that much would leave the calendar.</summary>
    private static TimeSpan Sensible(TimeSpan t) => t < TimeSpan.Zero ? TimeSpan.Zero : t.TotalDays > 36_500 ? TimeSpan.FromDays(36_500) : t;

    // ---- Zones

    private IcsZone ZoneOf(string? id, TimeZoneInfo local)
    {
        if (string.IsNullOrWhiteSpace(id)) return new IcsZone { System = local };
        if (_zones.TryGetValue(id, out var known)) return known;
        // Each new name is a search in the registry.
        if (!_zoneWork.Spend(20)) return new IcsZone { System = local };
        return _zones[id] = Find(id, local);
    }

    private IcsZone Find(string id, TimeZoneInfo local)
    {
        var name = id.Trim().Trim('"');
        // "America/New_York" and "Eastern Standard Time" are the same everywhere, and this PC knows their newest rules.
        // Any other name means what the file says it does.
        if (name.Contains('/'))
        {
            // Some write "/example.org/20260101_1/America/New_York".
            var parts = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var take = Math.Min(3, parts.Length); take >= 2; take--) if (CitySearch.Zone(string.Join('/', parts[^take..])) is { } z) return new IcsZone { System = z };
        }
        else if (TimeZoneInfo.TryConvertWindowsIdToIanaId(name, out var iana) && (CitySearch.Zone(name) ?? CitySearch.Zone(iana)) is { } z) return new IcsZone { System = z };
        if (_written.TryGetValue(id.Trim(), out var written) || _written.TryGetValue(name, out written)) return written;
        return new IcsZone { System = CitySearch.Zone(name) ?? local };
    }

    // ---- What takes place

    /// <summary>Everything that's on at some point from `from` to `to` (UTC), in order. `local` is where you are.</summary>
    public List<IcsEvent> Between(DateTime from, DateTime to, TimeZoneInfo? local = null, IcsBudget? budget = null)
    {
        var home = local ?? TimeZoneInfo.Local;
        budget ??= new IcsBudget(2_000_000);
        // Looking zones up costs something each time, and one calendar is asked again and again while there's no connection.
        if (!home.Equals(_home)) { _zones.Clear(); _home = home; }
        var found = new List<IcsEvent>();
        DateTime Utc(IcsTime t) => t.IsUtc ? DateTime.SpecifyKind(t.Wall, DateTimeKind.Utc) : ZoneOf(t.IsDate ? null : t.Zone, home).ToUtc(t.Wall);
        void Add(Entry e, DateTime start, TimeSpan length)
        {
            var end = start + length;
            if (start < to && (end > from || (length == TimeSpan.Zero && start >= from)) && found.Count < MostEvents) found.Add(new(e.Uid, e.Title, start, end, e.Start!.Value.IsDate, e.People, e.Link));
        }

        // Of several versions of the same event only the newest counts.
        var newest = _entries.Where(e => e.Uid.Length > 0).GroupBy(e => (e.Uid, When: e.Replaces is { } r ? Utc(r) : (DateTime?)null)).ToDictionary(g => g.Key, g => g.Max(e => e.Sequence));
        var entries = _entries.Where(e => e.Uid.Length == 0 || newest[(e.Uid, e.Replaces is { } r ? Utc(r) : null)] == e.Sequence).ToList();
        var changed = entries.Where(e => e.Replaces != null).ToLookup(e => e.Uid);
        var called = entries.Where(e => e.Replaces == null && e.Cancelled).Select(e => e.Uid).ToHashSet();

        foreach (var e in entries)
        {
            if (e.Off || (e.Replaces != null && e.Uid.Length > 0 && called.Contains(e.Uid))) continue;
            var start = e.Start!.Value;
            var zone = ZoneOf(start.IsDate ? null : start.Zone, home);
            // Told by the clock on the wall, unless it ends in another zone than it starts in.
            var length = e.End is { } end && !start.IsDate && ((end.Zone != null && end.Zone != start.Zone) || end.IsUtc != start.IsUtc) ? Sensible(Utc(end) - Utc(start)) : Length(e);
            // Whole days end at the same time of day, also when one of them has 23 or 25 hours.
            TimeSpan Lasts(DateTime wall, DateTime utc) => start.IsUtc || length.TotalHours < 24 ? length : zone.ToUtc(wall + length) - utc;
            if (e.Replaces != null || (e.Rule == null && e.Extra.Count == 0)) { var utc = Utc(start); Add(e, utc, Lasts(start.Wall, utc)); continue; }

            var gone = new HashSet<DateTime>(e.Except.Where(x => !x.IsDate).TakeWhile(_ => budget.Spend()).Select(Utc));
            var goneDays = new HashSet<DateTime>(e.Except.Where(x => x.IsDate).Select(x => x.Wall));
            foreach (var other in changed[e.Uid].TakeWhile(_ => budget.Spend()).Select(c => c.Replaces!.Value)) { if (other.IsDate) goneDays.Add(other.Wall); else gone.Add(Utc(other)); }
            var used = new HashSet<DateTime>();
            void Once(DateTime wall, TimeSpan? own)
            {
                var utc = start.IsUtc ? DateTime.SpecifyKind(wall, DateTimeKind.Utc) : zone.ToUtc(wall);
                if (!gone.Contains(utc) && !goneDays.Contains(wall.Date) && used.Add(utc)) Add(e, utc, own ?? Lasts(wall, utc));
            }
            // In the event's own time, with a day to spare for any zone.
            DateTime first = from.AddDays(-1.5) - length, last = to.AddDays(1.5);
            if (e.Rule is { } rule)
            {
                DateTime? until = rule.Until is not { } u ? null : u.IsDate ? u.Wall.AddDays(1).AddSeconds(-1) : u.IsUtc && !start.IsUtc ? zone.FromUtc(u.Wall) : u.Wall;
                foreach (var wall in rule.Between(start.Wall, first, last, until, budget)) Once(wall, null);
            }
            else Once(start.Wall, null);
            foreach (var x in e.Extra)
            {
                if (!budget.Spend()) break;
                var utc = Utc(x.Start);
                if (gone.Contains(utc) || goneDays.Contains(x.Start.Wall.Date) || !used.Add(utc)) continue;
                Add(e, utc, x.Duration ?? (x.End is { } xe && Utc(xe) > utc ? Utc(xe) - utc : length));
            }
        }
        // Whatever was left out then is one more thing that couldn't be read.
        if (!_cutShort && (budget.Left < 0 || _zoneWork.Left < 0)) { _cutShort = true; Unreadable++; }
        return [.. found.OrderBy(f => f.Start).ThenBy(f => f.End).ThenBy(f => f.Title, StringComparer.Ordinal)];
    }
}

/// <summary>A time zone: one this PC knows, or one written out in the calendar file.</summary>
public sealed class IcsZone
{
    /// <summary>The start of summer or winter time in a VTIMEZONE.</summary>
    public sealed class Change
    {
        public DateTime? Start;
        public TimeSpan? Before, After;
        public IcsRule? Rule;
        public List<DateTime> Extra = [];
        public bool IsComplete => Start != null && After != null;

        public void Field(string name, string value)
        {
            switch (name)
            {
                case "DTSTART": Start = IcsTime.Parse(value)?.Wall; break;
                case "TZOFFSETFROM": Before = Offset(value); break;
                case "TZOFFSETTO": After = Offset(value); break;
                case "RRULE": Rule = IcsRule.Parse(value); break;
                case "RDATE": Extra.AddRange(value.Split(',').Take(500 - Extra.Count).Select(v => IcsTime.Parse(v)?.Wall).OfType<DateTime>()); break;
            }
        }

        /// <summary>"-0500", "+0545", "+013015".</summary>
        private static TimeSpan? Offset(string s)
        {
            s = s.Trim();
            var minus = s.StartsWith('-');
            s = s.TrimStart('+', '-');
            if (s.Length is not (4 or 6) || !s.All(char.IsAsciiDigit)) return null;
            var t = new TimeSpan(int.Parse(s[..2]), int.Parse(s[2..4]), s.Length == 6 ? int.Parse(s[4..]) : 0);
            return t.TotalHours > 16 ? null : minus ? -t : t;
        }

        /// <summary>When this change happened from two years before `year` to its end, on the clock as it was before.</summary>
        public IEnumerable<DateTime> Around(int year, IcsBudget work)
        {
            if (Start is not { } start) return [];
            var (from, to) = (new DateTime(Math.Max(1, year - 2), 1, 1), new DateTime(year, 12, 31, 23, 59, 59));
            DateTime? until = Rule?.Until is not { } u ? null : u.IsUtc ? u.Wall + (Before ?? After!.Value) : u.IsDate ? u.Wall.AddDays(1) : u.Wall;
            // A rule that has ended still says what holds since.
            if (until < from) (from, to) = (until.Value.AddDays(-800), until.Value);
            var regular = Rule == null ? [start] : Rule.Between(start, from, to, until, work);
            return regular.Concat(Extra).Where(t => t <= to);
        }
    }

    public string Id = "";
    public TimeZoneInfo? System;
    public List<Change> Changes = [];
    /// <summary>Shared by all the zones of one file.</summary>
    public IcsBudget Work = new(1_000_000);

    private readonly Dictionary<int, (DateTime At, TimeSpan Before, TimeSpan After)[]> _years = [];

    private (DateTime At, TimeSpan Before, TimeSpan After)[] In(int year)
    {
        if (_years.TryGetValue(year, out var known)) return known;
        if (!Work.Spend(1 + Changes.Sum(c => c.Extra.Count) / 10)) return [];
        _years[year] = known = [.. Changes.SelectMany(c => c.Around(year, Work).Select(t => (t, c.Before ?? c.After!.Value, c.After!.Value))).Take(1000).OrderBy(c => c.t)];
        Work.Spend(known.Length);
        return known;
    }

    public DateTime ToUtc(DateTime wall)
    {
        if (System != null) return DayClock.ToUtc(wall, System);
        var changes = In(wall.Year);
        var offset = changes.Length > 0 ? changes[0].Before : TimeSpan.Zero;
        foreach (var (at, before, after) in changes)
        {
            if (at > wall) break;
            // Just after clocks go forward there's an hour nobody's clock shows; it counts on from before.
            offset = wall - at < after - before ? before : after;
        }
        return DateTime.SpecifyKind(wall - offset, DateTimeKind.Utc);
    }

    public DateTime FromUtc(DateTime utc)
    {
        if (System != null) return DateTime.SpecifyKind(DayClock.Local(utc, System), DateTimeKind.Unspecified);
        var changes = In(utc.Year);
        var offset = changes.Length > 0 ? changes[0].Before : TimeSpan.Zero;
        foreach (var (at, before, after) in changes) if (at - before <= utc) offset = after;
        return DateTime.SpecifyKind(utc + offset, DateTimeKind.Unspecified);
    }
}
