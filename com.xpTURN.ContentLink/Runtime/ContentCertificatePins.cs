using System;
using System.Security.Cryptography;
using System.Text;
using UnityEngine.Networking;

namespace xpTURN.ContentLink
{
    /// <summary>
    /// Accepts a server whose leaf certificate carries one of the pinned keys — the SHA-256 of its SubjectPublicKeyInfo. One per
    /// remote request: the engine disposes a request's handler with it. It replaces the system's check, so expiry and host name are
    /// not looked at. The engine calls it on a worker thread, for every https hop of a request (a redirect included); it never throws.
    /// </summary>
    sealed class ContentCertificatePins : CertificateHandler
    {
        public const string Prefix = "sha256/";

        static readonly byte[] s_TbsOrder = { 0x02, 0x30, 0x30, 0x30, 0x30 };   // serialNumber · signature · issuer · validity · subject

        readonly byte[][] m_Pins;

        /// <summary>Why the last certificate was refused (the server's pin, or that it could not be read); null while none was.</summary>
        internal string Refused;

        internal ContentCertificatePins(byte[][] pins) { m_Pins = pins; }

        protected override bool ValidateCertificate(byte[] certificateData)
        {
            try
            {
                var der = Der(certificateData);
                if (der == null || !TrySpki(der, out int offset, out int length)) { Refused = "the server's certificate could not be read"; return false; }
                byte[] hash;
                using (var sha = SHA256.Create()) hash = sha.ComputeHash(der, offset, length);
                for (int i = 0; i < m_Pins.Length; ++i) if (Same(m_Pins[i], hash)) return true;
                Refused = $"the server's key is {Prefix}{Convert.ToBase64String(hash)}, not one of the {m_Pins.Length} certificate pins";
                return false;
            }
            catch (Exception e) { Refused = $"the server's certificate could not be read ({e.GetType().Name})"; return false; }
        }

        /// <summary>The pins as bytes — null for none; ArgumentException names the one that is not "sha256/" and the base64 of 32 bytes.</summary>
        internal static byte[][] Parse(string[] pins)
        {
            if (pins == null || pins.Length == 0) return null;
            var parsed = new byte[pins.Length][];
            for (int i = 0; i < pins.Length; ++i)
            {
                var s = pins[i];
                byte[] b = null;
                if (s != null && s.StartsWith(Prefix, StringComparison.Ordinal))
                    try { b = Convert.FromBase64String(s.Substring(Prefix.Length)); } catch (FormatException) { }
                if (b == null || b.Length != 32)
                    throw new ArgumentException($"[ContentLink] certificate pin {i} ('{s}') is not '{Prefix}' and the base64 of a key's SHA-256 (32 bytes).", "options");
                parsed[i] = b;
            }
            return parsed;
        }

        /// <summary>DER as it came, or the first certificate of a PEM text; null when it is neither.</summary>
        static byte[] Der(byte[] data)
        {
            if (data == null || data.Length == 0) return null;
            if (data[0] == 0x30) return data;
            const string begin = "-----BEGIN CERTIFICATE-----", end = "-----END CERTIFICATE-----";
            var text = Encoding.ASCII.GetString(data);
            int b = text.IndexOf(begin, StringComparison.Ordinal);
            if (b < 0) return null;
            b += begin.Length;
            int e = text.IndexOf(end, b, StringComparison.Ordinal);
            if (e < 0) return null;
            try { return Convert.FromBase64String(text.Substring(b, e - b)); } catch (FormatException) { return null; }
        }

        /// <summary>
        /// Where the SubjectPublicKeyInfo — tag, length and content — lies in a DER certificate: Certificate { tbsCertificate {
        /// [0] version (optional), serialNumber, signature, issuer, validity, subject, subjectPublicKeyInfo, … }, … }.
        /// </summary>
        internal static bool TrySpki(byte[] der, out int offset, out int length)
        {
            offset = length = 0;
            if (der == null) return false;
            if (!Element(der, 0, der.Length, out byte tag, out int body, out int next) || tag != 0x30) return false;   // Certificate
            if (!Element(der, body, next, out tag, out int tbs, out int tbsEnd) || tag != 0x30) return false;          // tbsCertificate
            int p = tbs;
            if (!Element(der, p, tbsEnd, out tag, out _, out next)) return false;
            if (tag == 0xA0) p = next;                                                                                  // [0] version
            for (int i = 0; i < s_TbsOrder.Length; ++i)
            {
                if (!Element(der, p, tbsEnd, out tag, out _, out next) || tag != s_TbsOrder[i]) return false;
                p = next;
            }
            if (!Element(der, p, tbsEnd, out tag, out _, out next) || tag != 0x30) return false;
            offset = p;
            length = next - p;
            return true;
        }

        /// <summary>One element at p, inside [p, end): its tag, where its content starts and where it ends. False when it does not fit.</summary>
        static bool Element(byte[] d, int p, int end, out byte tag, out int body, out int next)
        {
            tag = 0; body = next = 0;
            if (p >= end) return false;
            tag = d[p++];
            if ((tag & 0x1F) == 0x1F || p >= end) return false;   // a multi-byte tag does not occur in these fields
            int first = d[p++], len;
            if (first < 0x80) len = first;
            else
            {
                int n = first & 0x7F;
                if (n == 0 || n > 3 || end - p < n) return false;   // indefinite, or longer than 16 MB
                len = 0;
                while (n-- > 0) len = (len << 8) | d[p++];
            }
            if (len > end - p) return false;
            body = p;
            next = p + len;
            return true;
        }

        static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; ++i) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
