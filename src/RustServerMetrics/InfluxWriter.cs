using System;
using System.IO;
using System.Net;
using System.Text;

namespace RustServerMetrics
{
    internal enum SendOutcome
    {
        // InfluxDB accepted the batch.
        Sent,
        // The batch did not get through but may on a later attempt: keep it and try again.
        Retry,
        // InfluxDB answered and will not take this batch as it is: sending it again cannot help.
        Reject
    }

    internal struct SendResult
    {
        public SendOutcome Outcome;
        public int StatusCode; // 0 when no HTTP response came back
        public string Error;   // never contains the request URL, which carries the password
        public string Body;    // the start of InfluxDB's answer to a failed write, if any
    }

    // Posts one batch of line protocol to InfluxDB's /write endpoint with .NET's HttpWebRequest.
    //
    // Not UnityWebRequest: since Rust's 2026-12-18 build (Unity 6000.3), the player refuses any
    // UnityWebRequest to an http:// URL with "InvalidOperationException: Insecure connection not
    // allowed", and InfluxDB on a private network is usually plain http. Mono's System.Net does not
    // read that Unity setting.
    //
    // Opens a fresh connection for every batch and closes it afterwards (KeepAlive off). A pooled
    // keep-alive connection that dies silently on the way, as one did repeatedly on Solo Weekly's
    // tailnet path to InfluxDB, makes the next write wait out the whole timeout before the retry
    // gets through on a new connection. One connection a few seconds apart costs nothing.
    //
    // Has no Unity dependency, blocks for up to the timeout, and never throws: call it off the main
    // thread (ReportUploader runs it with Task.Run).
    internal static class InfluxWriter
    {
        private const int MaxBodyChars = 512;

        public static SendResult Post(Uri uri, byte[] body, int timeoutMs)
        {
            HttpWebResponse response = null;
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(uri);
                request.Method = "POST";
                request.ContentType = "text/plain; charset=utf-8";
                request.ContentLength = body.Length;
                request.Timeout = timeoutMs;
                request.ReadWriteTimeout = timeoutMs;
                request.KeepAlive = false; // a new connection per batch; see the class comment
                request.AllowAutoRedirect = false; // the URL carries the credentials; never send them on to another address
                request.ServicePoint.Expect100Continue = false;

                using (var stream = request.GetRequestStream())
                {
                    stream.Write(body, 0, body.Length);
                }

                response = (HttpWebResponse)request.GetResponse();
                var code = (int)response.StatusCode;
                return Result(Classify(code), code, code >= 200 && code < 300 ? null : "HTTP " + code, null);
            }
            catch (WebException e)
            {
                response = e.Response as HttpWebResponse;
                if (response != null)
                {
                    var code = (int)response.StatusCode;
                    return Result(Classify(code), code, "HTTP " + code, Scrub(ReadBody(response), uri));
                }

                return Result(SendOutcome.Retry, 0, Scrub(e.Status + ": " + e.Message, uri), null);
            }
            catch (Exception e)
            {
                return Result(SendOutcome.Retry, 0, Scrub(e.GetType().Name + ": " + e.Message, uri), null);
            }
            finally
            {
                try
                {
                    response?.Close();
                }
                catch
                {
                    // closing a response that failed half way can throw; there is nothing left to do with it
                }
            }
        }

        // 2xx is sent. A wrong password (401, 403), a timeout or throttle (408, 429) and a server
        // fault (5xx) may clear, so the batch is kept and tried again. Anything else (400 bad line
        // protocol, 404 no such database, 413 too large, a 3xx redirect) would fail the same way
        // every time, so the batch is dropped.
        public static SendOutcome Classify(int statusCode)
        {
            if (statusCode >= 200 && statusCode < 300) return SendOutcome.Sent;
            if (statusCode == 401 || statusCode == 403 || statusCode == 408 || statusCode == 429 || statusCode >= 500) return SendOutcome.Retry;
            return SendOutcome.Reject;
        }

        // Removes the request URL, and its query on its own, from a message: the query holds u= and p=.
        public static string Scrub(string message, Uri uri)
        {
            if (string.IsNullOrEmpty(message) || uri == null) return message;
            foreach (var secret in new[] { uri.OriginalString, uri.AbsoluteUri, uri.ToString(), uri.PathAndQuery, uri.Query, Uri.UnescapeDataString(uri.Query) })
            {
                if (secret.Length > 1) message = message.Replace(secret, "<url>");
            }

            return message;
        }

        private static SendResult Result(SendOutcome outcome, int statusCode, string error, string body)
        {
            return new SendResult { Outcome = outcome, StatusCode = statusCode, Error = error, Body = body };
        }

        private static string ReadBody(HttpWebResponse response)
        {
            try
            {
                using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    var buffer = new char[MaxBodyChars];
                    var read = reader.ReadBlock(buffer, 0, buffer.Length);
                    return new string(buffer, 0, read).Trim();
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
