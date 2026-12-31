using System.Text;

namespace GlassWidgets.Features.Desk;

/// <summary>Checks the desk widgets' decisions with made-up data. Touches no real clipboard, screenshots or devices.</summary>
public sealed class DeskSelfTest : SelfTest
{
    private static readonly DateTime Now = new(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc);

    public override Task Run()
    {
        Batteries();
        Media();
        Shots();
        Clips();
        Sound();
        Air();
        Check(Paging.Pages(0, 4) == 1 && Paging.Pages(5, 4) == 2 && Paging.Slice([1, 2, 3, 4, 5], 9, 4) is [5] && Paging.Slice(new List<int>(), 3, 4).Count == 0, "pages");
        return Task.CompletedTask;
    }

    private void Batteries()
    {
        Equal(Desk.Batteries.Pc(1, 8, 64), new PcBattery(0.64, true, true), "battery: charging");
        Equal(Desk.Batteries.Pc(0, 0, 12), new PcBattery(0.12, false, false), "battery: in use");
        Check(Desk.Batteries.Pc(1, 128, 255) == null && Desk.Batteries.Pc(1, 255, 50) == null && Desk.Batteries.Pc(0, 1, 255) == null, "battery: none, or unknown");
        Equal(Desk.Batteries.Address("a1:b2:c3:d4:e5:f6"), "A1B2C3D4E5F6", "address");
        Check(Desk.Batteries.Address("a1:b2") == null && Desk.Batteries.Address("zz:b2:c3:d4:e5:f6") == null && Desk.Batteries.Address(null) == null, "not an address");
        ConnectedDevice[] on = [new("a1:b2:c3:d4:e5:f6", "Sam's AirPods - Find My", "Audio.Headphone"), new("A1B2C3D4E5F6", "", ""), new("11:22:33:44:55:66", "MX Master", "Input.Mouse"), new("77:77:77:77:77:77", "TV", "")];
        BatteryNode[] nodes =
        [
            new(@"BTHENUM\{0000111E-0000-1000-8000-00805F9B34FB}_VID&0001004C\7&1&0&A1B2C3D4E5F6_C00000000", 80), new(@"BTHENUM\{X}\7&1&0&a1b2c3d4e5f6_C1", 70),
            new(@"BTHLE\DEV_112233445566\8&2", 35), new(@"BTHLE\DEV_999999999999\8&3", 5), new(@"BTHLE\DEV_777777777777\8&3", 255),
        ];
        var found = Desk.Batteries.Match(on, nodes);
        Equal(found.Select(f => $"{f.Name} {f.Level} {f.Icon}").ToArray(), ["MX Master 0.35 mouse", "Sam's AirPods 0.7 headphones"], "devices: connected ones, the lower of two, once each");
        Check(Desk.Batteries.Glance(null, [], false).Caption == "one moment" && Desk.Batteries.Glance(null, [], true).Caption == "plugged in", "glance: doesn't claim before it knows");
        Check(Desk.Batteries.Glance(null, found, true) is { Value: "35", Caption: "MX Master" } && Desk.Batteries.Glance(new(0.1, false, false), found, true) is { Value: "10", Alert: true }, "glance: a PC without a battery shows the lowest device");
        Check(!Desk.Batteries.Glance(new(0.1, true, false), [], true).Alert, "glance: plugged in is no alarm");
    }

    private void Media()
    {
        MediaTrack? Of(double end, double at, DateTime updated, bool playing = true, double? rate = null, string title = "Song", string artist = "", string album = "Band") =>
            MediaTrack.From("Spotify.exe", title, artist, album, "Album", TimeSpan.Zero, TimeSpan.FromSeconds(end), TimeSpan.FromSeconds(at), updated, playing, rate, Now, true, true, true);
        var t = Of(200, 50, Now.AddSeconds(-10))!;
        Check(t.LivePosition(Now) == 60 && t.LivePosition(Now.AddHours(1)) == 200 && t.Artist == "Band", "track: moves on by itself, up to its end");
        Equal(Of(200, 50, Now.AddSeconds(-10), playing: false)!.LivePosition(Now), 50.0, "track: paused stays");
        Equal(Of(200, 50, Now.AddSeconds(-10), rate: 2)!.LivePosition(Now), 70.0, "track: double speed");
        Equal(Of(200, 50, new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc))!.LivePosition(Now), 50.0, "track: no time given");
        Equal(Of(1e7, 50, Now)!.Duration, 0.0, "track: radio has no length");
        Check(Of(200, 0, Now, title: " ", album: "") == null, "track: a player with nothing in it");
        var paused = t with { Playing = false };
        Check(MediaTrack.Best([paused, null, t], 0) == 2 && MediaTrack.Best([null, paused, paused], 2) == 2 && MediaTrack.Best([null], 0) == -1 && MediaTrack.Best([paused], -1) == 0, "track: the playing one first");
        Equal(new[] { "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify", "Spotify.exe", "MSEdge", "308046B0AF4A39CB", "Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic", @"C:\Tools\aimp.exe", "Contoso.PodPlayer_abc!App", "4DF9E0F8C1A2B3D4", "" }
            .Select(MediaTrack.AppName).ToArray(), ["Spotify", "Spotify", "Edge", "Firefox", "Media Player", "Aimp", "PodPlayer", null, null], "player names");
    }

    private void Shots()
    {
        var root = Directory.CreateDirectory(Path.Combine(AppPaths.Data, "shots-test")).FullName;
        string Put(string folder, string name, double hoursOld, int size = 3)
        {
            var p = Path.Combine(Directory.CreateDirectory(Path.Combine(root, folder)).FullName, name);
            File.WriteAllBytes(p, new byte[size]);
            File.SetCreationTimeUtc(p, Now.AddHours(-hoursOld));
            File.SetLastWriteTimeUtc(p, Now.AddHours(-hoursOld));
            return p;
        }
        Put("Screenshots", "Screenshot 2026-11-18 090000.png", 3); Put("Screenshots", "anything.jpg", 1); Put("Screenshots", "desktop.ini", 0); Put("Screenshots", "empty.png", 0, 0);
        Put("Desktop", "Bildschirmfoto 7.png", 2); Put("Desktop", "holiday.jpg", 1); Put("Desktop", "Screenshot notes.txt", 1);
        ShotFolder[] folders = [new(Path.Combine(root, "Screenshots"), true), new(Path.Combine(root, "Desktop"), false), new(Path.Combine(root, "missing"), true), new(Path.Combine(root, "Screenshots"), true)];
        var shots = Screenshots.Find(folders, 10);
        Equal(shots.Select(s => Path.GetFileName(s.Path)).ToArray(), ["anything.jpg", "Bildschirmfoto 7.png", "Screenshot 2026-11-18 090000.png"], "screenshots: newest first, once each");
        Equal(Screenshots.Find(folders, 1).Count, 1, "screenshots: limit");
        Check(Screenshots.StillThere(shots[0]), "screenshots: still the same file");
        // Another file that took the name must not be thrown away.
        File.Delete(shots[0].Path);
        Check(!Screenshots.StillThere(shots[0]), "screenshots: gone");
        Put("Screenshots", "anything.jpg", 0.5, 9);
        Check(!Screenshots.StillThere(shots[0]), "screenshots: replaced");
        Equal(Screenshots.Age(Now.AddSeconds(-20), Now) + "|" + Screenshots.Age(Now.AddHours(-3), Now), "just now|3h ago", "screenshots: age");
        Directory.Delete(root, true);
    }

    private sealed class Flip : IProtector
    {
        public byte[] Protect(byte[] d) => [.. d.Select(b => (byte)~b)];
        public byte[] Unprotect(byte[] d) => Protect(d);
    }

    private void Clips()
    {
        Check(ClipRules.MayKeep(false, null, ["notepad"]) && ClipRules.MayKeep(false, 1, ["Beekeeper Studio"]), "clip: kept");
        Check(!ClipRules.MayKeep(true, null, []) && !ClipRules.MayKeep(false, 0, []), "clip: marked private");
        foreach (var app in new[] { "1Password", "Bitwarden", "KeePassXC", "KeePass", "keeperpasswordmanager", "Proton Pass", "Dashlane" }) Check(!ClipRules.MayKeep(false, 1, ["explorer", app]), "clip: skips " + app);
        Check(ClipRules.IsLink("https://example.com/a?b=1") && !ClipRules.IsLink("see https://example.com") && !ClipRules.IsLink("file:///c:/x") && !ClipRules.IsLink("https://") && !ClipRules.IsLink("C:\\x") && !ClipRules.IsLink("http:foo"), "clip: links");
        Check(ClipRules.OfText("  \r\n ", Now) == null && ClipRules.OfText(new string('a', ClipRules.TextLength + 1), Now) == null, "clip: blank or huge");
        Check(ClipRules.OfText(" https://www.example.com/x \n", Now) is { Kind: ClipKind.Link, Title: "example.com/x" }, "clip: link title");
        Equal(ClipRules.OfText("a\r\n\t b   c", Now)!.Title, "a b c", "clip: one line");
        Equal(new ClipItem(ClipKind.Files, "C:\\Docs\\Budget.xlsx\nC:\\Docs\\New folder\\", Now).Title + "|" + new ClipItem(ClipKind.Files, "C:\\", Now).Title, "Budget.xlsx and 1 more|C:", "clip: files");
        ClipItem Pic(byte b, int size) => new(ClipKind.Picture, "", Now) { Png = [b, .. new byte[size]], Width = 40, Height = 20 };
        Equal(Pic(1, 1).Title, "Picture, 40 × 20", "clip: picture");

        var list = new ClipList();
        void Copy(string s) { if (ClipRules.OfText(s, Now) is { } i) list.Add(i); }
        Copy("one"); Copy("https://example.com/x"); Copy("one");
        Equal(list.Items.Select(i => i.Title).ToArray(), ["one", "example.com/x"], "clip: copied again moves up");
        list.TogglePin(list.Items[1].Id);
        for (var i = 0; i < 40; i++) Copy("item " + i);
        Check(list.Items.Count == ClipRules.Items && list.Items.Any(i => i is { Pinned: true, Kind: ClipKind.Link }), "clip: the limit spares pins");
        Copy("https://example.com/x");
        Check(list.Items[0] is { Pinned: true } && list.Items.Count(i => i.Pinned) == 1, "clip: copied again stays pinned");
        var last = list.Items[^1];
        list.MoveToTop(last.Id, Now.AddMinutes(1));
        Check(list.Items[0].Id == last.Id && list.Items[0].Date == Now.AddMinutes(1), "clip: used again moves up");
        list.Remove(last.Id);
        Check(list.Find(last.Id) == null, "clip: forget one");
        list.Clear(false);
        Check(list.Items is [{ Pinned: true }], "clip: clear spares pins");
        list.Clear(true);
        Equal(list.Items.Count, 0, "clip: clear all");
        for (byte i = 0; i < 10; i++) list.Add(Pic(i, 7 << 20));
        Check(list.Items.Count == 6 && list.Items[0].Png![0] == 9, "clip: pictures have a limit together");

        list = new ClipList();
        list.Add(new(ClipKind.Text, "old", Now.AddHours(-2)));
        list.Add(new(ClipKind.Text, "pinned", Now.AddHours(-2)) { Pinned = true });
        Check(!list.Prune(ClipForget.Never, Now) && !list.Prune(ClipForget.Workday, Now) && list.Prune(ClipForget.Hour, Now) && list.Items is [{ Text: "pinned" }], "clip: forgets");

        var path = Path.Combine(AppPaths.Data, "clip-test.bin");
        Check(!ClipList.Write(list.Items, path, null) && !File.Exists(path), "clip file: never written in the clear");
        Check(ClipList.Write([.. list.Items, Pic(1, 1), ClipRules.OfText("Straße, 5 €", Now)!], path, new Flip()), "clip file: written");
        Check(Encoding.UTF8.GetString(File.ReadAllBytes(path)).IndexOf("pinned", StringComparison.Ordinal) < 0, "clip file: unreadable without the key");
        var back = ClipList.Read(path, new Flip());
        Check(back.Count == 2 && back[0].SameAs(list.Items[0]) && back[0].Pinned && back[0].Id == list.Items[0].Id && back[1].Text == "Straße, 5 €", "clip file: read back without pictures");
        File.WriteAllText(path, "junk");
        Equal(ClipList.Read(path, new Flip()).Count, 0, "clip file: damaged");
        File.Delete(path);
        list.Restore(back);
        Equal(list.Items.Count, 2, "clip file: nothing twice");

        // A 2 x 1 picture with 32 bits a pixel, first with the plain header, then with color masks behind it.
        byte[] Dib(int header, short bits, int compression, int extra) { var d = new byte[header + extra + 8]; BitConverter.TryWriteBytes(d, header); BitConverter.TryWriteBytes(d.AsSpan(14), bits); BitConverter.TryWriteBytes(d.AsSpan(16), compression); return d; }
        int? Start(byte[]? bmp) => bmp == null ? null : BitConverter.ToInt32(bmp, 10);
        Check(Start(ClipRules.BmpFromDib(Dib(40, 32, 0, 0))) == 54 && Start(ClipRules.BmpFromDib(Dib(40, 32, 3, 12))) == 66 && Start(ClipRules.BmpFromDib(Dib(124, 32, 3, 0))) == 138 && Start(ClipRules.BmpFromDib(Dib(40, 8, 0, 1024))) == 1078, "bitmap: where the pixels start");
        Check(ClipRules.BmpFromDib(new byte[10]) == null && ClipRules.BmpFromDib(Dib(40, 7, 0, 0)) == null && ClipRules.BmpFromDib(Dib(40, 8, 0, 0)) == null, "bitmap: headers that don't add up");
    }

    private void Sound()
    {
        AudioNames.Endpoint E(string id, string description, string adapter, int form) => new(id, description, adapter, $"{description} ({adapter})", form);
        var outs = AudioNames.Devices([E("1", "Speakers", "Realtek(R) Audio", 1), E("2", "Headphones", "Sam's AirPods Pro Stereo", 3), E("3", "DELL U2720Q", "NVIDIA High Definition Audio", 9), E("4", "Desk speakers", "Focusrite", 1)], true);
        Equal(outs.Select(d => $"{d.Name}/{d.Icon}").ToArray(), ["DELL U2720Q/screen", "Desk speakers/speaker", "Sam's AirPods Pro/headphones", "Speakers/speaker"], "sound: names");
        var mics = AudioNames.Devices([E("1", "Microphone", "2- Shure MV7", 4), E("2", "Microphone", "Realtek(R) Audio", 4), E("3", "Microphone", "USB Audio Device", 4), E("4", "Headset", "Buds Hands-Free AG Audio", 5)], false);
        Equal(mics.Select(d => d.Name).ToArray(), ["Buds", "Microphone (Realtek(R) Audio)", "Microphone (USB Audio Device)", "Shure MV7"], "sound: same names are told apart");
        Equal(mics[3].Icon, "mic", "sound: mic icon");
        var side = new AudioSide([.. Enumerable.Range(1, 6).Select(i => new AudioDevice($"{i}", $"{i}", $"{i}", "mic"))], "6", null, null);
        Equal(string.Concat(side.Ordered(4).Select(d => d.Name)), "123645", "sound: the current one is on the first page");
        Equal(string.Concat((side with { Current = "2" }).Ordered(4).Select(d => d.Name)), "123456", "sound: otherwise in order");
        Equal((side with { Current = null }).Ordered(4).Count, 6, "sound: none in use");
        Check(side.Same(side with { Devices = [.. side.Devices] }) && !side.Same(side with { Volume = 0.5 }) && !side.Same(side with { Current = "1" }), "sound: changes noticed");
    }

    private void Air()
    {
        static long File(DateTime d) => d.ToFileTimeUtc();
        var boot = Now.AddHours(-5);
        SensorRecord zoom = new("C:#Program Files#Zoom#bin#Zoom.exe", false, File(Now.AddMinutes(-12)), 0), teams = new("MSTeams_8wekyb3d8bbwe", true, File(Now.AddMinutes(-3)), 0);
        SensorUse? Use(params SensorRecord[] r) => OnAir.InUse(r, boot, Now, x => !x.App.Contains("crashed"), x => OnAir.NameOf(x, null));
        Check(Use(zoom) is { Name: "Zoom" } z && z.Since == Now.AddMinutes(-12), "on air: who and since when");
        Equal(Use(teams, zoom)?.Name, "Zoom +1", "on air: two programs");
        Check(Use(zoom with { Stop = File(Now) }) == null && Use() == null, "on air: over");
        Check(Use(zoom with { Start = File(boot.AddHours(-1)) }) == null, "on air: a record from before Windows started");
        Check(Use(zoom with { App = "C:#crashed.exe" }) == null, "on air: the program isn't running");
        Check(Use(zoom with { Start = long.MaxValue }) == null && Use(zoom with { Start = 0 }) == null, "on air: broken records");
        Equal(OnAir.PathOf(zoom.App), @"C:\Program Files\Zoom\bin\Zoom.exe", "on air: path");
        string Name(string app, bool packaged, string? title) => OnAir.NameOf(new(app, packaged, 1, 0), title);
        Equal(new[] { Name("C:#a#chrome.exe", false, "Google Chrome"), Name("C:#a#krisp.exe", false, "Krisp"), Name("C:#a#foo.exe", false, "ms-resource:x"), Name("Contoso.Recorder_abc", true, null), Name("Contoso.Recorder_abc", true, "Voice Notes"), Name("C:#", false, null) },
            ["Chrome", "Krisp", "Foo", "Recorder", "Voice Notes", "A program"], "on air: names");
        Equal(OnAir.Elapsed(Now.AddSeconds(-3720), Now) + "|" + OnAir.Elapsed(Now.AddSeconds(-5), Now) + "|" + OnAir.Elapsed(Now.AddMinutes(-59), Now), "1h 2m|just now|59 min", "on air: elapsed");
        Check(OnAir.Elapsed(null, Now) == null, "on air: unknown start");
        Equal(OnAir.Caption(new("Zoom", Now.AddMinutes(-12)), new(null, Now.AddMinutes(-11)), Now) + "|" + OnAir.Caption(null, new(null, null), Now) + "|" + OnAir.Caption(null, null, Now), "Zoom, 12 min|camera|mic and camera off", "on air: caption");

        var sw = new AirSwitch(false);
        Check(sw.Step(false, Now) == null && sw.Due(Now) == null, "commands: nothing at the start");
        Check(sw.Step(true, Now) == null && sw.Due(Now) == AirSwitch.OnAfter && sw.Step(false, Now.AddSeconds(1)) == null && sw.Step(true, Now.AddSeconds(1.2)) == null, "commands: a flicker isn't a call");
        Check(sw.Step(true, Now.AddSeconds(2)) == null && sw.Step(true, Now.AddSeconds(2.8)) == true && sw.Step(true, Now.AddSeconds(9)) == null, "commands: once when it's settled");
        Check(sw.Step(false, Now.AddSeconds(10)) == null && sw.Step(false, Now.AddSeconds(13)) == null && sw.Step(false, Now.AddSeconds(14)) == false, "commands: done");
        Check(!sw.Stop() && sw.Step(true, Now.AddSeconds(20)) == null && sw.Step(true, Now.AddSeconds(22)) == true && sw.Stop() && !sw.Stop(), "commands: removed during a call, done is owed once");
        Check(sw.Step(true, Now.AddSeconds(30)) == null && sw.Step(true, Now.AddSeconds(32)) == true, "commands: put back during the same call");
        sw = new AirSwitch(true);
        Check(sw.Step(false, Now) == null && sw.Step(false, Now.AddSeconds(4)) == false, "commands: a call that ended while the app was closed");
    }
}
