// Checks for the on-device (Bergamot) caption translation: the model catalog, the YouTube->Bergamot code mapping,
// the pivot path logic, the LocalServer routes that feed the engine page, and - against the real engine - a live
// translation (the en->tr model downloads once into %LOCALAPPDATA%\Lanternfall, ~21 MB, and is reused afterwards).
// Needs network for the first run and the WebView2 runtime. The user's YouTube prefs are never touched: the service
// plumbing is exercised through BergamotHost/CaptionTranslator internals via reflection. C# 5 only. Compiled against
// the real, built SeleneBrowser.dll - the production code is not copied here.
using System;
using System.Collections.Generic;
using System.Reflection;
using SeleneBrowser;

namespace SeleneBrowser.BergamotCheck
{
    public static class Check
    {
        static int assertions;

        static void True(bool value, string why)
        {
            if (!value) throw new Exception(why);
            assertions++;
        }

        static void Equal(object expected, object actual, string why)
        {
            if (!Equals(expected, actual)) throw new Exception(why + ": expected <" + expected + ">, got <" + actual + ">");
            assertions++;
        }

        static BergamotModels.Pair Pair(string folder)
        {
            BergamotModels.Pair p = BergamotModels.Get(folder);
            if (p == null) throw new Exception("catalog is missing pair " + folder);
            return p;
        }

        static Dictionary<string, string> ViaBergamot(List<string> lines, string src, string tl)
        {
            MethodInfo m = typeof(CaptionTranslator).GetMethod("ViaBergamot", BindingFlags.Static | BindingFlags.NonPublic);
            if (m == null) throw new Exception("CaptionTranslator.ViaBergamot is missing");
            return (Dictionary<string, string>)m.Invoke(null, new object[] { lines, src, tl });
        }

        // Http, HttpFail and BergamotHost are internal: reached through reflection, like the production internals in
        // the other check suites
        static readonly Type HttpType = typeof(LocalServer).Assembly.GetType("SeleneBrowser.Http");
        static readonly Type HttpFailType = typeof(LocalServer).Assembly.GetType("SeleneBrowser.HttpFail");
        static readonly Type HostType = typeof(LocalServer).Assembly.GetType("SeleneBrowser.BergamotHost");

        static int HttpFailStatus(Exception e)
        {
            while (e != null && e.GetType() != HttpFailType && e.GetType().BaseType != HttpFailType)
            {
                if (e.InnerException == null) throw e;
                e = e.InnerException;   // reflection wraps: TargetInvocationException -> HttpFail
            }
            if (e == null) throw new Exception("no exception status");
            FieldInfo f = HttpFailType.GetField("Status");
            if (f == null) throw new Exception("HttpFail.Status is missing");
            return (int)f.GetValue(e);
        }

        static string HttpGet(string url, int timeoutMs)
        {
            MethodInfo m = HttpType.GetMethod("Get", BindingFlags.Static | BindingFlags.Public);
            if (m == null) throw new Exception("Http.Get is missing");
            return (string)m.Invoke(null, new object[] { url, timeoutMs });
        }

        static bool HostAvailable()
        {
            PropertyInfo p = HostType.GetProperty("Available", BindingFlags.Static | BindingFlags.Public);
            if (p == null) throw new Exception("BergamotHost.Available is missing");
            return (bool)p.GetValue(null, null);
        }

        static string[] HostTranslate(object[] args)
        {
            MethodInfo m = HostType.GetMethod("Translate", BindingFlags.Static | BindingFlags.Public);
            if (m == null) throw new Exception("BergamotHost.Translate is missing");
            return (string[])m.Invoke(null, args);
        }

        public static int Main()
        {
            // ---- catalog: file names derive from the folder, sizes are present
            BergamotModels.Pair tr = Pair("en-tr");
            True(BergamotModels.HasDirect("en", "tr"), "en->tr is a direct pair");
            True(BergamotModels.HasDirect("tr", "en"), "tr->en is a direct pair");
            True(!BergamotModels.HasDirect("en", "en"), "en->en is not a pair");
            True(!BergamotModels.HasDirect("en", "fil"), "Filipino has no model");

            string[] files = BergamotModels.FileNames(tr);
            Equal("model.entr.intgemm.alphas.bin", files[0], "en-tr model file name");
            Equal("lex.50.50.entr.s2t.bin", files[1], "en-tr shortlist file name");
            Equal("vocab.entr.spm", files[2], "en-tr vocab file name");
            Equal(3, files.Length, "en-tr has one vocab");
            Equal(17141051L + 3261300L + 798793L, BergamotModels.Total(tr), "en-tr total size");

            string[] zhFiles = BergamotModels.FileNames(Pair("en-zh-Hant"));
            Equal(4, zhFiles.Length, "the Chinese pairs carry src and trg vocabs");
            Equal("srcvocab.enzh_hant.spm", zhFiles[2], "zh-Hant src vocab name");
            Equal("trgvocab.enzh_hant.spm", zhFiles[3], "zh-Hant trg vocab name");
            Equal("model.zh_hanten.intgemm.alphas.bin", BergamotModels.FileNames(Pair("zh-Hant-en"))[0], "zh-Hant-en model name");

            // every catalogued pair must have plausible names and sizes (a typo would 404 on first use)
            foreach (string folder in new[] { "af-en", "ja-en", "ko-en", "en-ja", "en-ko", "en-zh", "zh-en", "hbs-en", "en-hr", "no-en", "en-no" })
                True(BergamotModels.Total(Pair(folder)) > 1000000, folder + " has sizes");

            // ---- path: direct, pivot through English, none
            List<BergamotModels.Pair> p1 = BergamotModels.PathFor("en", "tr");
            Equal(1, p1.Count, "en->tr is direct");
            Equal("en-tr", p1[0].Folder, "en->tr folder");
            List<BergamotModels.Pair> p2 = BergamotModels.PathFor("ja", "tr");
            Equal(2, p2.Count, "ja->tr pivots through English");
            Equal("ja-en", p2[0].Folder, "ja->tr first leg");
            Equal("en-tr", p2[1].Folder, "ja->tr second leg");
            Equal(0, BergamotModels.PathFor("hr", "tr").Count, "hr->tr is unreachable (no hr-en model)");
            Equal(0, BergamotModels.PathFor("en", "xx").Count, "unknown target is unreachable");
            Equal(0, BergamotModels.PathFor("", "tr").Count, "empty source is unreachable");
            Equal(0, BergamotModels.PathFor("en", "en").Count, "en->en needs no translation");

            // ---- code mapping: caption track codes and target codes to Bergamot codes
            Equal("en", BergamotModels.SourceCode("en-US"), "track codes reduce to their base language");
            Equal("en", BergamotModels.SourceCode("en"), "plain codes pass through");
            Equal("pt", BergamotModels.SourceCode("pt-BR"), "pt-BR maps to pt");
            Equal("zh", BergamotModels.SourceCode("zh-Hans-CN"), "Hans maps to zh");
            Equal("zh-Hant", BergamotModels.SourceCode("zh-Hant-TW"), "Hant maps to zh-Hant");
            Equal("zh-Hant", BergamotModels.SourceCode("zh-TW"), "zh-TW maps to zh-Hant");
            Equal("hbs", BergamotModels.SourceCode("sr"), "Serbian is covered by the Serbo-Croatian model");
            Equal("", BergamotModels.SourceCode("fil"), "Filipino has no model");
            Equal("ko", BergamotModels.SourceCode("ko-KR"), "ko-KR maps to ko");
            Equal("zh", BergamotModels.TargetCode("zh-CN"), "target zh-CN maps to zh");
            Equal("zh-Hant", BergamotModels.TargetCode("zh-TW"), "target zh-TW maps to zh-Hant");
            Equal("", BergamotModels.TargetCode("fil"), "target Filipino has no model");
            Equal("tr", BergamotModels.TargetCode("tr"), "target tr passes through");

            // the model is not there before the live part downloads it (fresh machines: the folder does not exist yet)
            bool wasDownloaded = BergamotModels.Downloaded(p1);

            // ---- LocalServer routes for the engine page, worker and models
            True(LocalServer.Start(), "LocalServer starts");
            string base_ = LocalServer.BaseUrl;
            string page = HttpGet(base_ + "/bergamot/host.html", 15000);
            True(page.Contains("/bergamot/worker/translator-worker.js"), "host page boots the vendored worker");
            True(page.Contains("loadTranslationModel"), "host page loads models into the engine");
            string js = HttpGet(base_ + "/bergamot/worker/translator-worker.js", 15000);
            True(js.Contains("BlockingService"), "the engine worker is served");
            string manifest = HttpGet(base_ + "/bergamot/model/en-tr/manifest.json", 15000);
            True(manifest.Contains("model.entr.intgemm.alphas.bin") && manifest.Contains("lex.50.50.entr.s2t.bin") && manifest.Contains("vocab.entr.spm"),
                "the manifest mirrors the catalog");
            True(manifest.IndexOf("vocabs", StringComparison.Ordinal) > 0, "the manifest lists the vocabs");
            try { HttpGet(base_ + "/bergamot/model/no-such/manifest.json", 15000); True(false, "an unknown pair must 404"); }
            catch (Exception e) { Equal(404, HttpFailStatus(e), "an unknown pair 404s"); }
            try { HttpGet(base_ + "/bergamot/model/en-tr/..%2F..%2Fsecret.txt", 15000); True(false, "path traversal must 404"); }
            catch (Exception e) { Equal(404, HttpFailStatus(e), "path traversal 404s"); }
            try { HttpGet(base_ + "/bergamot/worker/bergamot-translator-worker.js", 15000); assertions++; }
            catch (Exception) { True(false, "the emscripten glue is served"); }
            try { HttpGet(base_ + "/bergamot/worker/nope.js", 15000); True(false, "an unknown engine file must 404"); }
            catch (Exception e) { Equal(404, HttpFailStatus(e), "an unknown engine file 404s"); }

            // ---- live: the real engine translates (downloads the en->tr model on first use, ~21 MB)
            True(HostAvailable(), "the engine files and the WebView2 runtime are present");
            long[] dl = new long[2];
            BergamotModels.Ensure(p1, delegate(long done, long total) { dl[0] = done; dl[1] = total; });
            Equal(dl[1], dl[0], "the model download completed");
            Console.WriteLine("bergamot: model on disk: " + BergamotModels.Bytes(p1) + " bytes");
            // 30 lines = two chunks, so the progress reporting is exercised too
            List<string> lineList = new List<string>();
            lineList.Add("Hello world.");
            for (int i = 1; i <= 29; i++) lineList.Add("This is sentence number " + i + " of the on-device translation check.");
            string[] lines = lineList.ToArray();
            long[] progress = new long[2];
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            string[] got = HostTranslate(new object[] { lines, "en", "tr", p1, 900000,
                new Action<int, int>(delegate(int done, int total) { progress[0] = done; progress[1] = total; }) });
            sw.Stop();
            Equal(lines.Length, got.Length, "one answer per line");
            foreach (string t in got) True(!string.IsNullOrWhiteSpace(t), "no empty translations");
            True(got[0] != lines[0], "the English line was translated (Turkish: " + got[0] + ")");
            True(progress[0] == progress[1] && progress[1] >= lines.Length, "progress reached the end");
            Console.WriteLine("bergamot: en->tr sample: " + got[0] + " / " + got[1]);
            Console.WriteLine("bergamot: " + lines.Length + " lines in " + sw.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s (" + (sw.Elapsed.TotalMilliseconds / lines.Length).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " ms per line, warm engine)");

            // ---- the service default: on-device while the engine can run, unless the user picked one explicitly
            if (NomadStore.GetPref("yt.tr.service", "").Length == 0)
                Equal(HostAvailable() ? CaptionTranslator.Bergamot : CaptionTranslator.Google, CaptionTranslator.Service,
                    "an untouched pref follows the on-device default");

            // ---- plumbing: CaptionTranslator.ViaBergamot maps, downloads, translates line for line (model is cached now)
            Dictionary<string, string> d = ViaBergamot(new List<string>(lines), "en-US", "tr");
            Equal(lines.Length, d.Count, "every unique line comes back");
            True(d[lines[0]].Length > 0 && d[lines[0]] != lines[0], "ViaBergamot translated (Turkish: " + d[lines[0]] + ")");

            // the model is on disk now (unless it already was)
            True(BergamotModels.Downloaded(p1), "the en->tr model is downloaded after the live run");

            Console.WriteLine("bergamot: " + assertions + " checks passed" + (wasDownloaded ? " (model was already downloaded)" : " (model downloaded this run)"));
            return 0;
        }
    }
}
