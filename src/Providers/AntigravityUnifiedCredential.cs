using System;
using System.Collections.Generic;
using System.Text;
using AntigravitySwitcher.Models;
using AntigravitySwitcher.Security;

namespace AntigravitySwitcher.Providers
{
    /// <summary>
    /// Strict parser & normalizer for Antigravity Desktop App v44.9+ unified OAuth credentials
    /// stored in Windows Credential Manager under target "gemini:antigravity-unified".
    /// Preserves 100% of unknown JSON fields (writer_id, user_tier, scopes, etc.) verbatim.
    /// </summary>
    public static class AntigravityUnifiedCredential
    {
        public const string ProviderId = "antigravity-desktop";
        public const string UnifiedWindowsTargetName = "gemini:antigravity-unified";
        public const string UnifiedWindowsUserName = "antigravity-unified";
        public const string LegacyCliTargetName = "gemini:antigravity";
        public const string IsolatedTokenFileName = "antigravity-oauth-token";
        public const string IsolatedUnifiedTokenFileName = "antigravity-oauth-token-unified";
        public const string GoKeyringBase64Prefix = "go-keyring-base64:";
        public const int MaxWinCredBytes = 2560;

        public static string CanonicalizeEmail(string email)
        {
            if (string.IsNullOrWhiteSpace(email))
            {
                return string.Empty;
            }
            return email.Trim().ToLowerInvariant();
        }

        /// <summary>
        /// Decodes go-keyring-base64: (UTF-8 or UTF-16LE) if present and returns clean UTF-8 JSON bytes.
        /// Antigravity Desktop App v44.9.1 writes raw UTF-8 JSON directly to gemini:antigravity-unified.
        /// </summary>
        public static byte[] DecodeRawPayload(byte[] rawBytes)
        {
            if (rawBytes == null || rawBytes.Length == 0)
            {
                throw new InvalidOperationException("Credential payload is empty.");
            }

            // Check UTF-16LE go-keyring-base64: prefix
            if (rawBytes.Length >= 36 && rawBytes[1] == 0 && rawBytes[3] == 0)
            {
                string asUtf16 = Encoding.Unicode.GetString(rawBytes).TrimEnd('\0').Trim();
                if (asUtf16.StartsWith(GoKeyringBase64Prefix, StringComparison.Ordinal))
                {
                    string b64 = asUtf16.Substring(GoKeyringBase64Prefix.Length).Trim();
                    return Convert.FromBase64String(b64);
                }
                if (asUtf16.StartsWith("{", StringComparison.Ordinal))
                {
                    return new UTF8Encoding(false).GetBytes(asUtf16);
                }
            }

            // Strip UTF-8 BOM if present
            int offset = 0;
            if (rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
            {
                offset = 3;
            }

            string asUtf8 = Encoding.UTF8.GetString(rawBytes, offset, rawBytes.Length - offset).TrimEnd('\0').Trim();
            if (asUtf8.StartsWith(GoKeyringBase64Prefix, StringComparison.Ordinal))
            {
                string b64 = asUtf8.Substring(GoKeyringBase64Prefix.Length).Trim();
                return Convert.FromBase64String(b64);
            }

            return new UTF8Encoding(false).GetBytes(asUtf8);
        }

        public static ParsedCredential ParseAndValidate(byte[] rawBytes, bool ensureUnifiedFlag)
        {
            byte[] decoded = DecodeRawPayload(rawBytes);
            string jsonText = Encoding.UTF8.GetString(decoded).Trim();

            Dictionary<string, object> root = JsonCodec.DeserializeObject(jsonText);
            if (root == null)
            {
                throw new InvalidOperationException("Antigravity credential is not a valid JSON object.");
            }

            Dictionary<string, object> tokenObj = JsonCodec.GetObject(root, "token");
            if (tokenObj == null)
            {
                throw new InvalidOperationException("Antigravity credential is missing the 'token' object.");
            }

            string accessToken = JsonCodec.GetString(tokenObj, "access_token");
            string refreshToken = JsonCodec.GetString(tokenObj, "refresh_token");
            if (string.IsNullOrWhiteSpace(accessToken) && string.IsNullOrWhiteSpace(refreshToken))
            {
                throw new InvalidOperationException("Antigravity credential has neither access_token nor refresh_token.");
            }

            string email = JsonCodec.GetString(root, "id_token_email");
            if (string.IsNullOrWhiteSpace(email))
            {
                email = JsonCodec.GetString(root, "email");
            }
            if (string.IsNullOrWhiteSpace(email))
            {
                email = TryExtractEmailFromIdToken(JsonCodec.GetString(root, "id_token"));
            }
            if (string.IsNullOrWhiteSpace(email))
            {
                email = TryExtractEmailFromIdToken(JsonCodec.GetString(tokenObj, "id_token"));
            }

            string canonical = CanonicalizeEmail(email);
            if (string.IsNullOrWhiteSpace(canonical) || canonical.IndexOf('@') <= 0)
            {
                throw new InvalidOperationException("Antigravity credential does not contain a valid Google account email (id_token_email).");
            }

            bool unified = JsonCodec.GetBool(root, "unified", false);
            byte[] normalizedBytes;
            if (ensureUnifiedFlag && !unified)
            {
                root["unified"] = true;
                unified = true;
                normalizedBytes = new UTF8Encoding(false).GetBytes(JsonCodec.SerializeCompact(root));
            }
            else
            {
                // Preserve exact original UTF-8 JSON bytes verbatim (every field, order, writer_id, etc.)
                normalizedBytes = decoded;
            }

            ParsedCredential parsed = new ParsedCredential();
            parsed.IdentityKey = canonical;
            parsed.Email = email.Trim();
            parsed.CanonicalEmail = canonical;
            parsed.AuthMethod = JsonCodec.GetString(root, "auth_method") ?? string.Empty;
            parsed.UserTier = JsonCodec.GetString(root, "user_tier") ?? string.Empty;
            parsed.Unified = unified;
            parsed.WriterId = JsonCodec.GetString(root, "writer_id") ?? string.Empty;
            parsed.HasRefreshToken = !string.IsNullOrWhiteSpace(refreshToken);
            parsed.NormalizedRawBytes = normalizedBytes;
            return parsed;
        }

        private static string TryExtractEmailFromIdToken(string jwt)
        {
            if (string.IsNullOrWhiteSpace(jwt)) return null;
            string[] parts = jwt.Split('.');
            if (parts.Length < 2) return null;
            try
            {
                string payload = parts[1].Replace('-', '+').Replace('_', '/');
                int mod = payload.Length % 4;
                if (mod == 2) payload += "==";
                else if (mod == 3) payload += "=";
                byte[] bytes = Convert.FromBase64String(payload);
                string json = Encoding.UTF8.GetString(bytes);
                Dictionary<string, object> dict = JsonCodec.DeserializeObject(json);
                return JsonCodec.GetString(dict, "email");
            }
            catch
            {
                return null;
            }
        }
    }
}
