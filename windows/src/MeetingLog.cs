using System.Text;
using System.Text.Json;

namespace Jarvis
{
    /// <summary>One entry of a meeting's chat: their caption line, suggested replies, the owner's message, the AI's answer, a note.</summary>
    sealed class ChatItem
    {
        public string id { get; set; } = Guid.NewGuid().ToString("N")[..10];
        public long t { get; set; } = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        /// <summary>caption | suggest | user | ai | note</summary>
        public string kind { get; set; } = "note";
        public string text { get; set; } = "";
        public string orig { get; set; } = "";
        public string engine { get; set; } = "";
        public bool pending { get; set; }
        public List<Reply> replies { get; set; }
        /// <summary>Image URLs (https://jarvis-meet.local/&lt;meeting&gt;/&lt;file&gt;).</summary>
        public List<string> images { get; set; }
        public sealed class Reply { public string say { get; set; } = ""; public string meaning { get; set; } = ""; }
    }

    /// <summary>
    /// A meeting's saved chat: %LOCALAPPDATA%\Jarvis\meetings\&lt;yyyy-MM-dd_HHmm_app&gt;\ with chat.jsonl (one ChatItem per line,
    /// later lines with the same id replace earlier ones), context.txt (the owner's notes) and the images (screenshots, pasted).
    /// </summary>
    sealed class MeetingLog
    {
        public static readonly string Root = Path.Combine(Paths.Dir, "meetings");
        public const string Host = "jarvis-meet.local";
        public string Id { get; }
        public string Dir => Path.Combine(Root, Id);
        readonly object gate = new object();
        int images;

        MeetingLog(string id) { Id = id; }

        public static MeetingLog Create(string what)
        {
            var safe = new string((what ?? "chat").Where(c => char.IsLetterOrDigit(c) || c == ' ' || c == '-').ToArray()).Trim().Replace(' ', '-');
            if (safe.Length == 0) safe = "chat";
            if (safe.Length > 30) safe = safe[..30];
            var id = $"{DateTime.Now:yyyy-MM-dd_HHmm}_{safe}";
            var n = id; int i = 2;
            while (Directory.Exists(Path.Combine(Root, n))) n = id + "-" + i++;
            Directory.CreateDirectory(Path.Combine(Root, n));
            return new MeetingLog(n);
        }

        public static MeetingLog Open(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Contains("..") || id.Contains('/') || id.Contains('\\')) return null;
            return Directory.Exists(Path.Combine(Root, id)) ? new MeetingLog(id) : null;
        }

        /// <summary>Saved meetings, newest first: (id, title).</summary>
        public static List<(string id, string title)> List()
        {
            try
            {
                if (!Directory.Exists(Root)) return new List<(string, string)>();
                return Directory.GetDirectories(Root).Select(Path.GetFileName).OrderByDescending(x => x, StringComparer.Ordinal).Take(200)
                    .Select(id => (id, Title(id))).ToList();
            }
            catch { return new List<(string, string)>(); }
        }

        public static string Title(string id)
        {
            // 2026-11-21_1438_Google-Meet -> 21 Nov 14:38 · Google Meet
            var p = id.Split('_', 3);
            if (p.Length >= 2 && DateTime.TryParseExact(p[0] + p[1], "yyyy-MM-ddHHmm", null, System.Globalization.DateTimeStyles.None, out var d))
                return $"{d:d MMM HH:mm} · {(p.Length > 2 ? p[2].Replace('-', ' ') : "chat")}";
            return id;
        }

        public void Add(ChatItem it)
        {
            lock (gate)
            {
                try { File.AppendAllText(Path.Combine(Dir, "chat.jsonl"), J.S(it) + "\n", Encoding.UTF8); }
                catch (Exception e) { Log.Write("meeting log: " + e.Message); }
            }
        }

        public List<ChatItem> Load()
        {
            var list = new List<ChatItem>();
            var at = new Dictionary<string, int>();
            try
            {
                var f = Path.Combine(Dir, "chat.jsonl");
                if (!File.Exists(f)) return list;
                foreach (var line in File.ReadLines(f, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    ChatItem it;
                    try { it = JsonSerializer.Deserialize<ChatItem>(line); } catch { continue; }
                    if (it == null) continue;
                    if (at.TryGetValue(it.id, out var i)) list[i] = it;
                    else { at[it.id] = list.Count; list.Add(it); }
                }
            }
            catch (Exception e) { Log.Write("meeting log load: " + e.Message); }
            return list;
        }

        public string Context
        {
            get { try { var f = Path.Combine(Dir, "context.txt"); return File.Exists(f) ? File.ReadAllText(f) : ""; } catch { return ""; } }
            set { try { File.WriteAllText(Path.Combine(Dir, "context.txt"), value ?? ""); } catch { } }
        }

        /// <summary>Saves an image, returns its URL for the panel.</summary>
        public string SaveImage(byte[] data, string ext)
        {
            string name;
            lock (gate)
            {
                do name = $"img-{++images:000}.{ext}"; while (File.Exists(Path.Combine(Dir, name)));
            }
            File.WriteAllBytes(Path.Combine(Dir, name), data);
            return $"https://{Host}/{Uri.EscapeDataString(Id)}/{name}";
        }

        /// <summary>An image URL of this app back to its file (for sending it to Claude).</summary>
        public static string FileOf(string url)
        {
            var pre = $"https://{Host}/";
            if (url == null || !url.StartsWith(pre)) return null;
            var rest = Uri.UnescapeDataString(url[pre.Length..]);
            if (rest.Contains("..")) return null;
            var f = Path.Combine(Root, rest.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(f) ? f : null;
        }
    }
}
