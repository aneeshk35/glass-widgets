using System.Globalization;
using System.Text;

namespace GlassWidgets.Features.Upkeep;

/// <summary>
/// The app's side of the exchange with the hook script, in a folder only this user can open:
///   alive        written by the app while it takes questions: its process id, start time and a random word
///   ID.ask       a question: a first line with the same id and word, then what Claude Code sent
///   ID.wait      there for as long as the script waits; Windows deletes it when the script ends or is stopped
///   ID.seen      the app has the question
///   ID.answer    the decision, bound to that id and word: allow, deny, or none
/// Any thread.
/// </summary>
public sealed class ApprovalBox(string folder)
{
    /// <summary>Bytes in one question. A file being written can be large; more than this is left to Claude Code.</summary>
    public const int Most = 8 << 20;
    /// <summary>Seconds the script waits at most, and how long it gives the app to notice.</summary>
    public const int ScriptLimit = 300, SeenLimit = 8;

    public enum Reply { None, Allow, Deny }

    private readonly Lock _gate = new();
    private readonly HashSet<string> _known = [];
    private string? _word;

    private string At(string name) => Path.Combine(folder, name);

    /// <summary>Starts taking questions. False when the folder can't be used.</summary>
    public bool Open()
    {
        lock (_gate)
        {
            if (_word != null && File.Exists(At("alive"))) return true;
            Sweep(all: true);
            _known.Clear();
            var word = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            using var me = System.Diagnostics.Process.GetCurrentProcess();
            var note = string.Create(CultureInfo.InvariantCulture, $"1 {me.Id} {me.StartTime.ToFileTimeUtc()} {word}\n");
            _word = AppPaths.WriteSafely(At("alive"), Encoding.ASCII.GetBytes(note)) ? word : null;
            return _word != null;
        }
    }

    /// <summary>Stops. Scripts that still wait notice within a second and leave the question to Claude Code.</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_word == null) return;
            _word = null;
            Delete("alive");
            _known.Clear();
        }
    }

    /// <summary>Questions that arrived since the last time.</summary>
    public List<(string Id, byte[] Request)> Take()
    {
        lock (_gate)
        {
            List<(string, byte[])> found = [];
            if (_word == null) return found;
            foreach (var path in Files("*.ask"))
            {
                var id = Path.GetFileNameWithoutExtension(path);
                if (_known.Contains(id) || !IsId(id)) continue;
                var data = Folders.Read(path, Most + 256);
                var end = data == null ? -1 : data.AsSpan().IndexOf((byte)'\n');
                // Not one of this run's, or nobody waits for it any more.
                if (end < 0 || Encoding.ASCII.GetString(data!, 0, end) != $"1 {id} {_word}" || !IsWaiting(id)) { Forget(id); continue; }
                _known.Add(id);
                AppPaths.WriteSafely(At(id + ".seen"), []);
                found.Add((id, data![(end + 1)..]));
            }
            return found;
        }
    }

    public bool IsWaiting(string id) => File.Exists(At(id + ".wait"));

    /// <summary>Answers one question. The only place a decision is written.</summary>
    public bool Answer(string id, Reply reply)
    {
        lock (_gate)
        {
            if (_word == null || !_known.Remove(id)) return false;
            if (!IsWaiting(id)) { Forget(id); return false; }
            // Gone first, or the next look would take it for a new question.
            Delete(id + ".ask");
            return AppPaths.WriteSafely(At(id + ".answer"), Encoding.ASCII.GetBytes($"1 {id} {_word} {reply.ToString().ToLowerInvariant()}\n"));
        }
    }

    /// <summary>Clears what a stopped script left behind.</summary>
    public void Drop(string id) { lock (_gate) { _known.Remove(id); Forget(id); } }

    /// <summary>Removes files nobody uses any more: every one, or those older than a script can wait.</summary>
    public void Sweep(bool all = false)
    {
        foreach (var path in Files("*").Where(f => all || Path.GetFileName(f) != "alive"))
            try { if (all || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromSeconds(ScriptLimit * 2)) File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void Forget(string id) { foreach (var end in new[] { ".ask", ".seen", ".answer" }) Delete(id + end); }

    private void Delete(string name) { try { File.Delete(At(name)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }

    private string[] Files(string pattern) { try { return Directory.GetFiles(folder, pattern); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; } }

    private static bool IsId(string s) => s.Length == 32 && s.All(char.IsAsciiHexDigitLower);
}
