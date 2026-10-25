using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.TestTools;
using Is = UnityEngine.TestTools.Constraints.Is;
using Object = UnityEngine.Object;

namespace xpTURN.ContentLink.Tests
{
    /// <summary>
    /// IMP020 T15 · T16: certificate pins against a self-signed TLS server on the loopback (SslStream in this process). The fixture
    /// Tls/Resources/ContentLinkTls is a test-only key — it serves 127.0.0.1 in these tests and nothing else:
    /// server.pfx.bytes (CN=ContentLink test only, SAN 127.0.0.1 · localhost, 100 years, password below), server-pin.txt (its pin
    /// without "sha256/") and other-pin.txt (the pin of a key no server uses). Made with LibreSSL 3.3.6 — Unity's Mono reads its PKCS#12:
    ///   openssl req -new -x509 -newkey rsa:2048 -nodes -keyout server.key -out server.pem -days 36500 -config san.cnf
    ///   openssl pkcs12 -export -inkey server.key -in server.pem -out server.pfx.bytes -passout pass:contentlink-test
    ///   openssl x509 -in server.pem -pubkey -noout | openssl pkey -pubin -outform der | openssl dgst -sha256 -binary | openssl enc -base64 > server-pin.txt
    /// and the same pin line for an ECDSA P-256 key (openssl ecparam -name prime256v1 -genkey) into other-pin.txt; san.cnf sets
    /// subjectAltName = IP:127.0.0.1,DNS:localhost. The PEM keys are not kept.
    /// </summary>
    [Category("Build")]
    public class RemoteTlsTests
    {
        public sealed class TlsServer : IDisposable
        {
            readonly TcpListener m_Listener;
            readonly X509Certificate2 m_Certificate;
            public readonly string Root;
            public readonly int Port;
            public readonly Dictionary<string, string> Redirect = new Dictionary<string, string>();   // a name answered with 302 to this URL
            public readonly List<string> Requests = new List<string>();
            public volatile string LastError;                                                       // a refused handshake ends here
            public string BaseUrl => $"https://127.0.0.1:{Port}/c";

            public TlsServer(string root)
            {
                Root = root;
                m_Certificate = new X509Certificate2(Fixture("server.pfx").bytes, "contentlink-test");
                m_Listener = new TcpListener(IPAddress.Loopback, 0);
                m_Listener.Start();
                Port = ((IPEndPoint)m_Listener.LocalEndpoint).Port;
                new Thread(() =>
                {
                    while (true)
                    {
                        TcpClient c;
                        try { c = m_Listener.AcceptTcpClient(); } catch { return; }
                        ThreadPool.QueueUserWorkItem(_ => Serve(c));
                    }
                }) { IsBackground = true }.Start();
            }

            public int Count(string name) { lock (Requests) return Requests.FindAll(r => r == name).Count; }

            void Serve(TcpClient client)
            {
                try
                {
                    using (client)
                    using (var ssl = new SslStream(client.GetStream(), false))
                    {
                        ssl.AuthenticateAsServer(m_Certificate, false, SslProtocols.Tls12, false);
                        var head = Head(ssl);
                        if (head == null) return;
                        var name = Uri.UnescapeDataString(head.Split(' ')[1]).Substring("/c/".Length);
                        lock (Requests) Requests.Add(name);
                        byte[] body = Array.Empty<byte>();
                        string status, extra = "";
                        string to;
                        lock (Redirect) Redirect.TryGetValue(name, out to);
                        if (to != null) { status = "302 Found"; extra = $"Location: {to}\r\n"; }
                        else if (File.Exists(Path.Combine(Root, name))) { status = "200 OK"; body = File.ReadAllBytes(Path.Combine(Root, name)); }
                        else status = "404 Not Found";
                        var h = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: {body.Length}\r\n{extra}Connection: close\r\n\r\n");
                        ssl.Write(h); ssl.Write(body); ssl.Flush();
                    }
                }
                catch (Exception e) { LastError = e.GetType().Name + ": " + e.Message; }
            }

            static string Head(Stream s)
            {
                var sb = new StringBuilder();
                var b = new byte[1];
                while (s.Read(b, 0, 1) == 1)
                {
                    sb.Append((char)b[0]);
                    if (sb.Length >= 4 && sb[sb.Length - 1] == '\n' && sb[sb.Length - 2] == '\r' && sb[sb.Length - 3] == '\n' && sb[sb.Length - 4] == '\r') return sb.ToString();
                    if (sb.Length > 16384) return null;
                }
                return null;
            }

            public void Dispose() { try { m_Listener.Stop(); } catch { } }
        }

        sealed class Counting : CertificateHandler
        {
            public int Calls;
            public bool Accept;
            protected override bool ValidateCertificate(byte[] certificateData) { Interlocked.Increment(ref Calls); return Accept; }
        }

        static TextAsset Fixture(string name) => Resources.Load<TextAsset>("ContentLinkTls/" + name);
        static string Pin(string name) => "sha256/" + Fixture(name).text.Trim();   // the openssl pin line gives the base64 alone
        static string Runner(string name) => Path.Combine(Application.streamingAssetsPath, "ContentLinkTests", "Runner", name);
        static string Temp => Path.Combine(Application.temporaryCachePath, "ContentLinkTests", "RemoteTls");
        static string CacheRoot => Path.Combine(Temp, "cache");

        static string Served()
        {
            var to = Path.Combine(Temp, "served");
            Directory.CreateDirectory(to);
            foreach (var f in Directory.GetFiles(Runner("Packed2")))
                if (!f.EndsWith(".meta", StringComparison.Ordinal)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
            return to;
        }

        static ContentRemoteOptions Options(int retry = 0, params string[] pins) => new ContentRemoteOptions { CacheRoot = CacheRoot, RetryCount = retry, CertificatePins = pins };

        /// <summary>
        /// A player logs an Error for every refused certificate and every cut transfer (Curl error 60 · 18), from a worker thread and some frames later:
        /// a test cannot expect it, and it lands in whichever test runs then. A test that refuses or cuts one ignores failing messages and ends with this second.
        /// </summary>
        static async Task Settle()
        {
            var until = Time.realtimeSinceStartup + 1f;
            while (Time.realtimeSinceStartup < until) await Task.Yield();
        }

        static async Task<(UnityWebRequest.Result Result, long Code, string Error, string Url, ulong Bytes)> Get(string url, CertificateHandler h, bool dispose = true)
        {
            var r = UnityWebRequest.Get(url);
            if (h != null) { r.certificateHandler = h; r.disposeCertificateHandlerOnDispose = dispose; }
            var op = r.SendWebRequest();
            while (!op.isDone) await Task.Yield();
            var got = (r.result, r.responseCode, r.error, r.url, r.downloadedBytes);
            r.Dispose();
            return got;
        }

        [SetUp]
        public void Fresh()
        {
            if (!File.Exists(Path.Combine(Runner("Packed2"), ContentArchives.HashFile)))
                Assert.Ignore("Runner/Packed2 (index v2) is missing — run the EditMode test ContentArchivePackerTests.K2 first");
            Assert.That(Fixture("server.pfx"), Is.Not.Null, "Resources/ContentLinkTls is missing");
            if (Directory.Exists(Temp)) Directory.Delete(Temp, true);
            Directory.CreateDirectory(Temp);
        }

        [UnityTearDown]
        public IEnumerator LeakCheck()
        {
            TestUtil.RestoreStatics();
            for (int i = 0; i < 10 && ContentService.LiveAssetCount != 0; ++i) { ContentService.Collect(); yield return null; }
            Assert.That(ContentService.LiveAssetCount, Is.EqualTo(0), "live assets remain after the test");
        }

        /// <summary>T15a: no pins — the system's check refuses a self-signed server, as before.</summary>
        [Test, Timeout(60000)]
        public async Task T15a_NoPins_TheSystemRefusesASelfSignedServer()
        {
            LogAssert.ignoreFailingMessages = true;
            using var server = new TlsServer(Served());
            var remote = await ContentRemote.CheckAsync("Packed2", server.BaseUrl, Options(retry: 3));
            await Settle();
            Assert.That(remote.Source, Is.EqualTo(ContentRemoteSource.None), remote.Error);
            Assert.That(remote.Error, Is.EqualTo("archives.hash: SSL CA certificate error"));
        }

        /// <summary>T15b: the server's pin — downloaded, registered, loaded.</summary>
        [Test, Timeout(60000)]
        public async Task T15b_RightPin_DownloadRegisterLoad()
        {
            var served = Served();
            using var server = new TlsServer(served);
            var remote = await ContentRemote.CheckAsync("Packed2", server.BaseUrl, Options(0, Pin("other-pin"), Pin("server-pin")));
            Assert.That(remote.Source, Is.EqualTo(ContentRemoteSource.Remote), remote.Error);
            Assert.That(await remote.DownloadAsync(), Is.True, remote.Error);
            int dir = await ContentService.RegisterPackedDirectoryAsync(remote.CacheDirectory);
            try
            {
                Assert.That(dir, Is.GreaterThanOrEqualTo(0));
                var h = await ContentService.AcquireAsync<Texture2D>("Icons/single");
                Assert.That(h.IsValid && h.Asset != null ? h.Asset.name : "failed", Is.EqualTo("single"));
                if (h.IsValid) h.Dispose();
                Assert.That(server.Count(ContentArchives.HashFile), Is.EqualTo(1));
            }
            finally { if (dir >= 0 && !ContentService.UnregisterDirectory(dir)) ContentService.UnregisterDirectory(dir, force: true); }
        }

        /// <summary>T15c: another key's pin — refused, the error names the server's key.</summary>
        [Test, Timeout(60000)]
        public async Task T15c_WrongPin_RefusedWithTheServersKey()
        {
            LogAssert.ignoreFailingMessages = true;
            using var server = new TlsServer(Served());
            var remote = await ContentRemote.CheckAsync("Packed2", server.BaseUrl, Options(3, Pin("other-pin")));
            await Settle();
            Assert.That(remote.Source, Is.EqualTo(ContentRemoteSource.None), remote.Error);
            Assert.That(remote.Error, Is.EqualTo($"archives.hash: SSL CA certificate error — the server's key is {Pin("server-pin")}, not one of the 1 certificate pins"));
        }

        /// <summary>T15d: the pinned server redirects to plain http — the request fails, not retried (E18) · also when it fails there: a 404, a body cut (IMP021 Plan-B E7).</summary>
        [Test, Timeout(60000)]
        public async Task T15d_PinnedRedirectToHttp_Refused()
        {
            var served = Served();
            using var tls = new TlsServer(served);
            using var plain = new RemoteContentTests.LoopbackServer(served);
            tls.Redirect[ContentArchives.HashFile] = plain.BaseUrl + "/" + ContentArchives.HashFile;
            var remote = await ContentRemote.CheckAsync("Packed2", tls.BaseUrl, Options(3, Pin("server-pin")));
            Assert.That(remote.Source, Is.EqualTo(ContentRemoteSource.None), remote.Error);
            Assert.That(remote.Error, Is.EqualTo($"archives.hash: redirected to '{plain.BaseUrl}/archives.hash', which is not https — the certificate pins cannot hold"));
            Assert.That(plain.Count(ContentArchives.HashFile), Is.EqualTo(1), "followed once, not retried");

            tls.Redirect[ContentArchives.HashFile] = plain.BaseUrl + "/gone.hash";
            var gone = await ContentRemote.CheckAsync("Packed2", tls.BaseUrl, Options(3, Pin("server-pin")));
            Assert.That(gone.Error, Is.EqualTo($"archives.hash: HTTP/1.1 404 Not Found — redirected to '{plain.BaseUrl}/gone.hash', which is not https — the certificate pins cannot hold"));
            Assert.That(plain.Count("gone.hash"), Is.EqualTo(1), "missing there: not retried");

            tls.Redirect.Remove(ContentArchives.HashFile);
            var biggest = RemoteContentTests.Biggest(ContentArchives.ReadIndex(served));
            var name = biggest.File;
            tls.Redirect[name] = plain.BaseUrl + "/" + name;
            plain.CutOnce[name] = (int)(biggest.Bytes / 3); plain.CutTimes[name] = 9;
            var cut = await ContentRemote.CheckAsync("Packed2", tls.BaseUrl, Options(3, Pin("server-pin")));
            Assert.That(cut.Source, Is.EqualTo(ContentRemoteSource.Remote), cut.Error);
            LogAssert.ignoreFailingMessages = true;
            LogAssert.Expect(LogType.Error, new Regex("the download failed"));
            Assert.That(await cut.DownloadAsync(), Is.False);
            Assert.That(cut.Error, Does.Contain($"'{name}': ").And.Contain($"redirected to '{plain.BaseUrl}/{name}', which is not https — the certificate pins cannot hold"));
            Assert.That(plain.Count(name), Is.EqualTo(1), "cut there: not retried");
            Assert.That(File.Exists(Path.Combine(cut.CacheDirectory, name + ContentRemote.PartExtension)), Is.False, "nothing of it kept");
            await Settle();
        }

        /// <summary>T16: the engine facts the harness's stub follows — a handler per https hop, the last address, a refusal's words, http untouched, a shared handler disposed, no result after Dispose.</summary>
        [Test, Timeout(60000)]
        public async Task T16_TheEngine_AsTheStubHasIt()
        {
            LogAssert.ignoreFailingMessages = true;
            var served = Served();
            using var tls = new TlsServer(served);
            using var plain = new RemoteContentTests.LoopbackServer(served);
            tls.Redirect["again"] = tls.BaseUrl + "/" + ContentArchives.HashFile;

            var hop = new Counting { Accept = true };
            var a = await Get(tls.BaseUrl + "/again", hop);
            Assert.That((a.Result, hop.Calls, a.Url), Is.EqualTo((UnityWebRequest.Result.Success, 2, tls.BaseUrl + "/" + ContentArchives.HashFile)), "checked at every hop · the url ends as the last address (E17 · E19)");

            var b = await Get(tls.BaseUrl + "/" + ContentArchives.HashFile, new Counting { Accept = false });
            Assert.That((b.Result, b.Code, b.Error, b.Bytes), Is.EqualTo((UnityWebRequest.Result.ConnectionError, 0L, "SSL CA certificate error", 0UL)), "a refusal (E3)");

            var c = new Counting { Accept = true };
            var http = await Get(plain.BaseUrl + "/" + ContentArchives.HashFile, c);
            Assert.That((http.Result, c.Calls), Is.EqualTo((UnityWebRequest.Result.Success, 0)), "http:// never calls it (E27)");

            var shared = new Counting { Accept = true };
            var first = await Get(tls.BaseUrl + "/" + ContentArchives.HashFile, shared);
            var second = await Get(tls.BaseUrl + "/" + ContentArchives.HashFile, shared);
            Assert.That((first.Result, second.Result, second.Error), Is.EqualTo((UnityWebRequest.Result.Success, UnityWebRequest.Result.ConnectionError, "SSL CA certificate error")), "a handler disposed with the first request leaves the second to the system (E5)");

            var kept = new Counting { Accept = true };
            var k1 = await Get(tls.BaseUrl + "/" + ContentArchives.HashFile, kept, dispose: false);
            var k2 = await Get(tls.BaseUrl + "/" + ContentArchives.HashFile, kept, dispose: false);
            kept.Dispose();
            Assert.That((k1.Result, k2.Result, kept.Calls), Is.EqualTo((UnityWebRequest.Result.Success, UnityWebRequest.Result.Success, 2)), "kept with disposeCertificateHandlerOnDispose = false (E5)");

            var gone = UnityWebRequest.Get(plain.BaseUrl + "/" + ContentArchives.HashFile);
            gone.Dispose();
            Assert.Throws<NullReferenceException>(() => { var _ = gone.result; }, "a disposed request's result cannot be read");
            await Settle();
        }
    }
}
