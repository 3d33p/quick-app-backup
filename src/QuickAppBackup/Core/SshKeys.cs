using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace QuickAppBackup.Core
{
    /// <summary>Finds private keys that work without a passphrase, so nobody copies one to a shared or cloud folder by accident.</summary>
    public static class SshKeys
    {
        const int MaxKey = 64 * 1024;

        /// <summary>Names of the files that hold an unprotected private key.</summary>
        public static List<string> Unprotected(string folder, List<string> exclude) =>
            Engine.Walk(folder, exclude).Where(f => IsUnprotected(Read(Path.Combine(folder, f)))).ToList();

        static string Read(string file)
        {
            try
            {
                file = Tools.Long(file);
                if (new FileInfo(file).Length > MaxKey) return "";
                using (var r = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))) return r.ReadToEnd();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return ""; }
        }

        public static bool IsPrivateKey(string text) => text.Contains("PRIVATE KEY-----") || text.StartsWith("PuTTY-User-Key-File");

        public static bool IsUnprotected(string text)
        {
            if (text.StartsWith("PuTTY-User-Key-File")) return text.Contains("Encryption: none");
            const string begin = "-----BEGIN OPENSSH PRIVATE KEY-----", end = "-----END OPENSSH PRIVATE KEY-----";
            int from = text.IndexOf(begin, StringComparison.Ordinal);
            if (from < 0) return IsPrivateKey(text) && !text.Contains("ENCRYPTED");

            int to = text.IndexOf(end, from, StringComparison.Ordinal);
            if (to < 0) return true; // can't tell, so better to ask
            byte[] data;
            try { data = Convert.FromBase64String(text.Substring(from + begin.Length, to - from - begin.Length)); }
            catch (FormatException) { return true; }
            // "openssh-key-v1", a zero byte, then the name of the cipher with its length in front.
            string raw = Encoding.ASCII.GetString(data);
            if (!raw.StartsWith("openssh-key-v1\0\0\0\0\u0004none")) return false;
            // With a security key the file is useless without the hardware.
            return !raw.Contains("sk-ssh-") && !raw.Contains("sk-ecdsa-");
        }
    }
}
