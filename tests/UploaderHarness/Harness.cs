// Tests the uploader's Unity-free parts, InfluxWriter and UploadQueue, under Mono against a real
// InfluxDB 1.x. run.sh builds and runs it in Docker. ReportUploader itself needs Unity and is not
// covered here.
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using RustServerMetrics;

internal static class Harness
{
    private const string WriterPassword = "harnesswriter1";
    private static int _failures;

    private static int Main(string[] args)
    {
        var influx = new Uri(args[0]);
        WaitForInflux(influx);

        QueueTests();
        InfluxTests(influx);
        UnreachableTests();
        CannedAnswerTests();
        FreshConnectionTests();

        Console.WriteLine(_failures == 0 ? "ALL PASS" : _failures + " FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
        if (!ok) _failures++;
    }

    // The write URL exactly as MetricsLogger builds it.
    private static Uri WriteUri(Uri influx, string db, string password)
    {
        return new Uri(influx, $"/write?db={db}&precision=ms&u=writer&p={password}");
    }

    private static byte[] Lines(string text)
    {
        return Encoding.UTF8.GetBytes(text);
    }

    private static string Describe(SendResult r)
    {
        return $"{r.Outcome}, HTTP {r.StatusCode}, error '{r.Error}'";
    }

    private static void QueueTests()
    {
        var q = new UploadQueue(3);
        foreach (var record in new[] { "a", "b", "c", "d", "e" }) q.Add(record);
        Check(q.Count == 3 && q.DroppedBufferFull == 2, "queue: a full queue drops the oldest record and counts it");

        var first = q.NextBatch(2);
        Check(Encoding.UTF8.GetString(first) == "c\nd\n" && q.HeldRecords == 2 && q.Count == 3, "queue: a batch is taken oldest first, newline-terminated, and still counted while held");

        q.Add("f");
        Check(ReferenceEquals(q.NextBatch(2), first), "queue: after a failed send the same batch comes back, even with new records waiting");

        q.Sent();
        Check(q.Count == 2 && q.HeldRecords == 0, "queue: a sent batch is gone");

        var second = q.NextBatch(1000);
        Check(Encoding.UTF8.GetString(second) == "e\nf\n", "queue: the next batch takes what is left, up to the batch size");

        var dropped = q.Drop();
        Check(dropped == 2 && q.DroppedRejected == 2 && q.Count == 0 && q.NextBatch(1000) == null, "queue: a refused batch is dropped and counted, and an empty queue gives no batch");
    }

    private static void InfluxTests(Uri influx)
    {
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ok = InfluxWriter.Post(WriteUri(influx, "harness", WriterPassword), Lines($"harness_test,server=h value=1i {stamp}\nharness_test,server=h value=2i {stamp + 1}\n"), 15000);
        Check(ok.Outcome == SendOutcome.Sent && ok.StatusCode == 204, "influx: a good batch is sent, HTTP 204 (" + Describe(ok) + ")");

        string read;
        using (var client = new WebClient())
        {
            read = client.DownloadString(new Uri(influx, $"/query?db=harness&u=writer&p={WriterPassword}&q=" + Uri.EscapeDataString($"SELECT count(value) FROM harness_test WHERE time >= {stamp}ms")));
        }
        Check(read.Contains("[\"1970-01-01T00:00:00Z\",2]") || read.Contains(",2]]"), "influx: both points read back (" + read.Trim() + ")");

        var wrongPassword = InfluxWriter.Post(WriteUri(influx, "harness", "wrongpassword9"), Lines($"harness_test value=3i {stamp}\n"), 15000);
        Check(wrongPassword.Outcome == SendOutcome.Retry && wrongPassword.StatusCode == 401, "influx: a wrong password is HTTP 401 and kept for a retry (" + Describe(wrongPassword) + ")");
        Check(!Leaks(wrongPassword, "wrongpassword9"), "influx: the 401's error and body do not contain the password");

        var badLine = InfluxWriter.Post(WriteUri(influx, "harness", WriterPassword), Lines("this is not line protocol\n"), 15000);
        Check(badLine.Outcome == SendOutcome.Reject && badLine.StatusCode == 400, "influx: bad line protocol is HTTP 400 and dropped (" + Describe(badLine) + ")");

        var noDatabase = InfluxWriter.Post(WriteUri(influx, "nosuchdb", WriterPassword), Lines($"harness_test value=4i {stamp}\n"), 15000);
        Check(noDatabase.Outcome == SendOutcome.Reject && noDatabase.StatusCode == 404, "influx: a missing database is HTTP 404 and dropped (" + Describe(noDatabase) + ")");
    }

    private static void UnreachableTests()
    {
        const string secret = "harnesssecret7";

        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var closedPort = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var watch = Stopwatch.StartNew();
        var refused = InfluxWriter.Post(new Uri($"http://127.0.0.1:{closedPort}/write?db=x&precision=ms&u=writer&p={secret}"), Lines("m v=1i\n"), 15000);
        Check(refused.Outcome == SendOutcome.Retry && refused.StatusCode == 0 && watch.ElapsedMilliseconds < 10000, "unreachable: a refused connection is kept for a retry, quickly (" + Describe(refused) + ", " + watch.ElapsedMilliseconds + " ms)");
        Check(!Leaks(refused, secret), "unreachable: the refusal's error does not contain the password");

        var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var silentPort = ((IPEndPoint)silent.LocalEndpoint).Port;
        var accepted = new Thread(() => { try { var c = silent.AcceptTcpClient(); Thread.Sleep(20000); c.Close(); } catch { } }) { IsBackground = true };
        accepted.Start();
        watch.Restart();
        var timedOut = InfluxWriter.Post(new Uri($"http://127.0.0.1:{silentPort}/write?db=x&precision=ms&u=writer&p={secret}"), Lines("m v=1i\n"), 2000);
        var elapsed = watch.ElapsedMilliseconds;
        Check(timedOut.Outcome == SendOutcome.Retry && timedOut.StatusCode == 0 && elapsed >= 1500 && elapsed < 10000, "unreachable: a server that never answers times out and is kept for a retry (" + Describe(timedOut) + ", " + elapsed + " ms with a 2000 ms timeout)");
        Check(!Leaks(timedOut, secret), "unreachable: the timeout's error does not contain the password");
        silent.Stop();

        var unresolvable = InfluxWriter.Post(new Uri($"http://no-such-host.invalid:8086/write?db=x&precision=ms&u=writer&p={secret}"), Lines("m v=1i\n"), 15000);
        Check(unresolvable.Outcome == SendOutcome.Retry && unresolvable.StatusCode == 0, "unreachable: a name that does not resolve is kept for a retry (" + Describe(unresolvable) + ")");
        Check(!Leaks(unresolvable, secret), "unreachable: the resolver error does not contain the password");
    }

    private static void CannedAnswerTests()
    {
        const string secret = "harnesssecret7";
        var cases = new[]
        {
            new { Status = "302 Found", Extra = "Location: http://elsewhere.invalid/write\r\n", Code = 302, Outcome = SendOutcome.Reject, What = "a redirect is not followed (the URL carries the password) and the batch is dropped" },
            new { Status = "503 Service Unavailable", Extra = "", Code = 503, Outcome = SendOutcome.Retry, What = "a 503 is kept for a retry" },
            new { Status = "429 Too Many Requests", Extra = "", Code = 429, Outcome = SendOutcome.Retry, What = "a 429 is kept for a retry" },
            new { Status = "413 Request Entity Too Large", Extra = "", Code = 413, Outcome = SendOutcome.Reject, What = "a 413 is dropped" },
        };

        foreach (var c in cases)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var answer = $"HTTP/1.1 {c.Status}\r\n{c.Extra}Content-Type: text/plain\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            var server = new Thread(() => AnswerOnce(listener, answer)) { IsBackground = true };
            server.Start();

            var result = InfluxWriter.Post(new Uri($"http://127.0.0.1:{port}/write?db=x&precision=ms&u=writer&p={secret}"), Lines("m v=1i\n"), 5000);
            Check(result.Outcome == c.Outcome && result.StatusCode == c.Code, "canned: " + c.What + " (" + Describe(result) + ")");
            server.Join(5000);
            listener.Stop();
        }
    }

    // Two writes in a row to a server that would happily keep the connection open must still arrive
    // on two separate connections, each asking for the connection to be closed: a pooled connection
    // that dies silently is what made Solo Weekly's writes wait out the whole timeout.
    private sealed class ConnectionCounts
    {
        public int Connections;
        public int Requests;
        public int CloseRequested;
    }

    private static void FreshConnectionTests()
    {
        const string secret = "harnesssecret7";
        var counts = new ConnectionCounts();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptor = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    var client = listener.AcceptTcpClient();
                    Interlocked.Increment(ref counts.Connections);
                    new Thread(() => ServeKeepAlive(client, counts)) { IsBackground = true }.Start();
                }
            }
            catch
            {
                // the listener was stopped
            }
        }) { IsBackground = true };
        acceptor.Start();

        var uri = new Uri($"http://127.0.0.1:{port}/write?db=x&precision=ms&u=writer&p={secret}");
        var first = InfluxWriter.Post(uri, Lines("m v=1i\n"), 5000);
        var second = InfluxWriter.Post(uri, Lines("m v=2i\n"), 5000);
        Thread.Sleep(300);
        listener.Stop();

        Check(first.Outcome == SendOutcome.Sent && second.Outcome == SendOutcome.Sent, "fresh connection: both writes are sent (" + Describe(first) + "; " + Describe(second) + ")");
        Check(counts.Connections == 2 && counts.Requests == 2, "fresh connection: two writes open two connections, never reusing one (" + counts.Connections + " connections, " + counts.Requests + " requests)");
        Check(counts.CloseRequested == 2, "fresh connection: each write asks for its connection to be closed (" + counts.CloseRequested + " of 2 sent Connection: close)");
    }

    // Answers every request on one connection with 204 and keeps the connection open, as a
    // keep-alive server does, until the client closes it.
    private static void ServeKeepAlive(TcpClient client, ConnectionCounts counts)
    {
        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                client.ReceiveTimeout = 10000;
                var reader = new StreamReader(stream, Encoding.ASCII);
                while (true)
                {
                    var requestLine = reader.ReadLine();
                    if (string.IsNullOrEmpty(requestLine)) return;

                    var contentLength = 0;
                    var close = false;
                    string line;
                    while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) contentLength = int.Parse(line.Substring(15).Trim());
                        if (line.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase) && line.Substring(11).Trim().Equals("close", StringComparison.OrdinalIgnoreCase)) close = true;
                    }

                    var body = new char[contentLength];
                    var read = 0;
                    while (read < contentLength)
                    {
                        var n = reader.Read(body, read, contentLength - read);
                        if (n <= 0) return;
                        read += n;
                    }

                    Interlocked.Increment(ref counts.Requests);
                    if (close) Interlocked.Increment(ref counts.CloseRequested);

                    var bytes = Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: keep-alive\r\n\r\n");
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                }
            }
        }
        catch
        {
            // the client closed the connection, or the read timed out: the test reports what arrived
        }
    }

    private static void AnswerOnce(TcpListener listener, string answer)
    {
        try
        {
            using (var client = listener.AcceptTcpClient())
            using (var stream = client.GetStream())
            {
                var reader = new StreamReader(stream, Encoding.ASCII);
                var contentLength = 0;
                string line;
                while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) contentLength = int.Parse(line.Substring(15).Trim());
                }

                var body = new char[contentLength];
                var read = 0;
                while (read < contentLength)
                {
                    var n = reader.Read(body, read, contentLength - read);
                    if (n <= 0) break;
                    read += n;
                }

                var bytes = Encoding.ASCII.GetBytes(answer);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }
        }
        catch
        {
            // the test that drives this one reports the failure
        }
    }

    private static bool Leaks(SendResult result, string secret)
    {
        return (result.Error ?? "").Contains(secret) || (result.Body ?? "").Contains(secret);
    }

    private static void WaitForInflux(Uri influx)
    {
        for (var i = 0; i < 60; i++)
        {
            try
            {
                // Ready once the image's init script has made the writer and the database, not at the first /ping.
                using (var client = new WebClient())
                {
                    var databases = client.DownloadString(new Uri(influx, $"/query?u=writer&p={WriterPassword}&q=SHOW%20DATABASES"));
                    if (databases.Contains("\"harness\"")) return;
                }
            }
            catch
            {
                // not up yet
            }

            Thread.Sleep(1000);
        }

        Console.WriteLine("InfluxDB did not answer /ping within a minute");
        Environment.Exit(2);
    }
}
