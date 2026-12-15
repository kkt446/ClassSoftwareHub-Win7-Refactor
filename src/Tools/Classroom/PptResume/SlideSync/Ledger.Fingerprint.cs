using System;
using System.IO;
using System.Security.Cryptography;

namespace ClassSoftwareHub.Desktop.SlideSync
{
    public sealed partial class Ledger
    {
        static DateTime LastUsed(SessionRecord r)
        {
            if (r == null) return DateTime.MinValue;
            DateTime t;
            if (!string.IsNullOrEmpty(r.EndedAt)
                && DateTime.TryParse(r.EndedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out t)) return t;
            if (!string.IsNullOrEmpty(r.StartedAt)
                && DateTime.TryParse(r.StartedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out t)) return t;
            return DateTime.MinValue;
        }

        /// <summary>
        /// Cheap "has this deck been edited since" check. Reading a whole lecture deck on
        /// every launch would be wasteful, but the container is rewritten on every save, so
        /// hashing the head and tail plus the length catches edits reliably.
        /// </summary>
        public static string Fingerprint(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "";
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sha = SHA256.Create())
                {
                    var len = fs.Length;
                    var buf = new byte[64 * 1024];
                    var collected = new MemoryStream();
                    int read = fs.Read(buf, 0, buf.Length);
                    collected.Write(buf, 0, read);
                    if (len > buf.Length)
                    {
                        fs.Seek(Math.Max(0, len - buf.Length), SeekOrigin.Begin);
                        read = fs.Read(buf, 0, buf.Length);
                        collected.Write(buf, 0, read);
                    }
                    var lenBytes = BitConverter.GetBytes(len);
                    collected.Write(lenBytes, 0, lenBytes.Length);
                    return Convert.ToHexString(sha.ComputeHash(collected.ToArray()));
                }
            }
            catch { return ""; }
        }
    }
}
