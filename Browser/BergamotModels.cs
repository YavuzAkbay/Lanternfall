// BergamotModels.cs - the catalog and downloader for on-device (Bergamot) caption translation. The models are Mozilla's
// Firefox translation models (mirrored byte-for-byte at huggingface.co/midudev/firefox-translations): per language pair
// a Marian model quantized to int8 (intgemm.alphas), a lexical shortlist and one SentencePiece vocab (two for the
// Chinese pairs), ~20-45 MB together. They download once per pair into the plugin's data folder and are reused forever,
// so after the first fetch nothing ever leaves the PC. File names derive from the pair folder (see FileNames). C# 5 only.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace SeleneBrowser
{
    public static class BergamotModels
    {
        public sealed class Pair
        {
            public string Folder;                          // e.g. "en-tr": the download path and the local folder name
            public string From, To;                        // language codes (the engine keys its models by these)
            public long ModelSize, LexSize, V1Size, V2Size;   // expected sizes; V2 > 0 = srcvocab + trgvocab
        }

        // folder|from|to|modelSize|lexSize|vocabSize[|vocab2Size] - sizes verified against the mirror (see tools note below)
        private static readonly string[] Table = new string[]
        {
            "af-en|af|en|31561787|4082680|809319",
            "ar-en|ar|en|31561787|4627200|860035",
            "bg-en|bg|en|31561787|4355920|922482",
            "bn-en|bn|en|17141051|4793596|981300",
            "ca-en|ca|en|31561787|4359552|810273",
            "cs-en|cs|en|31561787|4990588|815154",
            "da-en|da|en|17141051|4489412|796018",
            "de-en|de|en|31561787|4945796|810073",
            "el-en|el|en|17141051|4295860|894960",
            "es-en|es|en|31561787|4636248|816054",
            "et-en|et|en|31561787|4625968|817574",
            "eu-en|eu|en|17141051|3738856|826064",
            "fa-en|fa|en|17141051|3896420|843153",
            "fi-en|fi|en|31561787|5195132|818770",
            "fr-en|fr|en|31561787|4824120|814404",
            "gl-en|gl|en|31561787|4367596|827023",
            "gu-en|gu|en|17141051|4197836|965143",
            "hbs-en|hbs|en|31561787|5155408|817335",
            "he-en|he|en|17141051|4636028|845177",
            "hi-en|hi|en|17141051|4605984|925436",
            "hu-en|hu|en|31561787|4847184|832895",
            "id-en|id|en|17141051|4050348|772941",
            "is-en|is|en|31561787|3951884|808315",
            "it-en|it|en|31561787|4713616|812724",
            "ja-en|ja|en|43977787|9348172|1443222",
            "kn-en|kn|en|17141051|4655776|1065636",
            "ko-en|ko|en|43977787|8617516|1410063",
            "lt-en|lt|en|17141051|4724124|807623",
            "lv-en|lv|en|17141051|4214476|815278",
            "ml-en|ml|en|17141051|5017972|1109047",
            "mr-en|mr|en|31561787|4534544|1009482",
            "ms-en|ms|en|17141051|4371896|802191",
            "nb-en|nb|en|17141051|4517876|802367",
            "nl-en|nl|en|31561787|4862412|807708",
            "no-en|no|en|17141051|4517876|802367",
            "pl-en|pl|en|31561787|4964208|821612",
            "pt-en|pt|en|31561787|4634492|816726",
            "ro-en|ro|en|17141051|4691708|800832",
            "ru-en|ru|en|31561787|4397908|952371",
            "sk-en|sk|en|17141051|4913324|808082",
            "sl-en|sl|en|31561787|4320484|803078",
            "sq-en|sq|en|17141051|4256516|820200",
            "sv-en|sv|en|17141051|4645680|793049",
            "ta-en|ta|en|31561787|4940884|1104678",
            "te-en|te|en|17141051|4815756|1056197",
            "th-en|th|en|31561787|4487056|995429",
            "tr-en|tr|en|17140836|4662492|811353",
            "uk-en|uk|en|17141051|3914120|886410",
            "ur-en|ur|en|31561787|3518528|843115",
            "vi-en|vi|en|17141051|3910184|757250",
            "zh-en|zh|en|43977787|9219192|1359697",
            "zh-Hant-en|zh-Hant|en|43849787|6385944|769669|812572",
            "en-af|en|af|31561787|3193340|809195",
            "en-ar|en|ar|31561787|3139692|863591",
            "en-az|en|az|17141051|3332384|835729",
            "en-bg|en|bg|31561787|3075948|922482",
            "en-bn|en|bn|17141051|3207488|981226",
            "en-bs|en|bs|31561787|3214628|823444",
            "en-ca|en|ca|31561787|4344092|810653",
            "en-cs|en|cs|31561787|3572436|815154",
            "en-da|en|da|17141051|3864788|795349",
            "en-de|en|de|31561787|4347672|810073",
            "en-el|en|el|17141051|2856724|896168",
            "en-es|en|es|31561787|4198436|816054",
            "en-et|en|et|31561787|3488368|817574",
            "en-eu|en|eu|31561787|3149580|820820",
            "en-fa|en|fa|17141051|3631332|843133",
            "en-fi|en|fi|31561787|3490092|818770",
            "en-fr|en|fr|31561787|4372936|814404",
            "en-gl|en|gl|31561787|3007680|827026",
            "en-gu|en|gu|17141051|3179500|965095",
            "en-he|en|he|17141051|3066048|845017",
            "en-hi|en|hi|17141051|3504820|925360",
            "en-hr|en|hr|31561787|3232644|820766",
            "en-hu|en|hu|17141051|3419024|832855",
            "en-id|en|id|17141051|3515428|773211",
            "en-is|en|is|31561787|3837564|809991",
            "en-it|en|it|31561787|4133192|812724",
            "en-ja|en|ja|43849787|4128360|796275|827144",
            "en-kn|en|kn|17141051|2808304|1065180",
            "en-ko|en|ko|43849787|6449612|791280|815353",
            "en-lt|en|lt|31561787|3421640|806827",
            "en-lv|en|lv|31561787|3359096|816287",
            "en-ml|en|ml|17141051|2532960|1109000",
            "en-mr|en|mr|31561787|2731352|1009700",
            "en-ms|en|ms|17141051|3936428|802440",
            "en-nb|en|nb|17141051|4234572|802190",
            "en-nl|en|nl|31561787|4030624|807708",
            "en-no|en|no|17141051|4234572|802190",
            "en-pl|en|pl|31561787|3540052|821612",
            "en-pt|en|pt|31561787|3970340|816726",
            "en-ro|en|ro|17141051|3739880|801522",
            "en-ru|en|ru|31561787|2774540|904455",
            "en-sk|en|sk|31561787|3356348|808888",
            "en-sl|en|sl|31561787|3428300|803212",
            "en-sr|en|sr|31561787|2542096|922599",
            "en-sv|en|sv|17141051|3948180|793868",
            "en-ta|en|ta|31561787|2746824|1097357",
            "en-te|en|te|17141051|2832156|1056424",
            "en-th|en|th|31561787|3016612|993517",
            "en-tr|en|tr|17141051|3261300|798793",
            "en-uk|en|uk|31561787|3054364|922077",
            "en-ur|en|ur|31561787|3067772|842549",
            "en-vi|en|vi|31561787|4597684|785200",
            "en-zh|en|zh|43849787|4485184|806952|772004",
            "en-zh-Hant|en|zh-Hant|43849787|4057188|803694|751671"
        };

        private const string MirrorUrl = "https://huggingface.co/midudev/firefox-translations/resolve/main/";

        private static readonly Dictionary<string, Pair> Pairs = Build();

        private static Dictionary<string, Pair> Build()
        {
            Dictionary<string, Pair> d = new Dictionary<string, Pair>(StringComparer.Ordinal);
            foreach (string row in Table)
            {
                string[] p = row.Split('|');
                if (p.Length < 6) continue;
                Pair x = new Pair();
                x.Folder = p[0]; x.From = p[1]; x.To = p[2];
                x.ModelSize = long.Parse(p[3], System.Globalization.CultureInfo.InvariantCulture);
                x.LexSize = long.Parse(p[4], System.Globalization.CultureInfo.InvariantCulture);
                x.V1Size = long.Parse(p[5], System.Globalization.CultureInfo.InvariantCulture);
                if (p.Length > 6) x.V2Size = long.Parse(p[6], System.Globalization.CultureInfo.InvariantCulture);
                d[x.Folder] = x;
            }
            return d;
        }

        public static Pair Get(string folder)
        {
            Pair x;
            return Pairs.TryGetValue(folder ?? "", out x) ? x : null;
        }

        /// <summary>True when the engine has a direct model for this code pair (Bergamot codes, e.g. "en"/"zh-Hant").</summary>
        public static bool HasDirect(string from, string to)
        {
            return from.Length > 0 && to.Length > 0 && from != to && Pairs.ContainsKey(from + "-" + to);
        }

        // models needed to translate from -> to: the direct pair, or a pivot through English (used in one engine call).
        // Empty when there is no path (the UI hides such targets).
        public static List<Pair> PathFor(string from, string to)
        {
            List<Pair> l = new List<Pair>();
            if (from.Length == 0 || to.Length == 0 || from == to) return l;
            Pair d = Get(from + "-" + to);
            if (d != null && d.From == from && d.To == to) { l.Add(d); return l; }
            if (from == "en" || to == "en") return l;
            Pair a = Get(from + "-en"), b = Get("en-" + to);
            if (a != null && b != null) { l.Add(a); l.Add(b); }
            return l;
        }

        public static long Bytes(List<Pair> path)
        {
            long t = 0;
            foreach (Pair p in path) t += Total(p);
            return t;
        }

        public static long Total(Pair p) { return p.ModelSize + p.LexSize + p.V1Size + p.V2Size; }

        private static string Suffix(string folder) { return folder.Replace("zh-Hant", "zh_hant").Replace("-", ""); }

        // the files of a pair, in the order model / shortlist / vocab(s) - the names the mirror serves and the
        // manifest at /bergamot/model/<folder>/manifest.json points at
        public static string[] FileNames(Pair p)
        {
            string s = Suffix(p.Folder);
            return p.V2Size > 0
                ? new[] { "model." + s + ".intgemm.alphas.bin", "lex.50.50." + s + ".s2t.bin", "srcvocab." + s + ".spm", "trgvocab." + s + ".spm" }
                : new[] { "model." + s + ".intgemm.alphas.bin", "lex.50.50." + s + ".s2t.bin", "vocab." + s + ".spm" };
        }

        private static long[] Sizes(Pair p) { return p.V2Size > 0 ? new[] { p.ModelSize, p.LexSize, p.V1Size, p.V2Size } : new[] { p.ModelSize, p.LexSize, p.V1Size }; }

        public static string Dir(Pair p)
        {
            string root = SeleneBrowserPlugin.DataDir;
            if (string.IsNullOrEmpty(root)) root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lanternfall");
            return Path.Combine(root, "bergamot", "models", p.Folder);
        }

        public static bool Downloaded(List<Pair> path)
        {
            foreach (Pair p in path) if (!Downloaded(p)) return false;
            return true;
        }

        public static bool Downloaded(Pair p)
        {
            try
            {
                string[] files = FileNames(p);
                long[] sizes = Sizes(p);
                for (int i = 0; i < files.Length; i++)
                {
                    FileInfo f = new FileInfo(Path.Combine(Dir(p), files[i]));
                    if (!f.Exists || f.Length != sizes[i]) return false;
                }
                return true;
            }
            catch { return false; }
        }

        // ------------------------------------------------------------- code mapping

        // a caption track's language code ("en-US", "zh-Hans-CN", "pt-BR"...) -> a Bergamot model code
        public static string SourceCode(string trackLang)
        {
            string t = (trackLang ?? "").Trim();
            if (t.Length == 0) return "";
            string low = t.ToLowerInvariant();
            if (low.StartsWith("zh"))
            {
                if (low.Contains("hant") || low.Contains("-tw") || low.Contains("-hk") || low.Contains("-mo")) return "zh-Hant";
                return "zh";
            }
            string b = t.Split('-')[0];
            if (b == "sr") return "hbs";   // no sr-en model: the Serbo-Croatian one covers it
            if (b == "fil" || b == "tl") return "";   // Filipino: no model
            return b;
        }

        // a target from CaptionTranslator.Languages ("zh-CN", "fil", "tr"...) -> a Bergamot model code
        public static string TargetCode(string yt)
        {
            if (yt == "zh-CN") return "zh";
            if (yt == "zh-TW") return "zh-Hant";
            if (yt == "fil") return "";
            return yt ?? "";
        }

        // ------------------------------------------------------------- download

        private static readonly object ensureLk = new object();

        /// <summary>Status text for the UI (download / translation progress). Fired from background threads.</summary>
        public static event Action<string> Status;

        public static void Say(string msg)
        {
            Action<string> h = Status;
            if (h != null) { try { h(msg); } catch { } }
        }

        // makes every model on the path present (downloads the missing ones, one at a time). Blocks: called from
        // background threads only. Progress: bytes fetched / bytes to fetch across the whole path.
        public static void Ensure(List<Pair> path, Action<long, long> progress)
        {
            if (path == null || path.Count == 0) return;
            lock (ensureLk)   // one download at a time; a second caller waits here and then finds the files on disk
            {
                List<string> urls = new List<string>(), dests = new List<string>();
                long[] sizes = new long[path.Count * 4];
                long total = 0;
                foreach (Pair p in path)
                {
                    string[] files = FileNames(p);
                    long[] want = Sizes(p);
                    string dir = Dir(p);
                    for (int i = 0; i < files.Length; i++)
                    {
                        string f = Path.Combine(dir, files[i]);
                        if (File.Exists(f) && new FileInfo(f).Length == want[i]) continue;
                        urls.Add(MirrorUrl + p.Folder + "/" + files[i]);
                        dests.Add(f);
                        sizes[urls.Count - 1] = want[i];
                        total += want[i];
                    }
                }
                if (urls.Count == 0) return;
                Http.Init();
                long done = 0;
                for (int i = 0; i < urls.Count; i++)
                {
                    Download(urls[i], dests[i], sizes[i], delegate(long chunk)
                    {
                        if (progress != null) progress(done + chunk, total);
                    });
                    done += sizes[i];
                    if (progress != null) progress(done, total);
                }
            }
        }

        // streamed download to <name>.part, then renamed; the size is checked so a truncated file never counts as present
        private static void Download(string url, string dest, long size, Action<long> chunk)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dest));
            string tmp = dest + ".part";
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    HttpWebRequest r = (HttpWebRequest)WebRequest.Create(url);
                    r.UserAgent = Http.WebUA;
                    r.Timeout = 60000;
                    r.ReadWriteTimeout = 60000;
                    using (HttpWebResponse resp = (HttpWebResponse)r.GetResponse())
                    using (Stream rs = resp.GetResponseStream())
                    using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                    {
                        byte[] buf = new byte[262144];
                        long pos = 0;
                        long nextReport = 0;
                        while (true)
                        {
                            int n = rs.Read(buf, 0, buf.Length);
                            if (n <= 0) break;
                            fs.Write(buf, 0, n);
                            pos += n;
                            if (pos >= nextReport) { nextReport = pos + 2097152; if (chunk != null) chunk(pos); }
                        }
                        if (size > 0 && pos != size) throw new IOException("model download incomplete (" + pos + " of " + size + " bytes)");
                    }
                    File.Move(tmp, dest);
                    return;
                }
                catch (Exception e)
                {
                    try { File.Delete(tmp); } catch { }
                    if (attempt >= 1 || e is ThreadInterruptedException) throw;
                    Thread.Sleep(2000);   // one quiet retry: the mirror occasionally stalls mid-transfer
                }
            }
        }
    }
}
