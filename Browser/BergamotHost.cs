// BergamotHost.cs - the engine side of on-device caption translation: Mozilla's Bergamot runtime (the WASM NMT engine
// behind Firefox's built-in page translation) run in a hidden Edge WebView2 page served by LocalServer. The page owns a
// Web Worker (vendored bergamot engine, MPL-2.0) that holds the models; C# posts translation requests as web messages
// and the page answers line for line, posting progress along the way. Models are fetched by the page from
// /bergamot/model/<pair>/ (downloaded to disk by BergamotModels). The session runs on its own STA thread like
// YouTubeWeb and shuts down after a while without use (it is a whole browser process tree). Nothing leaves the PC.
// C# 5 only.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Playnite.SDK;

namespace SeleneBrowser
{
    internal static class BergamotHost
    {
        private static readonly ILogger logger = LogManager.GetLogger();

        private static readonly string[] EngineFiles = { "translator-worker.js", "bergamot-translator-worker.js", "bergamot-translator-worker.wasm" };

        // a failed start is not retried for this long (a crashed browser process is retried after a few seconds)
        private const int FailedBackoffSeconds = 15;

        private class Call
        {
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
            public string[] Lines;
            public string Error;
            public Action<int, int> Progress;
        }

        // One run of the hidden browser. Everything it owns lives here, so a session being torn down can never null out
        // the browser of the one that replaced it (see the note in YouTubeWeb).
        private class Session
        {
            public Thread Thread;
            public Dispatcher Disp;
            public HwndSource Host;
            public CoreWebView2Environment Env;
            public CoreWebView2Controller Controller;
            public CoreWebView2 Core;
            public DispatcherTimer Idle;
            public readonly ManualResetEvent Ready = new ManualResetEvent(false);
            public readonly ManualResetEvent Closed = new ManualResetEvent(false);
            public readonly Dictionary<string, Call> Calls = new Dictionary<string, Call>();
            public volatile string StartError = "";
            public volatile bool Stopped;
        }

        private static readonly object lk = new object();
        private static Session cur, closing;
        private static DateTime failedAt = DateTime.MinValue, lastUse = DateTime.MinValue;
        private static string lastStartError = "";

        private static string DllDir { get { return Path.GetDirectoryName(typeof(BergamotHost).Assembly.Location); } }

        /// <summary>The vendored engine (copied beside the DLL by build.ps1).</summary>
        public static string EngineDir { get { return Path.Combine(DllDir, "bergamot"); } }

        private static int availableCache = -1;   // -1 unknown, 0 no, 1 yes: the files and the runtime do not change while Playnite runs

        public static bool Available
        {
            get
            {
                int known = availableCache;
                if (known >= 0) return known == 1;
                bool ok;
                try
                {
                    ok = true;
                    foreach (string f in EngineFiles) if (!File.Exists(Path.Combine(EngineDir, f))) { ok = false; break; }
                    if (ok) ok = EdgeView.IsAvailable();
                }
                catch { ok = false; }
                availableCache = ok ? 1 : 0;
                return ok;
            }
        }

        /// <summary>
        /// Translates the lines from -> to (Bergamot codes) with the models of path (direct, or a pivot through
        /// English). Blocks up to timeoutMs; progress reports lines done / total. Never call it on a UI thread.
        /// </summary>
        public static string[] Translate(string[] lines, string from, string to, List<BergamotModels.Pair> path, int timeoutMs, Action<int, int> progress)
        {
            if (lines == null || lines.Length == 0) return new string[0];
            if (!Available) throw new InvalidOperationException("The on-device translation engine is not installed.");
            // waiting here on Playnite's UI thread (or our own) would freeze it; any other thread may wait
            Dispatcher here = Dispatcher.FromThread(Thread.CurrentThread);
            var app = System.Windows.Application.Current;
            if (here != null && (here == CurrentDisp() || (app != null && here == app.Dispatcher))) throw new InvalidOperationException("called on a UI thread");
            DateTime until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            Session s, prev = null;
            bool fresh = false;
            lock (lk)
            {
                if ((DateTime.UtcNow - failedAt).TotalSeconds < FailedBackoffSeconds) throw new Exception("translator failed to start: " + lastStartError);
                lastUse = DateTime.UtcNow;
                s = cur;
                if (s == null || s.Stopped)
                {
                    prev = closing;
                    s = new Session();
                    cur = s;
                    fresh = true;
                }
            }
            if (fresh)
            {
                if (prev != null) prev.Closed.WaitOne(Math.Min(8000, Remaining(until) / 2));
                BeginSession(s);
            }
            if (!s.Ready.WaitOne(Remaining(until)) || s.Core == null)
            {
                string why = s.StartError.Length > 0 ? s.StartError : "engine page did not load";
                lock (lk) { lastStartError = why; failedAt = DateTime.UtcNow; }
                StopSession(s);
                throw new Exception("translator failed to start: " + why);
            }
            string id = Guid.NewGuid().ToString("N");
            Call c = new Call();
            c.Progress = progress;
            lock (lk) s.Calls[id] = c;
            try
            {
                Dispatcher d = s.Disp;
                if (d == null || s.Stopped) throw new Exception("translator stopped");
                Dictionary<string, object> msg = new Dictionary<string, object>();
                msg["id"] = id;
                msg["action"] = "translate";
                List<object> ls = new List<object>(lines);
                msg["lines"] = ls;
                List<object> ps = new List<object>();
                foreach (BergamotModels.Pair p in path)
                {
                    Dictionary<string, object> pd = new Dictionary<string, object>();
                    pd["folder"] = p.Folder; pd["from"] = p.From; pd["to"] = p.To;
                    ps.Add(pd);
                }
                msg["pairs"] = ps;
                string json = Jx.ToJson(msg);
                d.BeginInvoke(new Action(delegate
                {
                    try
                    {
                        lastUse = DateTime.UtcNow;
                        if (s.Core == null) throw new InvalidOperationException("translator stopped");
                        s.Core.PostWebMessageAsJson(json);
                    }
                    catch (Exception ex) { c.Error = ex.Message; c.Done.Set(); }
                }));
                if (!c.Done.WaitOne(Remaining(until))) throw new Exception("timed out");
                if (c.Lines == null) throw new Exception(c.Error ?? "failed");
                return c.Lines;
            }
            finally { lock (lk) s.Calls.Remove(id); }
        }

        private static Dispatcher CurrentDisp()
        {
            lock (lk) { return cur == null ? null : cur.Disp; }
        }

        /// <summary>Closes the hidden engine view at once (frees its RAM instead of waiting for the idle timer); used
        /// when the player is left or YouTube is closed. The next translation simply starts a fresh one.</summary>
        public static void Shutdown()
        {
            Session s;
            lock (lk) s = cur;
            if (s != null) StopSession(s);
            lock (lk) { failedAt = DateTime.MinValue; lastStartError = ""; }
        }

        private static int Remaining(DateTime until)
        {
            double ms = (until - DateTime.UtcNow).TotalMilliseconds;
            return ms < 0 ? 0 : (int)ms;
        }

        private static void BeginSession(Session s)
        {
            var started = new ManualResetEvent(false);
            s.Thread = new Thread(delegate ()
            {
                s.Disp = Dispatcher.CurrentDispatcher;
                started.Set();
                s.Disp.BeginInvoke(new Action(delegate { Start(s); }));
                Dispatcher.Run();
                s.Closed.Set();
            });
            s.Thread.Name = "Lanternfall Bergamot";
            s.Thread.IsBackground = true;
            s.Thread.SetApartmentState(ApartmentState.STA);
            s.Thread.Start();
            started.WaitOne(5000);
        }

        // on the session's thread
        private static async void Start(Session s)
        {
            try
            {
                EdgeView.EnsureLoaderPath();
                // a hidden 1x1 popup window parents the WebView2 (never shown)
                var p = new HwndSourceParameters("Lanternfall Bergamot") { Width = 1, Height = 1, PositionX = -32000, PositionY = -32000 };
                p.WindowStyle = unchecked((int)0x80000000);   // WS_POPUP, not WS_VISIBLE
                p.ExtendedWindowStyle = 0x80 | 0x08000000;     // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
                s.Host = new HwndSource(p);
                string dataRoot = SeleneBrowserPlugin.DataDir;
                if (string.IsNullOrEmpty(dataRoot)) dataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lanternfall");
                string udf = Path.Combine(dataRoot, "webview2-bergamot");
                Directory.CreateDirectory(udf);
                s.Env = await CoreWebView2Environment.CreateAsync(null, udf, new CoreWebView2EnvironmentOptions());
                if (s.Stopped) { ReleaseStopped(s); return; }
                s.Controller = await s.Env.CreateCoreWebView2ControllerAsync(s.Host.Handle);
                if (s.Stopped) { ReleaseStopped(s); return; }
                s.Controller.IsVisible = false;
                CoreWebView2 core = s.Controller.CoreWebView2;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreDefaultScriptDialogsEnabled = false;
                core.WebMessageReceived += delegate (object o, CoreWebView2WebMessageReceivedEventArgs e) { OnMessage(s, e); };
                core.ProcessFailed += delegate (object o, CoreWebView2ProcessFailedEventArgs e)
                {
                    logger.Warn("SeleneBrowser: Bergamot engine process failed (" + e.ProcessFailedKind + ")");
                    FailAll(s, "the translator's browser process stopped");
                    lock (lk) { lastStartError = "browser process stopped"; failedAt = DateTime.UtcNow.AddSeconds(3 - FailedBackoffSeconds); }
                    StopSession(s);
                };
                core.NavigationCompleted += delegate (object o, CoreWebView2NavigationCompletedEventArgs e)
                {
                    if (!e.IsSuccess) s.StartError = "page failed (" + e.WebErrorStatus + ")";
                };
                s.Core = core;
                s.Idle = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
                s.Idle.Tick += delegate
                {
                    bool busy;
                    lock (lk) busy = s.Calls.Count > 0;
                    if (!busy && (DateTime.UtcNow - lastUse).TotalMinutes > 5) { logger.Info("SeleneBrowser: Bergamot engine idle, closed"); StopSession(s); }
                };
                s.Idle.Start();
                core.Navigate(LocalServer.BaseUrl + "/bergamot/host.html");
            }
            catch (Exception ex)
            {
                logger.Warn("SeleneBrowser: Bergamot engine start: " + ex.Message);
                s.StartError = ex.Message;
                s.Core = null;
                s.Ready.Set();   // wakes the waiter, which then finds the error
                StopSession(s);
            }
        }

        private static void OnMessage(Session s, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                object m = Jx.Parse(e.WebMessageAsJson);
                if (m == null) return;
                if (Jx.Get(m, "ready") != null)   // the page's boot result: ready 1/0, with the engine's error when 0
                {
                    if (Jx.Bool(m, "ready") && Jx.Bool(m, "ok"))
                    {
                        logger.Info("SeleneBrowser: Bergamot engine ready");
                        s.Ready.Set();
                    }
                    else
                    {
                        s.StartError = "engine: " + Jx.Str(m, "error");
                        logger.Warn("SeleneBrowser: Bergamot engine failed to start: " + s.StartError);
                        s.Ready.Set();
                    }
                    return;
                }
                string id = Jx.Str(m, "id");
                Call c;
                lock (lk) s.Calls.TryGetValue(id, out c);
                if (c == null) return;
                if (Jx.Bool(m, "p"))
                {
                    Action<int, int> pr = c.Progress;
                    if (pr != null)
                    {
                        int done = (int)Math.Min(int.MaxValue, Jx.Long(m, "done")), total = (int)Math.Min(int.MaxValue, Jx.Long(m, "total"));
                        try { pr(done, total); } catch { }
                    }
                    return;
                }
                if (Jx.Bool(m, "ok"))
                {
                    List<string> got = new List<string>();
                    foreach (object o in Jx.L(Jx.Get(m, "lines"))) got.Add(o == null ? "" : o.ToString());
                    c.Lines = got.ToArray();
                }
                else
                {
                    c.Error = Jx.Str(m, "error");
                    if (c.Error.Length == 0) c.Error = "page answered: " + e.WebMessageAsJson;   // keep the raw answer, an empty error would hide the cause
                }
                c.Done.Set();
            }
            catch (Exception ex) { logger.Warn("SeleneBrowser: Bergamot engine message: " + ex.Message); }
        }

        private static void FailAll(Session s, string why)
        {
            lock (lk) foreach (Call c in s.Calls.Values) { if (c.Lines == null) c.Error = why; c.Done.Set(); }
        }

        // on the session's thread: what StopSession would have closed, for a session stopped before its browser existed
        private static void ReleaseStopped(Session s)
        {
            try { if (s.Controller != null) s.Controller.Close(); } catch { }
            try { if (s.Host != null) s.Host.Dispose(); } catch { }
            s.Core = null;
        }

        private static void StopSession(Session s)
        {
            lock (lk)
            {
                if (s.Stopped) return;
                s.Stopped = true;
                if (cur == s) { cur = null; closing = s; }
            }
            Dispatcher d = s.Disp;
            if (d == null) { s.Closed.Set(); s.Ready.Set(); FailAll(s, "translator stopped"); return; }
            try
            {
                d.BeginInvoke(new Action(delegate
                {
                    try { if (s.Idle != null) s.Idle.Stop(); } catch { }
                    try { if (s.Controller != null) s.Controller.Close(); } catch { }
                    try { if (s.Host != null) s.Host.Dispose(); } catch { }
                    s.Core = null;
                    s.Ready.Set();
                    FailAll(s, "translator stopped");
                    Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }));
            }
            catch { s.Closed.Set(); s.Ready.Set(); FailAll(s, "translator stopped"); }
        }

        // ---------------------------------------------------------------- the engine page

        /// <summary>The page LocalServer serves at /bergamot/host.html: owns the worker, loads models, translates.</summary>
        public static string HostPage()
        {
            return @"<!DOCTYPE html>
<html>
<head><meta charset=""utf-8""><title>Lanternfall translation</title></head>
<body>
<script>
""use strict"";
// Engine worker RPC: the vendored worker answers {id, result} or {id, error:{message}}.
var w = null, seq = 1, pend = {};

function rpc(name, args) {
    return new Promise(function (resolve, reject) {
        var id = seq++;
        pend[id] = { res: resolve, rej: reject };
        w.postMessage({ id: id, name: name, args: args });
    });
}

function post(o) { try { window.chrome.webview.postMessage(o); } catch (e) {} }

// error text with the first worker stack frame, so a wasm trap says where it happened
function why(err) {
    var t = err && err.message ? err.message : String(err || 'unknown engine error');
    var stack = err && err.stack ? String(err.stack).split('\n') : [];
    for (var i = 0; i < stack.length; i++)
        if (stack[i].indexOf('translator-worker') >= 0) { t += ' @ ' + stack[i].trim(); break; }
    return t;
}

function fail(err) { post({ ready: true, ok: false, error: why(err) }); }

// One translation request from C#: {id, pairs: [{folder, from, to}...], lines: [...]}
async function run(m) {
    try {
        var models = [];
        for (var i = 0; i < m.pairs.length; i++) { await ensurePair(m.pairs[i]); models.push({ from: m.pairs[i].from, to: m.pairs[i].to }); }
        var out = [], total = m.lines.length, done = 0;
        for (var j = 0; j < total; j += 24) {
            var chunk = m.lines.slice(j, j + 24), texts = [], res;
            for (var k = 0; k < chunk.length; k++) texts.push({ text: chunk[k], html: false, qualityScores: false });
            try { res = await rpc('translate', [{ models: models, texts: texts }]); }
            catch (err) { throw new Error('engine translate failed: ' + why(err)); }
            for (var x = 0; x < res.length; x++) out.push(res[x].target.text);
            done += chunk.length;
            post({ p: true, id: m.id, done: done, total: total });
        }
        post({ id: m.id, ok: true, lines: out });
    } catch (err) {
        post({ id: m.id, ok: false, error: why(err) });
    }
}

// Fetches a pair's model files (served by LocalServer from disk) and hands them to the worker; repeat calls are no-ops.
var loaded = {};
async function grab(url) {
    var r = await fetch(url);
    if (!r.ok) throw new Error('fetch failed (' + r.status + '): ' + url);
    return r;
}
async function ensurePair(p) {
    if (loaded[p.folder]) return;
    var man, files = { vocabs: [] };
    man = await (await grab('/bergamot/model/' + p.folder + '/manifest.json')).json();
    try {
        files.model = await (await grab('/bergamot/model/' + p.folder + '/' + man.model)).arrayBuffer();
        files.shortlist = await (await grab('/bergamot/model/' + p.folder + '/' + man.lex)).arrayBuffer();
        for (var i = 0; i < man.vocabs.length; i++)
            files.vocabs.push(await (await grab('/bergamot/model/' + p.folder + '/' + man.vocabs[i])).arrayBuffer());
    } catch (err) { throw new Error('model file fetch failed: ' + why(err)); }
    try { await rpc('loadTranslationModel', [{ from: p.from, to: p.to }, files]); }
    catch (err) { throw new Error('engine loadTranslationModel failed: ' + why(err)); }
    loaded[p.folder] = true;
}

window.chrome.webview.addEventListener('message', function (e) { var m = e.data; if (m && m.action === 'translate') run(m); });

function boot() {
    try { w = new Worker('/bergamot/worker/translator-worker.js'); }
    catch (err) { fail(err); return; }
    w.onerror = function (e) { fail(e && e.message || 'engine worker failed'); };
    w.onmessage = function (e) {
        var m = e.data, p = m ? pend[m.id] : null;
        if (!p) return;
        delete pend[m.id];
        if (m.error) {
            var er = new Error(m.error.message || 'engine failed');
            if (m.error.stack) er.stack = m.error.stack;
            p.rej(er);
        } else p.res(m.result);
    };
    rpc('initialize', [{ cacheSize: 16384 }]).then(function () { post({ ready: true, ok: true }); }, fail);
}
boot();
</script>
</body>
</html>";
        }
    }
}
