using System.Text;

namespace GlassWidgets.Features.Ops;

/// <summary>Files are only written, and only deleted, in a new temporary folder.</summary>
internal abstract class FolderSelfTest : SelfTest
{
    protected string Home { get; } = Path.Combine(Path.GetTempPath(), "glass-ops-" + Guid.NewGuid().ToString("N"));

    protected void Write(string path, string text, Encoding? encoding = null)
    {
        var full = Path.Combine(Home, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text, encoding ?? new UTF8Encoding(false));
    }

    protected abstract void Checks();

    public override Task Run()
    {
        Directory.CreateDirectory(Home);
        try { Checks(); }
        finally { Directory.Delete(Home, recursive: true); }
        return Task.CompletedTask;
    }
}

internal sealed class CloudContextSelfTest : FolderSelfTest
{
    protected override void Checks()
    {
        var now = DateTime.UtcNow;
        var places = CloudPlaces.In(Home, Path.Combine(Home, "Roaming"));
        CloudInfo Read(string profile = "default", CloudVariables? set = null) => CloudFiles.Read(places, profile, set ?? new());
        Check(Read().Empty, "nothing installed");

        Write(".aws/config", "[default]\r\nregion = us-east-1\r\nsso_session = corp\r\naws_secret_access_key = NOPE\r\n[profile old-prod]\nsso_start_url=https://old.example/start\n[profile plain]\nregion=eu-west-1\ns3 =\n  sso_session = nested\n[sso-session corp]\nsso_start_url = https://corp.example/start#/\n");
        Write(".aws/credentials", "[default]\naws_secret_access_key = NOPE\n");
        Write(".aws/sso/cache/a.json", """{"startUrl":"https://corp.example/start","accessToken":"NOPE","expiresAt":"2030-01-01T10:00:00Z","refreshToken":"NOPE"}""");
        Write(".aws/sso/cache/b.json", """{"accessToken":"NOPE","more":{"startUrl":"x"},"startUrl":"https://old.example/start","expiresAt":"2020-01-01T10:00:00UTC"}""");
        Write(".aws/sso/cache/c.json", """{"startUrl":"https://corp.exam""");
        Write(".aws/sso/cache/botocore-client-id.json", """{"clientId":"x","clientSecret":"NOPE","expiresAt":"2031-01-01T10:00:00Z"}""");
        Write("Roaming/gcloud/active_config", "work\r\n");
        Write("Roaming/gcloud/configurations/config_work", "[core]\naccount = NOPE@example.com\nproject = acme-prod\n\n[compute]\nzone = a\n");
        Write(".azure/azureProfile.json", """{"installationId":"x","subscriptions":[{"id":"NOPE","name":"Acme Dev","isDefault":false},{"id":"NOPE","name":"Acme Staging","user":{"name":"NOPE@example.com"},"isDefault":true}]}""", new UTF8Encoding(true));
        Write(".kube/config", "apiVersion: v1\nclusters: []\ncontexts:\n- context:\n    cluster: x\n  name: current-context: no\ncurrent-context: \"staging-eu\"\nusers:\n- name: a\n  user:\n    token: NOPE\n");
        var info = Read();
        Equal(info.Aws?.Session, new(CloudSignIn.Renewing, new DateTime(2030, 1, 1, 10, 0, 0, DateTimeKind.Utc)), "session of the default profile");
        Equal(info.Aws?.Profiles, ["default", "old-prod", "plain"], "profiles");
        Equal(info.Google, new("work", "acme-prod"), "gcloud");
        Equal(info.Azure, new("Acme Staging"), "azure, with a byte order mark");
        Equal(info.Kube?.Context, "staging-eu", "kube");
        Check(!info.ToString().Contains("NOPE") && !info.Lines(now).Any(l => l.ToString().Contains("NOPE")), "a secret got through");
        var lines = info.Lines(now);
        Equal(lines.Select(l => l.Id), ["kube", "aws", "gcloud", "azure"], "lines");
        Equal(lines.Select(l => l.Production), [false, false, true, false], "which line is production");

        info = Read("old-prod");
        Check(info.Aws?.Profile == "old-prod" && info.Lines(now)[1] is { Detail: "AWS, signed out", Production: true, DetailAlert: true }, "ended session");
        Equal(Read("plain").Aws?.Session, new(CloudSignIn.None), "profile without sign-on, and an indented setting");
        Equal(Read("gone").Aws?.Profile, "default", "missing profile falls back");
        static CloudLine Ending(DateTime end, DateTime now) => new CloudInfo(new CloudAws("a", ["a"], new(CloudSignIn.Until, end))).Lines(now)[0];
        Check(Ending(now.AddMinutes(5), now) is { DetailAlert: true, Detail: "AWS, 5m left" } && Ending(now.AddSeconds(20), now).Detail == "AWS, ends soon" && Ending(now.AddHours(3), now) is { DetailAlert: false, Detail: "AWS, 3h left" }, "ends soon");

        // Variables win over the files.
        Write("other/kube.yaml", "current-context: prod\n");
        var set = new CloudVariables("acme-prod", string.Join(Path.PathSeparator, Path.Combine(Home, "none"), "relative", Path.Combine(Home, "other", "kube.yaml")));
        info = Read(set: set);
        Check(info.Aws?.Profile == "acme-prod" && info.Kube?.Context == "prod" && info.Google?.Configuration == "work", "the variables' choice");
        Equal(Read("plain", set).Aws?.Profile, "plain", "a picked profile stays");
        Equal(set.KubeFiles(places).Count, 2, "relative paths are left out");
        Check(Read(set: new(KubeConfig: Path.Combine(Home, "none"))).Kube is { Context: null }, "a chosen file that's missing means no context");
        Equal(Read(set: new(GcloudConfiguration: "../../x")).Google, null, "a configuration name that isn't one");

        var before = CloudFiles.Stamp(places, new());
        Check(before.SequenceEqual(CloudFiles.Stamp(places, new())), "stamp is steady");
        Write(".kube/config", "current-context: other\n");
        Check(!before.SequenceEqual(CloudFiles.Stamp(places, new())), "stamp notices a change");
        Write(".azure/azureProfile.json", """{"subscriptions":[]}""");
        Check(Read().Lines(now)[^1] is { Name: "No subscription", IsSet: false }, "azure: signed out");
        Write(".azure/azureProfile.json", """{"subscriptions":[{"na""");
        try { Read(); Check(false, "half a file must not count as signed out"); } catch (IOException) { Check(true, ""); }

        Equal(CloudFiles.ContextIn("current-context: a # b"), "a", "kube comment");
        Equal(CloudFiles.ContextIn("current-context: \"\""), "", "kube empty");
        Equal(CloudFiles.ContextIn("current-context: 'it''s"), "it", "kube quotes");
        Equal(CloudFiles.ContextIn("  current-context: a"), null, "kube nested");
        foreach (var name in new[] { "prod", "acme-prod-eu", "PRODUCTION", "acmeprod", "acme-prd", "Acme Production" }) Check(CloudInfo.IsProduction(name), name + " is production");
        foreach (var name in new[] { "dev", "nonprod", "pre-prod", "pre-production", "products-dev", "staging", "Non Production" }) Check(!CloudInfo.IsProduction(name), name + " isn't production");
        Equal(CloudInfo.ShortContext("arn:aws:eks:us-east-1:123456789012:cluster/web"), "web", "Amazon context");
        Equal(CloudInfo.ShortContext("gke_acme_us-east1-b_main_1"), "main_1", "Google context");
        Check(new CloudContextStore(true).Glance(now) is { Caption: "prod-us-east", Alert: true } && new CloudContextStore(false).Glance(now).Caption == "looking", "glance");
    }
}

internal sealed class RemoteBoxSelfTest : FolderSelfTest
{
    protected override void Checks()
    {
        Hosts();
        Readings();
        Asking();
        States();
    }

    private void Hosts()
    {
        foreach (var host in new[] { "gpu", "me@gpu", "gpu.lab.edu", "10.0.0.2", "me@gpu:2222", "fe80::1", "a_b-c" }) Check(RemoteSsh.IsValid(host), host + " is fine");
        foreach (var host in new[] { "", "-oProxyCommand=x", "me@-x", "-me@x", "a b", "a;b", "$(x)", "a@b@c", "@a", "a@", "a:", "a:99999", "a:+22", ":22", "a/b", "a\nb", "ssh://a", "é", "a&b", "a|b", "a%b", "a\"b", ".:" })
            Check(!RemoteSsh.IsValid(host), $"\"{host}\" must be refused");
        Equal(RemoteSsh.Address("me@gpu:2222"), ["-p", "2222", "--", "me@gpu"], "port");
        Equal(RemoteSsh.Address("fe80::1"), ["--", "fe80::1"], "IPv6");
        Equal(new[] { "me@gpu1.lab.edu:22", "10.0.0.2", "fe80::a", "gpu" }.Select(RemoteSsh.ShortName), ["gpu1", "10.0.0.2", "fe80::a", "gpu"], "short names");
        Check(RemoteSsh.Options.Contains("BatchMode=yes") && RemoteSsh.Options.Contains("ConnectTimeout=5") && !RemoteSsh.Options.Any(o => o.Contains("StrictHostKeyChecking")), "options, with host key checking as it is");
        Check(!RemoteSsh.Command.Contains('\n') && RemoteSsh.Command.StartsWith("sh -c '") && RemoteSsh.Command.Count(c => c == '\'') == 2, "the command is one quoted line");

        Write(".ssh/config", "# mine\r\nHost gpu lab-*  # note\r\n  HostName 10.0.0.2\r\nHost=\"two\"\r\nMatch host x\r\nInclude more/*.conf\r\nHOST * !no\r\nHost gpu -bad\r\n");
        Write(".ssh/more/a.conf", "Host three\nInclude ../.ssh/config config\n");
        Write(".ssh/more/b.txt", "Host nine\n");
        Equal(RemoteSsh.ConfigHosts(Home), ["gpu", "two", "three"], "names in the config");
        Equal(RemoteSsh.ConfigHosts(Path.Combine(Home, "nobody")), [], "no config");
        Equal(RemoteSsh.Lines("Include \"a b/c\" d#e # f").First().Words, ["a b/c", "d#e"], "quoted words");
    }

    private void Readings()
    {
        var r = RemoteReading.Parse("""
            Welcome to gpu
            @@glass gpu
            NVIDIA A100-SXM4-80GB, 97, 61440, 81920, 64
            NVIDIA A100-SXM4-80GB, 3, 1024, 81920, 41
            @@glass load
            6.42 5.10 4.00 3/1200 9999
            @@glass cores
            64
            @@glass memory
                           total        used        free      shared  buff/cache   available
            Mem:     270000000000 90000000000 10000000000 1000000 170000000000 170000000000
            Swap:    0 0 0
            @@glass disk
            Filesystem     1024-blocks      Used Available Capacity Mounted on
            /dev/nvme0n1p2   100000000  40000000  60000000      40% /
            /dev/md0        1000000000 930000000  70000000      93% /home dir
            @@glass end
            """);
        Check(r is { Gpus.Count: 2, GpuLoad: 0.5, Load: 6.42, Cores: 64, MemoryUsed: 100_000_000_000 } && r.Gpus[0].Temperature == 64, "GPUs, load, and memory without caches");
        Equal(r?.GpuMemory, (62464, 163840), "GPU memory");
        Check(Math.Abs((r?.Disk ?? 0) - 0.93) < 0.0001, "fullest disk");
        Check(RemoteReading.Parse("@@glass gpu\nNVIDIA GH200, [N/A], [N/A], [N/A], 40\n@@glass end") is { Gpus.Count: 1, GpuLoad: null, GpuMemory: null, GpuSilent: false }, "GPU without numbers");
        Check(RemoteReading.Parse("@@glass gpu\nnone\n@@glass load\n10:31  up 3 days, 2 users, load averages: 1.52 1.61 1.70\n@@glass cores\n10\n@@glass memory\n@@glass disk\n@@glass end")
            is { Gpus.Count: 0, Load: 1.52, Cores: 10, Memory: null, Disk: null }, "no GPU");
        Check(RemoteReading.Parse("@@glass gpu\nfailed\n@@glass load\n@@glass end") is { GpuSilent: true, Load: null }, "silent GPU driver");
        Check(RemoteReading.Parse("This account is currently not available.") == null && RemoteReading.Parse("@@glass gpu\nnone\n") == null && RemoteReading.Parse("") == null, "no shell, or cut off");
        Equal(RemoteReading.Amount(48_300_000_000, 134_800_000_000), "45 of 126 GB", "memory");
        Equal(RemoteReading.Amount(1_420_000_000_000, 1_967_000_000_000), "1.3 of 1.8 TB", "disk");
        Equal(RemoteReading.Amount(null, 5), "–", "unknown");
        Equal(new RemoteReading { Load = 6.42, Cores = 64 }.LoadText, "Load 6.4 of 64", "load");
    }

    private void Asking()
    {
        bool Asks(string settings, bool keyApp = false) => RemoteSsh.Asking(settings, keyApp, Home).Asks;
        Write(".ssh/id_ed25519_sk", "x");
        Check(!Asks("host gpu\r\nidentityfile ~/.ssh/id_ed25519\r\nidentityfile ~/.ssh/id_ecdsa_sk\r\nproxycommand none\r\npkcs11provider none\r\n"), "plain keys don't ask");
        Check(Asks("proxycommand cloudflared access ssh --hostname gpu") && Asks(@"identityagent \\.\pipe\other-agent") && Asks("identityfile ~/.ssh/id_ed25519_sk\r\n") && Asks(@"identityfile ~\.ssh\id_ed25519_sk"), "these may ask");
        Check(Asks("host gpu", true) && Asks("identityagent SSH_AUTH_SOCK", true) && !Asks("identityagent none", true), "which agent");
        Check(!Asks(@"identityagent \\.\pipe\openssh-ssh-agent") && !Asks("identityagent //./pipe/openssh-ssh-agent"), "Windows' own agent by name");
        Equal(RemoteSsh.Asking("proxyjump a,me@b:22", false, Home).Jumps, ["a", "me@b:22"], "servers on the way");
        Check(RemoteSsh.ServiceRuns("SERVICE_NAME: ssh-agent\r\n        TYPE               : 10  WIN32_OWN_PROCESS\r\n        STATE              : 4  RUNNING\r\n        WAIT_HINT          : 0x0\r\n"), "agent service runs");
        Check(!RemoteSsh.ServiceRuns("SERVICE_NAME: ssh-agent\r\n        TYPE               : 10  WIN32_OWN_PROCESS\r\n        STATUS             : 1  STOPPED\r\n        WIN32_EXIT_CODE    : 1077  (0x435)\r\n") && !RemoteSsh.ServiceRuns(""), "agent service is stopped");

        foreach (var (text, trouble) in new[]
        {
            ("me@gpu: Permission denied (publickey,password).", RemoteTrouble.KeyNeeded), ("Host key verification failed.", RemoteTrouble.NewServer),
            ("@ WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED! @\r\nHost key verification failed.", RemoteTrouble.ChangedServer),
            ("ssh: Could not resolve hostname gpu: No such host is known. ", RemoteTrouble.UnknownName), ("Bad owner or permissions on C:\\\\Users\\\\me/.ssh/config", RemoteTrouble.BadConfig),
            ("ssh: connect to host 10.0.0.2 port 22: Connection refused", RemoteTrouble.Unreachable), ("ssh: connect to host x port 22: Connection timed out", RemoteTrouble.Unreachable),
        }) Equal(RemoteSsh.TroubleIn(text), trouble, text);
    }

    private void States()
    {
        var now = DateTime.UtcNow;
        var reading = new RemoteReading { MemoryUsed = 1, MemoryTotal = 4 };
        const string good = "@@glass gpu\nnone\n@@glass end";
        Check(RemoteSsh.Judge(new(0, good, ""), false) is { Reading: not null, Trouble: null } && RemoteSsh.Judge(new(0, good, ""), true).Trouble == RemoteTrouble.AsksFirst, "a reading");
        Check(RemoteSsh.Judge(new(-1, "", "", true), false).Trouble == RemoteTrouble.Unreachable && RemoteSsh.Judge(new(1, "", "Permission denied"), false).Trouble == RemoteTrouble.Unreadable
            && RemoteSsh.Judge(new(255, "", "x: Permission denied (publickey)."), false).Trouble == RemoteTrouble.KeyNeeded, "whose failure it was");

        var box = RemoteBoxStore.After(new(Busy: true), new(reading, null), now);
        Check(box is { Trouble: null, Busy: false } && box.Fresh(now.AddHours(1)) && box.NextTry <= now, "read");
        box = RemoteBoxStore.After(box, new(null, RemoteTrouble.Unreachable), now.AddMinutes(4));
        Check(box.Reading == reading && !box.Fresh(now) && box.Note(now.AddMinutes(4)) == "can't be reached, 4m old", "old numbers say so");
        Equal((box.NextTry - now).TotalMinutes, 5.0, "tries again a minute later");
        for (var i = 0; i < 40; i++) box = RemoteBoxStore.After(box, new(null, RemoteTrouble.Unreachable), now);
        Equal((box.NextTry - now).TotalMinutes, 5.0, "at most five minutes apart");
        Equal(RemoteBoxStore.After(new(), new(null, RemoteTrouble.KeyNeeded), now).NextTry, DateTime.MaxValue, "a refused key isn't tried again");
        Equal(new RemoteBox(Trouble: RemoteTrouble.KeyNeeded).Note(now), "needs a key", "never read");
        Check(!RemoteBoxStore.IsDue(box, false, now) && RemoteBoxStore.IsDue(box, true, now) && RemoteBoxStore.IsDue(box, false, box.NextTry) && RemoteBoxStore.IsDue(new(), false, now), "a click doesn't wait for the next try");
        box = RemoteBoxStore.After(new(), new(reading, RemoteTrouble.AsksFirst), now);
        Check(box.NextTry == DateTime.MaxValue && box.Fresh(now.AddSeconds(30)) && !box.Fresh(now.AddMinutes(3)) && box.Note(now.AddMinutes(3)) == "checked 3m ago", "one check per click");

        var s = new RemoteBoxStore(false);
        Equal(s.Glance(now).Caption, "pick a server", "glance: none picked");
        s.ShowBoxes(new() { ["me@gpu.lab"] = new() });
        Equal(s.Glance(now).Caption, "connecting", "glance: nothing known yet");
        s.ShowBoxes(new() { ["me@gpu.lab"] = new(reading, now), ["web"] = new(Trouble: RemoteTrouble.NewServer) });
        Check(s.Glance(now) is { Caption: "web is new", Alert: true }, "glance: trouble first");
        s.ShowBoxes(new() { ["me@gpu.lab"] = new(reading, now), ["web"] = new(new() { DiskUsed = 95, DiskTotal = 100 }, now) });
        Check(s.Glance(now) is { Value: "95", Caption: "web disk", Alert: true }, "glance: a full disk");
        s.ShowBoxes(new() { ["me@gpu.lab"] = new(reading, now), ["key"] = new(reading, now.AddHours(-1), RemoteTrouble.AsksFirst) });
        Check(s.Glance(now) is { Value: "25", Caption: "gpu memory", Alert: false }, "glance: the busiest");
        s.Apply("gone", new(reading, null), now);
        Check(!s.Boxes.ContainsKey("gone"), "an answer from a server that was removed meanwhile");
        s.Remove("me@gpu.lab");
        Equal(s.Hosts, ["key"], "removing");
        Equal(s.Glance(now).Caption, "key isn't connected", "glance: waits for a click");
        Check(new RemoteBoxStore(true).Glance(now) is { Unit: "%", Caption: "gpu-box gpu" }, "glance: sample");
    }
}
