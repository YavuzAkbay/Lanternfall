// CaptionTranslator.cs - auto-translated YouTube captions, done on our side. YouTube's own caption translation (timedtext
// &tlang=) answers HTTP 429 to every client we use, so the original track is fetched as usual and its text is sent to a
// translation service: Google Translate's free web endpoint (no setup, the default), DeepL with the user's own API key,
// or Bergamot on this PC (BergamotModels + BergamotHost: a local neural model, no network at all after the model
// download). Each distinct caption line is translated once (YouTube's auto-captions repeat every line in two rolling
// cues) and the cues keep their own timings. Caption text leaves the PC only when the user picks a cloud translation.
// C# 5 only.
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;

namespace SeleneBrowser
{
    /// <summary>Google Translate's free endpoint is refusing this PC for now (its bot check). Usually lifts after a few hours.</summary>
    public sealed class TranslationBlocked : Exception
    {
        public TranslationBlocked() : base("Google Translate is refusing requests from this PC for now.") { }
    }

    public static class CaptionTranslator
    {
        public const string Google = "google", DeepL = "deepl", Bergamot = "bergamot", Off = "off";

        // code (as the player uses it) -> name; the DeepL column is its target code, or null when DeepL has no such target
        private static readonly string[][] Langs =
        {
            new[] { "ar", "Arabic", "AR" }, new[] { "bg", "Bulgarian", "BG" }, new[] { "zh-CN", "Chinese (Simplified)", "ZH-HANS" },
            new[] { "zh-TW", "Chinese (Traditional)", "ZH-HANT" }, new[] { "hr", "Croatian", null }, new[] { "cs", "Czech", "CS" },
            new[] { "da", "Danish", "DA" }, new[] { "nl", "Dutch", "NL" }, new[] { "en", "English", "EN-US" },
            new[] { "et", "Estonian", "ET" }, new[] { "fil", "Filipino", null }, new[] { "fi", "Finnish", "FI" },
            new[] { "fr", "French", "FR" }, new[] { "de", "German", "DE" }, new[] { "el", "Greek", "EL" },
            new[] { "he", "Hebrew", "HE" }, new[] { "hi", "Hindi", null }, new[] { "hu", "Hungarian", "HU" },
            new[] { "id", "Indonesian", "ID" }, new[] { "it", "Italian", "IT" }, new[] { "ja", "Japanese", "JA" },
            new[] { "ko", "Korean", "KO" }, new[] { "lv", "Latvian", "LV" }, new[] { "lt", "Lithuanian", "LT" },
            new[] { "ms", "Malay", null }, new[] { "no", "Norwegian", "NB" }, new[] { "pl", "Polish", "PL" },
            new[] { "pt", "Portuguese", "PT-BR" }, new[] { "ro", "Romanian", "RO" }, new[] { "ru", "Russian", "RU" },
            new[] { "sr", "Serbian", null }, new[] { "sk", "Slovak", "SK" }, new[] { "sl", "Slovenian", "SL" },
            new[] { "es", "Spanish", "ES" }, new[] { "sv", "Swedish", "SV" }, new[] { "th", "Thai", "TH" },
            new[] { "tr", "Turkish", "TR" }, new[] { "uk", "Ukrainian", "UK" }, new[] { "vi", "Vietnamese", "VI" }
        };

        /// <summary>The chosen service: bergamot (on this PC, the default while the engine can run), google, deepl
        /// (only once a key is set) or off. Only an explicit choice is stored: an untouched pref follows the default.</summary>
        public static string Service
        {
            get
            {
                string s = NomadStore.GetPref("yt.tr.service", "");
                if (s.Length == 0) return BergamotHost.Available ? Bergamot : Google;
                if (s == DeepL && DeepLKey.Length == 0) return Google;
                if (s == Bergamot && !BergamotHost.Available) return Google;
                return s == DeepL || s == Off || s == Bergamot ? s : Google;
            }
            set { NomadStore.SetPref("yt.tr.service", value == DeepL || value == Off || value == Bergamot ? value : Google); }
        }

        public static string ServiceName(string s)
        {
            return s == DeepL ? "DeepL" : s == Off ? "Off" : s == Bergamot ? "Bergamot (on-device)" : "Google Translate";
        }

        /// <summary>The user's DeepL API key ("" = none). Kept encrypted for this Windows user (DPAPI) in the YouTube prefs.</summary>
        public static string DeepLKey
        {
            get
            {
                string v = NomadStore.GetPref("yt.tr.deepl", "");
                if (v.Length == 0) return "";
                try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(v), null, DataProtectionScope.CurrentUser)); }
                catch { return ""; }
            }
            set
            {
                string k = (value ?? "").Trim();
                NomadStore.SetPref("yt.tr.deepl", k.Length == 0 ? "" :
                    Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(k), null, DataProtectionScope.CurrentUser)));
            }
        }

        /// <summary>Target languages the current service offers (code, English name), alphabetical; empty when off.</summary>
        public static List<KeyValuePair<string, string>> Languages()
        {
            List<KeyValuePair<string, string>> l = new List<KeyValuePair<string, string>>();
            string s = Service;
            if (s == Off) return l;
            foreach (string[] x in Langs)
            {
                if (s == DeepL && x[2] == null) continue;
                if (s == Bergamot && !BergamotModels.HasDirect("en", BergamotModels.TargetCode(x[0]))) continue;   // en -> X must exist
                l.Add(new KeyValuePair<string, string>(x[0], x[1]));
            }
            return l;
        }

        public static bool IsTarget(string code)
        {
            foreach (KeyValuePair<string, string> t in Languages()) if (t.Key == code) return true;
            return false;
        }

        // ------------------------------------------------------------------ VTT

        private static readonly Regex Tag = new Regex(@"<[^>]*>", RegexOptions.CultureInvariant);

        // a cue line's plain text: no <c>/<v>/timestamp tags, entities decoded, spaces tidied
        private static string Plain(string line)
        {
            string t = HttpUtility.HtmlDecode(Tag.Replace(line, ""));
            return Regex.Replace(t.Replace(' ', ' '), @"\s+", " ").Trim();
        }

        private static string Escape(string t)
        {
            return t.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        }

        private sealed class Cue { public double Start, End; public List<string> Lines = new List<string>(); public string Text = ""; }

        private static readonly Regex Timing = new Regex(@"^\s*((?:\d+:)?\d{1,2}:\d{2}\.\d{3})\s+-->\s+((?:\d+:)?\d{1,2}:\d{2}\.\d{3})", RegexOptions.CultureInvariant);

        private static double Seconds(string t)
        {
            string[] p = t.Split(':');
            double s = 0;
            foreach (string x in p) s = s * 60 + double.Parse(x, System.Globalization.CultureInfo.InvariantCulture);
            return s;
        }

        private static string Stamp(double s)
        {
            if (s < 0) s = 0;
            long ms = (long)Math.Round(s * 1000);
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}.{3:000}", ms / 3600000, ms / 60000 % 60, ms / 1000 % 60, ms % 1000);
        }

        private static List<Cue> ParseCues(string vtt)
        {
            List<Cue> cues = new List<Cue>();
            Cue cur = null;
            foreach (string raw in (vtt ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                if (raw.Length == 0) { cur = null; continue; }   // only a truly empty line ends a cue (auto-captions use " " lines inside one)
                Match m = Timing.Match(raw);
                if (m.Success) { cur = new Cue { Start = Seconds(m.Groups[1].Value), End = Seconds(m.Groups[2].Value) }; cues.Add(cur); continue; }
                if (cur != null) cur.Lines.Add(raw);
            }
            return cues;
        }

        // A run of auto-caption lines translated as one text (a sentence, or a few lines of one), shown again over the lines' own times.
        private sealed class Unit { public string Text = ""; public List<Cue> Lines = new List<Cue>(); }

        // YouTube's auto-captions roll: every cue shows the previous line above the new one (with word timings), and a 10 ms
        // cue in between repeats it. Keep only the new lines, then group them into sentences (up to 4 lines, never across a
        // pause): a translation of half a sentence can turn its meaning around ("never gonna / let you down").
        private static List<Unit> Unroll(List<Cue> cues)
        {
            List<Cue> lines = new List<Cue>();
            foreach (Cue c in cues)
            {
                if (c.End - c.Start < 0.05) continue;
                string last = "";
                for (int i = c.Lines.Count - 1; i >= 0 && last.Length == 0; i--) last = Plain(c.Lines[i]);
                if (last.Length == 0) continue;
                if (lines.Count > 0 && lines[lines.Count - 1].Text == last) { lines[lines.Count - 1].End = c.End; continue; }
                lines.Add(new Cue { Start = c.Start, End = c.End, Text = last });
            }
            for (int i = 0; i + 1 < lines.Count; i++) if (lines[i].End > lines[i + 1].Start) lines[i].End = lines[i + 1].Start;

            List<Unit> units = new List<Unit>();
            Unit u = null;
            for (int i = 0; i < lines.Count; i++)
            {
                Cue l = lines[i];
                bool bracket = l.Text.StartsWith("[", StringComparison.Ordinal) && l.Text.EndsWith("]", StringComparison.Ordinal);   // [Music]
                if (u != null && (bracket || l.Start - u.Lines[u.Lines.Count - 1].End > 2.0)) { units.Add(u); u = null; }
                if (u == null) u = new Unit();
                u.Lines.Add(l);
                u.Text = u.Text.Length == 0 ? l.Text : u.Text + " " + l.Text;
                char e = l.Text[l.Text.Length - 1];
                if (bracket || e == '.' || e == '?' || e == '!' || u.Lines.Count >= 4) { units.Add(u); u = null; }
            }
            if (u != null) units.Add(u);
            return units;
        }

        // A unit's translation shown over its lines' times: two lines at a time, the words shared out by the source's length.
        private static void EmitUnit(StringBuilder sb, Unit u, string translated)
        {
            List<Cue> parts = new List<Cue>();
            for (int i = 0; i < u.Lines.Count; i += 2)
            {
                Cue a = u.Lines[i], b = i + 1 < u.Lines.Count ? u.Lines[i + 1] : a;
                parts.Add(new Cue { Start = a.Start, End = b.End, Text = a == b ? a.Text : a.Text + " " + b.Text });
            }
            // Japanese, Chinese, Thai: hardly any spaces, so the text is shared out by characters (at punctuation when close)
            string[] words = translated.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            bool byChar = parts.Count > 1 && words.Length < parts.Count * 3;
            int count = byChar ? translated.Length : words.Length;
            int total = 0;
            foreach (Cue p in parts) total += Math.Max(1, p.Text.Length);
            int taken = 0, acc = 0;
            for (int k = 0; k < parts.Count; k++)
            {
                acc += Math.Max(1, parts[k].Text.Length);
                int upTo = k == parts.Count - 1 ? count : (int)Math.Round(count * (double)acc / total);
                upTo = Math.Max(taken, Math.Min(count, upTo));
                if (byChar && k < parts.Count - 1)
                    for (int j = upTo; j > taken && j > upTo - 8; j--)
                        if ("。、，！？,.!? ".IndexOf(translated[j - 1]) >= 0) { upTo = j; break; }
                string text = byChar ? translated.Substring(taken, upTo - taken).Trim() : string.Join(" ", words, taken, upTo - taken);
                taken = upTo;
                if (text.Length == 0) { if (k > 0) continue; text = translated; }
                sb.Append(Stamp(parts[k].Start)).Append(" --> ").Append(Stamp(parts[k].End)).Append('\n').Append(Escape(text)).Append("\n\n");
            }
        }

        /// <summary>Translates a WebVTT track into tl (a code from Languages()); src is the track's own language code
        /// ("en-US", "zh-Hans-CN"...) as the on-device engine needs it. Throws when the service fails.</summary>
        public static string TranslateVtt(string vtt, string tl, string src)
        {
            string service = Service;
            if (service == Off) throw new InvalidOperationException("Caption translation is off.");
            if (!IsTarget(tl)) throw new ArgumentException("Unknown language " + tl);
            List<Cue> cues = ParseCues(vtt);
            bool rolling = (vtt ?? "").IndexOf("<c>", StringComparison.Ordinal) >= 0 || (vtt ?? "").IndexOf("<c.", StringComparison.Ordinal) >= 0;
            List<Unit> units = new List<Unit>();
            if (rolling) units = Unroll(cues);
            else
                foreach (Cue c in cues)
                {
                    // a written track: one cue = one text (its lines belong to one sentence or two short ones)
                    List<string> parts = new List<string>();
                    foreach (string l in c.Lines) { string p = Plain(l); if (p.Length > 0) parts.Add(p); }
                    if (parts.Count == 0) continue;
                    Unit u = new Unit { Text = string.Join(" ", parts.ToArray()) };
                    c.Text = u.Text;
                    u.Lines.Add(c);
                    units.Add(u);
                }

            List<string> unique = new List<string>();
            HashSet<string> seen = new HashSet<string>();
            foreach (Unit u in units) if (seen.Add(u.Text)) unique.Add(u.Text);
            Dictionary<string, string> tr;
            if (service == DeepL) tr = ViaDeepL(unique, tl);
            else if (service == Bergamot) tr = ViaBergamot(unique, src, tl);
            else
            {
                try { tr = ViaGoogle(unique, tl); }
                catch (TranslationBlocked)
                {
                    // Google is refusing this PC: the on-device engine takes over when it can (the user's exact
                    // "auto-translated captions that never appear" case)
                    List<BergamotModels.Pair> path = BergamotModels.PathFor(BergamotModels.SourceCode(src), BergamotModels.TargetCode(tl));
                    if (!BergamotHost.Available || path.Count == 0) throw;
                    BergamotModels.Say("Google Translate is refusing this PC \u2014 translating the captions on this PC instead.");
                    tr = ViaBergamot(unique, src, tl);
                }
            }

            StringBuilder sb = new StringBuilder("WEBVTT\n\n");
            foreach (Unit u in units)
            {
                string t;
                if (!tr.TryGetValue(u.Text, out t) || t.Length == 0) t = u.Text;
                EmitUnit(sb, u, t);
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------------ services

        // Google Translate's free web endpoint (the one its browser widgets use). Lines go joined by newlines, a batch at a
        // time; a batch whose answer does not split back into the same number of lines is retried line by line.
        private static Dictionary<string, string> ViaGoogle(List<string> lines, string tl)
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            string target = tl == "he" ? "iw" : tl;
            // One request at a time, and few of them: bursts get this PC sent to Google's bot check (google.com/sorry), which
            // then refuses every request for hours. Big batches (the endpoint takes ~5000 characters), no per-line retries.
            foreach (List<string> batch in Batches(lines, 4500, 150))
            {
                // a blank line between texts: Google keeps paragraphs apart (a single newline lets words drift across)
                List<string> got = GoogleCall(string.Join("\n\n", batch.ToArray()), target);
                if (got.Count == batch.Count) for (int i = 0; i < batch.Count; i++) d[batch[i]] = got[i].Trim();
                // (when the answer does not split back one for one, those lines keep their original text)
            }
            return d;
        }

        // after Google's bot check answered once, leave it alone for a while: every further try only extends the block
        private static DateTime googleBlockedUntil = DateTime.MinValue;

        /// <summary>True while Google Translate is refusing this PC (for the player's message).</summary>
        public static bool GoogleBlocked { get { return DateTime.UtcNow < googleBlockedUntil; } }

        private static List<string> GoogleCall(string text, string tl)
        {
            if (DateTime.UtcNow < googleBlockedUntil) throw new TranslationBlocked();
            try { return GoogleCallOnce(text, tl); }
            catch (TranslationBlocked) { googleBlockedUntil = DateTime.UtcNow.AddMinutes(20); throw; }
        }

        private static List<string> GoogleCallOnce(string text, string tl)
        {
            Dictionary<string, string> h = new Dictionary<string, string>();
            h["Content-Type"] = "application/x-www-form-urlencoded; charset=utf-8";
            h["User-Agent"] = Http.WebUA;
            string json;
            try
            {
                json = Http.Send("POST", "https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl=" + Uri.EscapeDataString(tl) + "&dt=t",
                    "q=" + Uri.EscapeDataString(text), h, 20000);
            }
            catch (HttpFail f)
            {
                // (a blocked PC is redirected to google.com/sorry, which answers 429)
                if (f.Status == 429 || f.Status == 403) throw new TranslationBlocked();
                throw;
            }
            if (json.TrimStart().StartsWith("<", StringComparison.Ordinal)) throw new TranslationBlocked();   // an HTML bot-check page
            // [[["translated","source",...],...],...]: the sentences in order; newlines survive inside them
            StringBuilder all = new StringBuilder();
            object[] root = Jx.Parse(json) as object[];
            object[] segs = root != null && root.Length > 0 ? root[0] as object[] : null;
            if (segs == null) throw new Exception("Google Translate gave an unexpected answer.");
            foreach (object s in segs)
            {
                object[] seg = s as object[];
                if (seg != null && seg.Length > 0 && seg[0] is string) all.Append((string)seg[0]);
            }
            List<string> lines = new List<string>();
            foreach (string l in all.ToString().Replace("\r", "").Split('\n')) if (l.Trim().Length > 0) lines.Add(l);
            return lines;
        }

        // DeepL: up to 50 texts per request, answered one for one
        private static Dictionary<string, string> ViaDeepL(List<string> lines, string tl)
        {
            string key = DeepLKey, code = null;
            foreach (string[] x in Langs) if (x[0] == tl) code = x[2];
            if (key.Length == 0 || code == null) throw new InvalidOperationException("DeepL is not set up.");
            string host = key.EndsWith(":fx", StringComparison.Ordinal) ? "https://api-free.deepl.com" : "https://api.deepl.com";
            Dictionary<string, string> h = new Dictionary<string, string>();
            h["Content-Type"] = "application/x-www-form-urlencoded; charset=utf-8";
            h["Authorization"] = "DeepL-Auth-Key " + key;
            Dictionary<string, string> d = new Dictionary<string, string>();
            foreach (List<string> batch in Batches(lines, 20000, 50))
            {
                StringBuilder body = new StringBuilder("target_lang=" + code + "&preserve_formatting=1");
                foreach (string t in batch) body.Append("&text=").Append(Uri.EscapeDataString(t));
                string json;
                try { json = Http.Send("POST", host + "/v2/translate", body.ToString(), h, 30000); }
                catch (HttpFail f)
                {
                    if (f.Status == 403) throw new Exception("DeepL did not accept the API key.");
                    if (f.Status == 456) throw new Exception("The DeepL monthly limit is used up.");
                    throw;
                }
                System.Collections.IList got = Jx.L(Jx.Get(Jx.Parse(json), "translations"));
                for (int i = 0; i < batch.Count && i < got.Count; i++) d[batch[i]] = Jx.Str(got[i], "text");
            }
            return d;
        }

        // On-device translation with the Bergamot engine (BergamotHost): the lines are translated by a local neural
        // model, nothing leaves the PC. The first use of a language pair downloads its models (~20-45 MB, kept forever);
        // a source without a model to English is unreachable (the UI hides those targets).
        private static Dictionary<string, string> ViaBergamot(List<string> lines, string src, string tl)
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            string from = BergamotModels.SourceCode(src), to = BergamotModels.TargetCode(tl);
            if (from.Length == 0 || to.Length == 0 || from == to)
            {
                foreach (string l in lines) d[l] = l;
                return d;
            }
            List<BergamotModels.Pair> path = BergamotModels.PathFor(from, to);
            if (path.Count == 0) throw new Exception("No on-device model for " + from + " captions.");
            if (!BergamotModels.Downloaded(path))
            {
                long mb = BergamotModels.Bytes(path) / 1048576;
                BergamotModels.Ensure(path, delegate(long doneB, long totalB)
                { BergamotModels.Say("Downloading the translation model (" + mb + " MB, one time only)\u2026 " + Pct(doneB, totalB) + "%"); });
            }
            string name = "";
            foreach (string[] x in Langs) if (x[0] == tl) name = x[1];
            string[] got = BergamotHost.Translate(lines.ToArray(), from, to, path, 900000, delegate(int doneL, int totalL)
            { BergamotModels.Say("Translating captions" + (name.Length > 0 ? " to " + name : "") + " on this PC\u2026 " + Pct(doneL, totalL) + "%"); });
            for (int i = 0; i < lines.Count && i < got.Length; i++) d[lines[i]] = got[i].Trim();
            return d;
        }

        private static int Pct(long done, long total) { return total <= 0 ? 100 : (int)Math.Min(100L, done * 100 / total); }

        private static IEnumerable<List<string>> Batches(List<string> lines, int maxChars, int maxCount)
        {
            List<string> cur = new List<string>();
            int chars = 0;
            foreach (string l in lines)
            {
                if (cur.Count > 0 && (chars + l.Length + 1 > maxChars || cur.Count >= maxCount)) { yield return cur; cur = new List<string>(); chars = 0; }
                cur.Add(l);
                chars += l.Length + 1;
            }
            if (cur.Count > 0) yield return cur;
        }
    }
}
