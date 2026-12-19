using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using FilmrauschDITSuite.Core.Security;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace FilmrauschDITSuite.Core.Sharing
{
    public sealed class EncryptedEnvelope
    {
        [JsonPropertyName("alg")] public string Algorithm { get; set; } = "AES-256-GCM";
        [JsonPropertyName("key_epoch")] public int KeyEpoch { get; set; } = 1;
        [JsonPropertyName("nonce")] public string Nonce { get; set; } = string.Empty;
        [JsonPropertyName("ciphertext")] public string Ciphertext { get; set; } = string.Empty;
        [JsonPropertyName("tag")] public string Tag { get; set; } = string.Empty;
    }

    public sealed class DeviceIdentity
    {
        public string DeviceId { get; set; } = Guid.NewGuid().ToString("D");
        public string PublicKeyBase64Url { get; set; } = string.Empty;
        public string PrivateKeyProtected { get; set; } = string.Empty;
        public string PublicKeyFingerprint { get; set; } = string.Empty;
        /// <summary>
        /// Optional user-chosen alias. Defaults to anonymous (e.g. "Device ab12") and NEVER reads OS username/PC name.
        /// </summary>
        public string DeviceAlias { get; set; } = string.Empty;
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// End-to-end encryption (AES-256-GCM) and Ed25519 device request signing for dit.filmrausch-production.com.
    /// Exact protocol match with docs/website-agent-prompt-v1.2.md.
    /// </summary>
    public static class ProjectShareCrypto
    {
        public static DeviceIdentity CreateNewDeviceIdentity(string? optionalAlias = null)
        {
            var gen = new Ed25519KeyPairGenerator();
            gen.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
            var kp = gen.GenerateKeyPair();

            byte[] pubBytes = ((Ed25519PublicKeyParameters)kp.Public).GetEncoded();
            byte[] privBytes = ((Ed25519PrivateKeyParameters)kp.Private).GetEncoded();

            byte[] fpHash = SHA256.HashData(pubBytes);
            string fp = $"{fpHash[0]:x2}{fpHash[1]:x2}:{fpHash[2]:x2}{fpHash[3]:x2}";
            string anonAlias = $"Device {fpHash[0]:x2}{fpHash[1]:x2}";

            return new DeviceIdentity
            {
                DeviceId = Guid.NewGuid().ToString("D"),
                PublicKeyBase64Url = Base64UrlEncode(pubBytes),
                PrivateKeyProtected = DpapiSecretProtector.Protect(Base64UrlEncode(privBytes)),
                PublicKeyFingerprint = fp,
                DeviceAlias = string.IsNullOrWhiteSpace(optionalAlias) ? anonAlias : optionalAlias.Trim(),
                CreatedUtc = DateTime.UtcNow
            };
        }

        public static byte[] GenerateRandomProjectKey()
        {
            byte[] key = new byte[32];
            RandomNumberGenerator.Fill(key);
            return key;
        }

        public static byte[] DerivePasswordWrappedKey(byte[] linkKey, string password, string shareId)
        {
            if (string.IsNullOrEmpty(password)) return linkKey;
            byte[] salt = SHA256.HashData(Encoding.UTF8.GetBytes($"filmrausch-dit-v1.2:{shareId}"));
            byte[] combined = new byte[linkKey.Length + Encoding.UTF8.GetByteCount(password)];
            Buffer.BlockCopy(linkKey, 0, combined, 0, linkKey.Length);
            Encoding.UTF8.GetBytes(password, 0, password.Length, combined, linkKey.Length);
            return Rfc2898DeriveBytes.Pbkdf2(combined, salt, iterations: 120_000, HashAlgorithmName.SHA256, outputLength: 32);
        }

        public static string BuildShareUrl(string serverBaseUrl, string shareId, byte[] projectKey)
        {
            string baseUrl = serverBaseUrl.TrimEnd('/');
            return $"{baseUrl}/p/{shareId}#k={Base64UrlEncode(projectKey)}";
        }

        public static bool TryParseShareUrl(string shareUrl, out string serverBaseUrl, out string shareId, out byte[] projectKey)
        {
            serverBaseUrl = "https://dit.filmrausch-production.com";
            shareId = string.Empty;
            projectKey = Array.Empty<byte>();
            if (string.IsNullOrWhiteSpace(shareUrl)) return false;

            try
            {
                var uri = new Uri(shareUrl.Trim());
                serverBaseUrl = $"{uri.Scheme}://{uri.Authority}";
                var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segs.Length < 2 || !string.Equals(segs[0], "p", StringComparison.OrdinalIgnoreCase))
                    return false;

                shareId = segs[1];
                string frag = uri.Fragment.TrimStart('#');
                foreach (var part in frag.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (part.StartsWith("k=", StringComparison.OrdinalIgnoreCase))
                    {
                        projectKey = Base64UrlDecode(part.Substring(2));
                        return projectKey.Length == 32 && !string.IsNullOrWhiteSpace(shareId);
                    }
                }
            }
            catch { }

            return false;
        }

        public static EncryptedEnvelope EncryptEnvelope(byte[] plaintextUtf8, byte[] key32, string shareId, int version, int keyEpoch = 1)
        {
            if (key32.Length != 32) throw new ArgumentException("AES-256-GCM requires a 32-byte key.");
            byte[] nonce = new byte[12];
            RandomNumberGenerator.Fill(nonce);
            byte[] ciphertext = new byte[plaintextUtf8.Length];
            byte[] tag = new byte[16];
            byte[] aad = Encoding.UTF8.GetBytes($"{shareId}|{version}|{keyEpoch}");

            using var aes = new AesGcm(key32, tagSizeInBytes: 16);
            aes.Encrypt(nonce, plaintextUtf8, ciphertext, tag, aad);

            return new EncryptedEnvelope
            {
                Algorithm = "AES-256-GCM",
                KeyEpoch = keyEpoch,
                Nonce = Base64UrlEncode(nonce),
                Ciphertext = Base64UrlEncode(ciphertext),
                Tag = Base64UrlEncode(tag)
            };
        }

        public static byte[] DecryptEnvelope(EncryptedEnvelope env, byte[] key32, string shareId, int version)
        {
            if (key32.Length != 32) throw new ArgumentException("AES-256-GCM requires a 32-byte key.");
            byte[] nonce = Base64UrlDecode(env.Nonce);
            byte[] ciphertext = Base64UrlDecode(env.Ciphertext);
            byte[] tag = Base64UrlDecode(env.Tag);
            byte[] plaintext = new byte[ciphertext.Length];
            byte[] aad = Encoding.UTF8.GetBytes($"{shareId}|{version}|{env.KeyEpoch}");

            using var aes = new AesGcm(key32, tagSizeInBytes: 16);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            return plaintext;
        }

        public static Dictionary<string, string> BuildSignedHeaders(
            DeviceIdentity identity,
            string httpMethod,
            string pathAndQuery,
            byte[] rawBody,
            long? unixTimestampOverride = null,
            string? nonceOverride = null)
        {
            long ts = unixTimestampOverride ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string nonce = nonceOverride ?? GenerateNonce();
            string bodySha = Convert.ToHexString(SHA256.HashData(rawBody ?? Array.Empty<byte>())).ToLowerInvariant();
            string canonical = $"{httpMethod.ToUpperInvariant()}\n{pathAndQuery}\n{ts}\n{nonce}\n{bodySha}";

            byte[] privBytes = Base64UrlDecode(DpapiSecretProtector.Unprotect(identity.PrivateKeyProtected));
            var signer = new Ed25519Signer();
            signer.Init(forSigning: true, new Ed25519PrivateKeyParameters(privBytes, 0));
            byte[] canonicalBytes = Encoding.UTF8.GetBytes(canonical);
            signer.BlockUpdate(canonicalBytes, 0, canonicalBytes.Length);
            byte[] sig = signer.GenerateSignature();

            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["X-FR-Device-Id"] = identity.DeviceId,
                ["X-FR-Timestamp"] = ts.ToString(),
                ["X-FR-Nonce"] = nonce,
                ["X-FR-Body-Sha256"] = bodySha,
                ["X-FR-Signature"] = Base64UrlEncode(sig)
            };
        }

        public static bool VerifySignedHeaders(
            string publicKeyBase64Url,
            string httpMethod,
            string pathAndQuery,
            byte[] rawBody,
            IReadOnlyDictionary<string, string> headers)
        {
            try
            {
                if (!headers.TryGetValue("X-FR-Timestamp", out var ts) ||
                    !headers.TryGetValue("X-FR-Nonce", out var nonce) ||
                    !headers.TryGetValue("X-FR-Body-Sha256", out var bodySha) ||
                    !headers.TryGetValue("X-FR-Signature", out var sigB64))
                    return false;

                string actualSha = Convert.ToHexString(SHA256.HashData(rawBody ?? Array.Empty<byte>())).ToLowerInvariant();
                if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actualSha), Encoding.ASCII.GetBytes(bodySha.ToLowerInvariant())))
                    return false;

                string canonical = $"{httpMethod.ToUpperInvariant()}\n{pathAndQuery}\n{ts}\n{nonce}\n{actualSha}";
                byte[] canonicalBytes = Encoding.UTF8.GetBytes(canonical);
                byte[] pubBytes = Base64UrlDecode(publicKeyBase64Url);
                byte[] sigBytes = Base64UrlDecode(sigB64);

                var verifier = new Ed25519Signer();
                verifier.Init(forSigning: false, new Ed25519PublicKeyParameters(pubBytes, 0));
                verifier.BlockUpdate(canonicalBytes, 0, canonicalBytes.Length);
                return verifier.VerifySignature(sigBytes);
            }
            catch
            {
                return false;
            }
        }

        public static string GenerateNonce()
        {
            byte[] bytes = new byte[16];
            RandomNumberGenerator.Fill(bytes);
            return Base64UrlEncode(bytes);
        }

        public static string Base64UrlEncode(byte[] data)
            => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public static byte[] Base64UrlDecode(string b64Url)
        {
            string s = b64Url.Replace('-', '+').Replace('_', '/');
            int pad = (4 - (s.Length % 4)) % 4;
            if (pad > 0) s += new string('=', pad);
            return Convert.FromBase64String(s);
        }
    }
}
