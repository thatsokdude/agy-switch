using System;
using System.Collections.Generic;
using System.Text;
using AntigravitySwitcher.Models;
using AntigravitySwitcher.Security;

namespace AntigravitySwitcher.Providers
{
    /// <summary>
    /// Parses & validates OpenAI Codex Desktop App ~/.codex/auth.json credentials.
    /// Extracts email, display name, chatgpt_account_id, and chatgpt_plan_type directly from the
    /// JWT id_token while preserving 100% of original JSON fields verbatim.
    /// </summary>
    public static class CodexCredential
    {
        public const string ProviderId = "codex-desktop";

        public static ParsedCredential ParseAndValidate(byte[] rawBytes)
        {
            if (rawBytes == null || rawBytes.Length == 0)
            {
                throw new InvalidOperationException("Codex auth.json payload is empty.");
            }

            int offset = 0;
            if (rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
            {
                offset = 3;
            }

            string jsonText = Encoding.UTF8.GetString(rawBytes, offset, rawBytes.Length - offset).TrimEnd('\0').Trim();
            Dictionary<string, object> root = JsonCodec.DeserializeObject(jsonText);
            if (root == null)
            {
                throw new InvalidOperationException("Codex auth.json is not a valid JSON object.");
            }

            string authMode = JsonCodec.GetString(root, "auth_mode") ?? string.Empty;
            Dictionary<string, object> tokens = JsonCodec.GetObject(root, "tokens");
            if (tokens == null)
            {
                throw new InvalidOperationException("Codex auth.json does not contain a ChatGPT OAuth 'tokens' object.");
            }

            string idToken = JsonCodec.GetString(tokens, "id_token");
            string accessToken = JsonCodec.GetString(tokens, "access_token");
            string refreshToken = JsonCodec.GetString(tokens, "refresh_token");
            if (string.IsNullOrWhiteSpace(idToken) || (string.IsNullOrWhiteSpace(accessToken) && string.IsNullOrWhiteSpace(refreshToken)))
            {
                throw new InvalidOperationException("Codex auth.json is missing required OAuth tokens (id_token / access_token).");
            }

            Dictionary<string, object> idClaims = DecodeJwtClaims(idToken);
            if (idClaims == null)
            {
                throw new InvalidOperationException("Could not decode Codex id_token JWT claims.");
            }

            string email = JsonCodec.GetString(idClaims, "email");
            string name = JsonCodec.GetString(idClaims, "name") ?? string.Empty;

            Dictionary<string, object> openAiAuth = JsonCodec.GetObject(idClaims, "https://api.openai.com/auth");
            string accountId = JsonCodec.GetString(tokens, "account_id");
            if (string.IsNullOrWhiteSpace(accountId) && openAiAuth != null)
            {
                accountId = JsonCodec.GetString(openAiAuth, "chatgpt_account_id");
            }

            string planType = openAiAuth != null ? (JsonCodec.GetString(openAiAuth, "chatgpt_plan_type") ?? string.Empty) : string.Empty;
            string subUntil = openAiAuth != null ? (JsonCodec.GetString(openAiAuth, "chatgpt_subscription_active_until") ?? string.Empty) : string.Empty;

            if (string.IsNullOrWhiteSpace(email))
            {
                throw new InvalidOperationException("Codex id_token does not contain an email claim.");
            }

            string canonicalEmail = email.Trim().ToLowerInvariant();
            string cleanAccountId = (accountId ?? string.Empty).Trim().ToLowerInvariant();
            string identityKey = string.IsNullOrEmpty(cleanAccountId)
                ? canonicalEmail
                : (canonicalEmail + "|" + cleanAccountId);

            ParsedCredential parsed = new ParsedCredential();
            parsed.IdentityKey = identityKey;
            parsed.ExternalAccountId = cleanAccountId;
            parsed.Email = email.Trim();
            parsed.CanonicalEmail = canonicalEmail;
            parsed.DisplayName = name.Trim();
            parsed.AuthMethod = string.IsNullOrWhiteSpace(authMode) ? "chatgpt" : authMode.Trim();
            parsed.UserTier = FormatPlanLabel(planType);
            parsed.ExpiresAtUtc = subUntil;
            parsed.HasRefreshToken = !string.IsNullOrWhiteSpace(refreshToken);
            parsed.NormalizedRawBytes = new UTF8Encoding(false).GetBytes(jsonText);
            return parsed;
        }

        public static string FormatPlanLabel(string planType)
        {
            if (string.IsNullOrWhiteSpace(planType)) return string.Empty;
            string p = planType.Trim();
            if (p.Length == 1) return p.ToUpperInvariant();
            return char.ToUpperInvariant(p[0]) + p.Substring(1).ToLowerInvariant();
        }

        private static Dictionary<string, object> DecodeJwtClaims(string jwt)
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
                return JsonCodec.DeserializeObject(json);
            }
            catch
            {
                return null;
            }
        }
    }
}
