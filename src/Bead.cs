using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace ThermalGuard
{
    /// <summary>
    /// One question on the Bead (desk bead and phone; the first answer wins). Never blocks: every call to the host
    /// runs in the background and the state is read on the widget's ticks.
    /// </summary>
    interface IBead
    {
        string State { get; }    // null, "asking" (being sent), "open", "answered", "gone" (expired or withdrawn), "failed"
        string Choice { get; }   // the answer, once State is "answered"
        bool NapOn { get; }      // his nap alarm is set or ringing: never ask then (the host rings the alarm on every question)
        void Ask(string text, string[] choices, int ttl, byte[] picture = null);   // picture: the JPEG the question is about, or null
        void Withdraw();
        void Reset();
    }

    /// <summary>
    /// The Bead host on this PC (127.0.0.1:8291): POST /api/bead/ask, GET /api/bead/answer
    /// (long poll), POST /api/bead/withdraw, GET /api/bead/nap. Its key (a cookie) is read from its own key file and
    /// goes nowhere else. A refused key, a closed port or a timeout = "failed".
    /// </summary>
    sealed class BeadHttp : IBead
    {
        public const string From = "Thermal Guard";
        readonly string host, keyFile;
        int generation;                 // a new Ask, Withdraw or Reset stops the previous question's polling
        volatile string state, choice, id;
        volatile bool napOn;
        DateTime napChecked = DateTime.MinValue;
        int napBusy;
        // The host locks every client out after a few wrong keys, so a refused key stops all calls for 10 minutes or
        // until the key file changes (a new key).
        public static readonly TimeSpan RefusedWait = TimeSpan.FromMinutes(10);
        readonly object refusedGate = new object();
        DateTime refusedUntil = DateTime.MinValue, refusedStamp;

        public BeadHttp(string host, string keyFile) { this.host = host.TrimEnd('/'); this.keyFile = keyFile; }

        /// <summary>The Bead named in the settings, or null when no key file is set (then teach mode asks nothing).</summary>
        public static BeadHttp For(Settings s)
        {
            return string.IsNullOrWhiteSpace(s.BeadKeyFile) ? null : new BeadHttp(s.BeadHost, s.BeadKeyFile);
        }

        public string State { get { return state; } }
        public string Choice { get { return choice; } }

        public bool NapOn
        {
            get
            {
                if ((DateTime.UtcNow - napChecked).TotalSeconds >= 30 && Interlocked.CompareExchange(ref napBusy, 1, 0) == 0)
                {
                    napChecked = DateTime.UtcNow;
                    Task.Run(() =>
                    {
                        try
                        {
                            var r = Call("GET", "/api/bead/nap", null);
                            var nap = r != null && r.ContainsKey("nap") ? r["nap"] as Dictionary<string, object> : null;
                            object st = null;
                            napOn = nap != null && nap.TryGetValue("state", out st) && (st as string == "on" || st as string == "ring");
                        }
                        catch { }
                        finally { napBusy = 0; }
                    });
                }
                return napOn;
            }
        }

        public void Ask(string text, string[] choices, int ttl, byte[] picture = null)
        {
            int g = Interlocked.Increment(ref generation);
            state = "asking"; choice = null; id = null;
            Task.Run(() =>
            {
                try
                {
                    var r = Call("POST", "/api/bead/ask", new Dictionary<string, object>
                        { { "from", From }, { "text", text }, { "choices", choices }, { "ttl", ttl } });
                    object o;
                    string qid = r != null && r.TryGetValue("id", out o) ? o as string : null;
                    if (qid == null) throw new IOException("no id");
                    if (g != generation) { Call("POST", "/api/bead/withdraw", new Dictionary<string, object> { { "id", qid } }); return; }
                    id = qid; state = "open";
                    if (picture != null)
                    {
                        // The glance it asks about, as JPEG bytes on their own call beside the answer polls: the question
                        // stays small and the host keeps the picture apart from its saved questions. It is an extra: a host
                        // without pictures (404), a refusal or a slow upload never touches the question or the key's pause.
                        byte[] jpeg = picture;
                        picture = null;
                        Task.Run(() =>
                        {
                            try { if (g == generation) Send("POST", "/api/bead/picture?id=" + Uri.EscapeDataString(qid), null, jpeg); }
                            catch { }
                        });
                    }
                    while (g == generation)
                    {
                        var a = Call("GET", "/api/bead/answer?id=" + Uri.EscapeDataString(qid) + "&wait=2", null);
                        string st = a != null && a.TryGetValue("state", out o) ? o as string : null;
                        if (g != generation) return;
                        if (st == "answered") { choice = a.TryGetValue("choice", out o) ? o as string : null; state = "answered"; return; }
                        if (st == "expired" || st == "withdrawn") { state = "gone"; return; }
                        if (st != "open") throw new IOException("answer: " + (st ?? "nothing"));
                    }
                }
                catch { if (g == generation) state = "failed"; }
            });
        }

        public void Withdraw()
        {
            Interlocked.Increment(ref generation);
            string qid = id;
            state = "gone"; id = null;
            if (qid != null)
                Task.Run(() => { try { Call("POST", "/api/bead/withdraw", new Dictionary<string, object> { { "id", qid } }); } catch { } });
        }

        public void Reset() { Interlocked.Increment(ref generation); state = null; choice = null; id = null; }

        Dictionary<string, object> Call(string method, string path, Dictionary<string, object> body, byte[] jpeg = null)
        {
            DateTime stamp = File.GetLastWriteTimeUtc(keyFile);
            lock (refusedGate)
                if (DateTime.UtcNow < refusedUntil && stamp == refusedStamp) throw new IOException("key refused; waiting for a new key");
            try { return Send(method, path, body, jpeg); }
            catch (WebException e)
            {
                var r = e.Response as HttpWebResponse;
                int code = r == null ? 0 : (int)r.StatusCode;
                if (code == 401 || code == 403 || code == 429)
                    lock (refusedGate) { refusedUntil = DateTime.UtcNow + RefusedWait; refusedStamp = stamp; }
                throw;
            }
        }

        Dictionary<string, object> Send(string method, string path, Dictionary<string, object> body, byte[] jpeg)
        {
            string key = File.ReadAllText(keyFile).Trim();
            var req = (HttpWebRequest)WebRequest.Create(host + path);
            req.Method = method;
            req.Proxy = null;
            req.ServicePoint.Expect100Continue = false;   // else every POST waits 350 ms for a "100 Continue"
            req.KeepAlive = false;
            req.Timeout = 5000;
            req.ReadWriteTimeout = 5000;
            req.Headers[HttpRequestHeader.Cookie] = "pr_key=" + key;
            var json = new JavaScriptSerializer();
            if (jpeg != null)
            {
                req.ContentType = "image/jpeg";
                req.ContentLength = jpeg.Length;
                using (var s = req.GetRequestStream()) s.Write(jpeg, 0, jpeg.Length);
            }
            else if (body != null)
            {
                byte[] b = Encoding.UTF8.GetBytes(json.Serialize(body));
                req.ContentType = "application/json";
                req.ContentLength = b.Length;
                using (var s = req.GetRequestStream()) s.Write(b, 0, b.Length);
            }
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return json.DeserializeObject(r.ReadToEnd()) as Dictionary<string, object>;
        }
    }
}
