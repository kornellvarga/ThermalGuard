using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace ThermalGuard
{
    /// <summary>An answer from the widget: an HTTP status code and a JSON body.</summary>
    struct DoorReply
    {
        public readonly int Code;
        public readonly string Json;
        public DoorReply(int code, string json) { Code = code; Json = json; }
        public static DoorReply Error(int code, string why) { return new DoorReply(code, Door.Json(new Dictionary<string, object> { { "error", why } })); }
    }

    /// <summary>
    /// The phone's way in. A tiny HTTP server on 127.0.0.1 only (never the network): the phone app reaches it
    /// through its own PC host, which runs on this PC and passes requests on. Every request needs the key in
    /// %LOCALAPPDATA%\ThermalGuard\door.key in an X-Door-Key header; a custom header also means no web page can
    /// send one. One request per connection; the handler decides everything else (paths, methods, values).
    /// </summary>
    sealed class Door : IDisposable
    {
        const int MaxHead = 8192;
        readonly TcpListener listener;
        readonly byte[] key;
        readonly Func<string, string, string, string, DoorReply> handle;
        volatile bool closed;

        public int Port { get; private set; }

        /// <param name="port">0 = any free port (tests)</param>
        /// <param name="handle">(method, path, query, PIN or null) → reply; runs on the door's thread. The PIN comes in an
        /// X-Pin header, never in the address, and is never written anywhere.</param>
        public Door(int port, string key, Func<string, string, string, string, DoorReply> handle)
        {
            this.key = Encoding.ASCII.GetBytes(key);
            this.handle = handle;
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start(16);
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            new Thread(Accept) { IsBackground = true, Name = "door" }.Start();
        }

        public void Dispose()
        {
            closed = true;
            try { listener.Stop(); } catch { }
        }

        /// <summary>
        /// Hands work to another thread (post, like the widget's BeginInvoke) and waits up to waitMs for it to start.
        /// Not started by then: it is dropped and never runs late, and the answer is 503 busy. Started: its answer,
        /// once it finishes (up to waitMs more).
        /// </summary>
        public static DoorReply Handoff(Action<Action> post, Func<DoorReply> work, int waitMs)
        {
            int state = 0;   // 0 waiting, 1 started, 2 dropped
            var box = new DoorReply[] { DoorReply.Error(503, "busy") };
            var done = new ManualResetEventSlim();   // never disposed: a dropped hand-over may still be queued
            try
            {
                post(() =>
                {
                    if (Interlocked.CompareExchange(ref state, 1, 0) != 0) return;   // dropped: too late to run
                    try { box[0] = work(); }
                    catch (Exception x) { box[0] = DoorReply.Error(500, x.GetType().Name); }
                    finally { done.Set(); }
                });
            }
            catch (InvalidOperationException) { return DoorReply.Error(503, "busy"); }   // the widget is closing
            if (done.Wait(waitMs)) return box[0];
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0) return DoorReply.Error(503, "busy");
            return done.Wait(waitMs) ? box[0] : DoorReply.Error(503, "busy");
        }

        /// <summary>The door's key: made once (32 hex characters) and kept beside the settings.</summary>
        public static string LoadKey(string folder)
        {
            string path = Path.Combine(folder, "door.key");
            try
            {
                string k = File.ReadAllText(path).Trim();
                if (k.Length >= 32) return k;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            var b = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            string made = BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
            Directory.CreateDirectory(folder);
            File.WriteAllText(path, made);
            return made;
        }

        /// <summary>One value from a query string ("a=1&amp;to=turbo"), or null.</summary>
        public static string Param(string query, string name)
        {
            if (string.IsNullOrEmpty(query)) return null;
            foreach (string part in query.Split('&'))
            {
                int eq = part.IndexOf('=');
                string k = eq < 0 ? part : part.Substring(0, eq);
                if (k == name) return Uri.UnescapeDataString((eq < 0 ? "" : part.Substring(eq + 1)).Replace('+', ' '));
            }
            return null;
        }

        /// <summary>A flat JSON object of strings, numbers and booleans, in the dictionary's order.</summary>
        public static string Json(IDictionary<string, object> values)
        {
            var b = new StringBuilder("{");
            foreach (var kv in values)
            {
                if (b.Length > 1) b.Append(',');
                b.Append(Quote(kv.Key)).Append(':');
                object v = kv.Value;
                if (v == null) b.Append("null");
                else if (v is bool) b.Append((bool)v ? "true" : "false");
                else if (v is int || v is long) b.Append(Convert.ToInt64(v).ToString(CultureInfo.InvariantCulture));
                else if (v is double || v is float) b.Append(Convert.ToDouble(v).ToString("0.##", CultureInfo.InvariantCulture));
                else b.Append(Quote(v.ToString()));
            }
            return b.Append('}').ToString();
        }

        static string Quote(string s)
        {
            var b = new StringBuilder("\"");
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') b.Append('\\').Append(c);
                else if (c < ' ') b.Append("\\u").Append(((int)c).ToString("x4"));
                else b.Append(c);
            }
            return b.Append('"').ToString();
        }

        void Accept()
        {
            while (!closed)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch { if (closed) return; Thread.Sleep(200); continue; }
                ThreadPool.QueueUserWorkItem(_ => Serve(c));
            }
        }

        void Serve(TcpClient c)
        {
            using (c)
            {
                try
                {
                    c.ReceiveTimeout = 2000;
                    c.SendTimeout = 2000;
                    var n = c.GetStream();
                    string head = ReadHead(n);
                    DoorReply r = head == null ? DoorReply.Error(400, "bad request") : Answer(head);
                    Write(n, r);
                    c.Client.Shutdown(SocketShutdown.Send);
                    Drain(n);   // closing with unread bytes would reset the connection before the answer is read
                }
                catch (IOException) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            }
        }

        DoorReply Answer(string head)
        {
            string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] first = lines[0].Split(' ');
            if (first.Length != 3 || !first[2].StartsWith("HTTP/1.")) return DoorReply.Error(400, "bad request");
            string given = null, pin = null;
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                string name = lines[i].Substring(0, colon).Trim(), value = lines[i].Substring(colon + 1).Trim();
                if (string.Equals(name, "X-Door-Key", StringComparison.OrdinalIgnoreCase)) given = value;
                else if (string.Equals(name, "X-Pin", StringComparison.OrdinalIgnoreCase)) pin = value;
            }
            if (given == null || !Same(Encoding.ASCII.GetBytes(given), key)) return DoorReply.Error(401, "key needed");
            string target = first[1];
            int q = target.IndexOf('?');
            string path = q < 0 ? target : target.Substring(0, q), query = q < 0 ? "" : target.Substring(q + 1);
            try { return handle(first[0], path, query, pin); }
            catch (Exception e) { return DoorReply.Error(500, e.GetType().Name); }
        }

        static bool Same(byte[] a, byte[] b)
        {
            int diff = a.Length ^ b.Length;
            for (int i = 0; i < a.Length && i < b.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        /// <summary>The request line and headers, or null when they are malformed or longer than 8 KB.</summary>
        static string ReadHead(Stream n)
        {
            var buf = new byte[MaxHead];
            int got = 0;
            while (got < MaxHead)
            {
                int k = n.Read(buf, got, MaxHead - got);
                if (k <= 0) return null;
                got += k;
                for (int i = Math.Max(0, got - k - 3); i + 3 < got; i++)
                    if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                        return Encoding.ASCII.GetString(buf, 0, i);
            }
            return null;
        }

        static void Write(Stream n, DoorReply r)
        {
            byte[] body = Encoding.UTF8.GetBytes(r.Json ?? "{}");
            string reason = r.Code == 200 ? "OK" : r.Code == 400 ? "Bad Request" : r.Code == 401 ? "Unauthorized" : r.Code == 404 ? "Not Found"
                          : r.Code == 405 ? "Method Not Allowed" : r.Code == 503 ? "Service Unavailable" : "Error";
            string head = "HTTP/1.1 " + r.Code + " " + reason + "\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " +
                          body.Length + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
            byte[] h = Encoding.ASCII.GetBytes(head);
            n.Write(h, 0, h.Length);
            n.Write(body, 0, body.Length);
            n.Flush();
        }

        static void Drain(Stream n)
        {
            var buf = new byte[4096];
            var until = DateTime.UtcNow.AddMilliseconds(500);
            try { while (DateTime.UtcNow < until && n.Read(buf, 0, buf.Length) > 0) { } }
            catch (IOException) { }
        }
    }
}
