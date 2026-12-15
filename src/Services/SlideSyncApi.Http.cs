using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ClassSoftwareHub.Desktop.Services
{
    public sealed partial class SlideSyncApi : IDisposable
    {
        private static async Task<(string? Body, string? Error)> ReadBodyAsync(
            NetworkStream stream, byte[] leftover, Dictionary<string, string> headers, CancellationToken token)
        {
            if (!headers.TryGetValue("Content-Length", out var raw)) return ("", null);
            if (!int.TryParse(raw, out var length) || length < 0) return (null, "bad_content_length");
            if (length == 0) return ("", null);
            if (length > MaxBodyBytes) return (null, "body_too_large");

            var body = new byte[length];
            var read = Math.Min(leftover.Length, length);
            if (read > 0) Array.Copy(leftover, body, read);
            while (read < length)
            {
                var n = await stream.ReadAsync(body.AsMemory(read, length - read), token).ConfigureAwait(false);
                if (n <= 0) break;
                read += n;
            }
            // 对端提前断开时不能把半截 JSON 当成完整请求继续处理。
            if (read < length) return (null, "body_incomplete");
            return (Encoding.UTF8.GetString(body, 0, read), null);
        }

        private static Task WriteBodyErrorAsync(NetworkStream stream, string error)
        {
            return WriteJsonAsync(stream, 400,
                JsonSerializer.Serialize(new { error }, JsonOptions));
        }

        private bool TokenOk(string? given)
        {
            if (string.IsNullOrEmpty(_token) || string.IsNullOrEmpty(given)) return false;
            var a = Encoding.UTF8.GetBytes(given);
            var b = Encoding.UTF8.GetBytes(_token);
            return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
        }

        private static Dictionary<string, string> ParseHeaders(string[] lines)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var idx = line.IndexOf(':');
                if (idx <= 0) continue;
                headers[line.Substring(0, idx).Trim()] = line.Substring(idx + 1).Trim();
            }
            return headers;
        }

        private static string QueryValue(string query, string key)
        {
            foreach (var pair in query.Split('&'))
            {
                var idx = pair.IndexOf('=');
                if (idx <= 0) continue;
                if (!pair.Substring(0, idx).Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                try { return Uri.UnescapeDataString(pair.Substring(idx + 1)); }
                catch { return pair.Substring(idx + 1); }
            }
            return "";
        }

        private static async Task WriteJsonAsync(NetworkStream stream, int status, string json)
        {
            var body = Encoding.UTF8.GetBytes(json);
            var reason = status switch
            {
                200 => "OK",
                202 => "Accepted",
                400 => "Bad Request",
                401 => "Unauthorized",
                404 => "Not Found",
                409 => "Conflict",
                _ => "Error",
            };
            var head = "HTTP/1.1 " + status + " " + reason + "\r\n"
                + "Content-Type: application/json; charset=utf-8\r\n"
                + "Content-Length: " + body.Length + "\r\n"
                + "Connection: close\r\n"
                + "Cache-Control: no-store\r\n"
                + "X-Content-Type-Options: nosniff\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head)).ConfigureAwait(false);
            await stream.WriteAsync(body).ConfigureAwait(false);
        }
    }
}
