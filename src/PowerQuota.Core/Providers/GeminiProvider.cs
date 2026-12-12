using System.Net.Http.Headers;
using System.Text.Json;
using PowerQuota.Core.Models;
using PowerQuota.Core.Storage;

namespace PowerQuota.Core.Providers;

public class GeminiProvider : IProviderAdapter
{
    private const string PrimaryLoadCodeAssistUrl = "https://daily-cloudcode-pa.googleapis.com/v1internal:loadCodeAssist";
    private const string PrimaryRetrieveQuotaSummaryUrl = "https://daily-cloudcode-pa.googleapis.com/v1internal:retrieveUserQuotaSummary";
    private const string PrimaryRetrieveQuotaUrl = "https://daily-cloudcode-pa.googleapis.com/v1internal:retrieveUserQuota";
    private const string FallbackLoadCodeAssistUrl = "https://cloudcode-pa.googleapis.com/v1internal:loadCodeAssist";
    private const string FallbackRetrieveQuotaSummaryUrl = "https://cloudcode-pa.googleapis.com/v1internal:retrieveUserQuotaSummary";
    private const string FallbackRetrieveQuotaUrl = "https://cloudcode-pa.googleapis.com/v1internal:retrieveUserQuota";

    public ProviderId Id => ProviderId.Gemini;

    public async Task<UsageSnapshot> FetchAsync(AccountConfig account, WindowsCredentialVault vault, HttpClient client, CancellationToken ct = default)
    {
        var tokens = vault.GetTokens(account.Id) ?? new StoredTokens();
        var (scannedAt, scannedRt, scannedExp, scannedEmail) = HostCliScanner.ScanGeminiAntigravityCredentials();

        if (string.IsNullOrEmpty(tokens.AccessToken) && string.IsNullOrEmpty(tokens.RefreshToken))
        {
            if (!string.IsNullOrEmpty(scannedAt) || !string.IsNullOrEmpty(scannedRt))
            {
                tokens.AccessToken = scannedAt ?? string.Empty;
                tokens.RefreshToken = scannedRt;
                tokens.ExpiresAt = scannedExp;
                vault.SaveTokens(account.Id, tokens);
            }
            else
            {
                throw new InvalidOperationException("Gemini login required");
            }
        }
        else if (!string.IsNullOrEmpty(scannedAt) && scannedAt != tokens.AccessToken)
        {
            // Antigravity (or a prior refresh) rotated the on-disk credentials since we last cached it —
            // always prefer the freshest credentials.
            tokens.AccessToken = scannedAt;
            tokens.RefreshToken = scannedRt ?? tokens.RefreshToken;
            tokens.ExpiresAt = scannedExp ?? tokens.ExpiresAt;
            vault.SaveTokens(account.Id, tokens);
        }

        // Auto-refresh access token if close to expiry
        if (tokens.ExpiresAt.HasValue && tokens.ExpiresAt.Value <= DateTimeOffset.UtcNow.AddMinutes(2) && !string.IsNullOrEmpty(tokens.RefreshToken))
        {
            var (refreshedAt, refreshedExp) = await HostCliScanner.RefreshGeminiTokenAsync(tokens.RefreshToken, client, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(refreshedAt))
            {
                tokens.AccessToken = refreshedAt;
                tokens.ExpiresAt = refreshedExp;
                vault.SaveTokens(account.Id, tokens);
            }
        }

        if (string.IsNullOrEmpty(tokens.AccessToken))
        {
            throw new InvalidOperationException("Gemini login required");
        }

        string? planName = null;

        static HttpRequestMessage CreateRequest(string url, string accessToken)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            req.Headers.Add("User-Agent", "antigravity/2.11.0");
            req.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
            return req;
        }

        async Task<string> SendAuthorizedPostSingleUrlAsync(string url)
        {
            using var req = CreateRequest(url, tokens.AccessToken);
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);

            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized || resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                // 1. First check if Antigravity already refreshed the token in Credential Manager / on disk
                var (freshAt, freshRt, freshExp, _) = HostCliScanner.ScanGeminiAntigravityCredentials();
                if (!string.IsNullOrEmpty(freshAt) && freshAt != tokens.AccessToken)
                {
                    tokens.AccessToken = freshAt;
                    tokens.RefreshToken = freshRt ?? tokens.RefreshToken;
                    tokens.ExpiresAt = freshExp ?? tokens.ExpiresAt;
                    vault.SaveTokens(account.Id, tokens);

                    using var retryReq = CreateRequest(url, tokens.AccessToken);
                    using var retryResp = await client.SendAsync(retryReq, ct).ConfigureAwait(false);
                    if (retryResp.IsSuccessStatusCode)
                    {
                        return await retryResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    }
                }

                // 2. If still unauthorized, try refreshing via the OAuth refresh token
                if (!string.IsNullOrEmpty(tokens.RefreshToken))
                {
                    var (refreshedAt, refreshedExp) = await HostCliScanner.RefreshGeminiTokenAsync(tokens.RefreshToken, client, ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(refreshedAt))
                    {
                        tokens.AccessToken = refreshedAt;
                        tokens.ExpiresAt = refreshedExp;
                        vault.SaveTokens(account.Id, tokens);

                        using var retryReq = CreateRequest(url, tokens.AccessToken);
                        using var retryResp = await client.SendAsync(retryReq, ct).ConfigureAwait(false);
                        if (retryResp.IsSuccessStatusCode)
                        {
                            return await retryResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        }
                    }
                }

                throw new UnauthorizedAccessException("Gemini session expired");
            }

            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }

        async Task<string> SendAuthorizedPostWithFallbackAsync(string primaryUrl, string fallbackUrl)
        {
            try
            {
                return await SendAuthorizedPostSingleUrlAsync(primaryUrl).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                if (ct.IsCancellationRequested) throw;
                // If primary daily endpoint fails or is unreachable, attempt public endpoint fallback
                return await SendAuthorizedPostSingleUrlAsync(fallbackUrl).ConfigureAwait(false);
            }
        }

        // Step 1: Load code assist for plan info
        try
        {
            var loadJson = await SendAuthorizedPostWithFallbackAsync(PrimaryLoadCodeAssistUrl, FallbackLoadCodeAssistUrl).ConfigureAwait(false);
            using var loadDoc = JsonDocument.Parse(loadJson);
            if (loadDoc.RootElement.TryGetProperty("paidTier", out var pt) && pt.TryGetProperty("name", out var ptName))
            {
                planName = ptName.GetString();
            }
            else if (loadDoc.RootElement.TryGetProperty("currentTier", out var ctObj) && ctObj.TryGetProperty("id", out var tid))
            {
                planName = tid.GetString();
            }
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch
        {
            // Non-fatal, continue to retrieve quota summary
        }

        // Step 2: Retrieve quota summary
        var quotaJson = await SendAuthorizedPostWithFallbackAsync(PrimaryRetrieveQuotaSummaryUrl, FallbackRetrieveQuotaSummaryUrl).ConfigureAwait(false);
        var snapshot = ParseUsage(quotaJson, planName, account);

        // daily-cloudcode-pa may omit the Gemini group from retrieveUserQuotaSummary and only return 3P (Claude/GPT) buckets.
        // Try the prod summary endpoint first because it includes explicit 5h/weekly window metadata; only fall back to
        // per-model retrieveUserQuota (which lacks window metadata) if neither summary endpoint returns a Gemini window.
        if (!HasGeminiWindow(snapshot.Windows))
        {
            await TryPrependGeminiWindowsFromSummaryAsync(
                () => SendAuthorizedPostSingleUrlAsync(FallbackRetrieveQuotaSummaryUrl),
                snapshot,
                planName,
                account).ConfigureAwait(false);
        }

        if (!HasGeminiWindow(snapshot.Windows))
        {
            try
            {
                var perModelJson = await SendAuthorizedPostWithFallbackAsync(PrimaryRetrieveQuotaUrl, FallbackRetrieveQuotaUrl).ConfigureAwait(false);
                if (ParseGeminiQuotaFromBuckets(perModelJson) is { } quotaWindow)
                {
                    snapshot.Windows.Insert(0, quotaWindow);
                }
            }
            catch (UnauthorizedAccessException)
            {
                throw;
            }
            catch
            {
                // Non-fatal: keep whatever windows were already parsed
            }
        }

        return snapshot;
    }

    private static async Task TryPrependGeminiWindowsFromSummaryAsync(
        Func<Task<string>> fetchSummaryAsync,
        UsageSnapshot snapshot,
        string? planName,
        AccountConfig account)
    {
        try
        {
            var fallbackJson = await fetchSummaryAsync().ConfigureAwait(false);
            var fallbackSnapshot = ParseUsage(fallbackJson, planName, account);
            var geminiWindows = fallbackSnapshot.Windows.Where(IsGeminiWindow).ToList();
            if (geminiWindows.Count > 0)
            {
                snapshot.Windows.InsertRange(0, geminiWindows);
            }
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch
        {
            // Non-fatal: fall through to per-model fallback
        }
    }

    private static bool IsGeminiWindow(UsageWindow window) =>
        !window.Label.StartsWith("Claude/GPT", StringComparison.OrdinalIgnoreCase) &&
        !window.Label.StartsWith("Claude", StringComparison.OrdinalIgnoreCase) &&
        !window.Label.StartsWith("GPT", StringComparison.OrdinalIgnoreCase);

    private static bool HasGeminiWindow(IEnumerable<UsageWindow> windows) =>
        windows.Any(IsGeminiWindow);

    /// <summary>
    /// Extracts the most constrained Gemini quota from a <c>v1internal:retrieveUserQuota</c>
    /// per-model response when <c>retrieveUserQuotaSummary</c> omits the Gemini group.
    /// </summary>
    /// <remarks>
    /// <c>retrieveUserQuota</c> does not include window type metadata (<c>5h</c> vs <c>weekly</c>),
    /// so a weekly quota resetting within 5 hours is indistinguishable from a 5-hour session.
    /// Only label as <c>Weekly</c> when <c>resetTime</c> is clearly beyond 5 hours; otherwise
    /// report as a generic <c>Gemini</c> model quota rather than claiming a 5-hour session window.
    /// </remarks>
    public static UsageWindow? ParseGeminiQuotaFromBuckets(string json, DateTimeOffset? now = null)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        float? minRemaining = null;
        DateTimeOffset? resetTime = null;

        foreach (var bucket in buckets.EnumerateArray())
        {
            string modelId = bucket.TryGetProperty("modelId", out var mid) ? mid.GetString() ?? "" : "";
            if (!modelId.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!bucket.TryGetProperty("remainingFraction", out var rf) || rf.ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            float remaining = rf.GetSingle();
            DateTimeOffset? bucketReset = null;
            if (bucket.TryGetProperty("resetTime", out var rt) && DateTimeOffset.TryParse(rt.GetString(), out var parsedRt))
            {
                bucketReset = parsedRt;
            }

            if (!minRemaining.HasValue || remaining < minRemaining.Value)
            {
                minRemaining = remaining;
                resetTime = bucketReset;
            }
            else if (!resetTime.HasValue && bucketReset.HasValue)
            {
                resetTime = bucketReset;
            }
        }

        if (!minRemaining.HasValue)
        {
            return null;
        }

        var effectiveNow = now ?? DateTimeOffset.UtcNow;
        var timeUntilReset = resetTime.HasValue ? resetTime.Value - effectiveNow : (TimeSpan?)null;
        bool isWeeklyWindow = timeUntilReset.HasValue
            && timeUntilReset.Value > TimeSpan.FromHours(5) + TimeSpan.FromMinutes(5)
            && timeUntilReset.Value <= TimeSpan.FromDays(7) + TimeSpan.FromHours(1);

        return new UsageWindow
        {
            Label = isWeeklyWindow ? "Weekly" : "Gemini",
            UsedPercent = Math.Clamp((1f - minRemaining.Value) * 100f, 0f, 100f),
            ResetAt = resetTime,
            WindowSeconds = isWeeklyWindow ? 7 * 24 * 3600 : null,
            ResetDescription = isWeeklyWindow ? "Weekly quota" : "Model quota"
        };
    }

    public Task<string?> GetSystemActiveAccountIdAsync(IReadOnlyList<AccountConfig> accounts, WindowsCredentialVault vault)
    {
        var (at, rt, _, _) = HostCliScanner.ScanGeminiAntigravityCredentials();
        if (string.IsNullOrEmpty(at) && string.IsNullOrEmpty(rt)) return Task.FromResult<string?>(null);

        var match = accounts.FirstOrDefault(a => a.Provider == ProviderId.Gemini &&
            (vault.GetTokens(a.Id)?.AccessToken == at || (rt != null && vault.GetTokens(a.Id)?.RefreshToken == rt)));
        return Task.FromResult(match?.Id);
    }

    public static UsageSnapshot ParseUsage(string json, string? tier, AccountConfig? account = null)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var windows = new List<UsageWindow>();

        if (root.TryGetProperty("groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in groups.EnumerateArray())
            {
                string groupName = group.TryGetProperty("displayName", out var gn) ? gn.GetString() ?? "" : "";
                bool isGeminiGroup = groupName.Contains("Gemini", StringComparison.OrdinalIgnoreCase);
                bool isClaudeGptGroup = groupName.Contains("Claude", StringComparison.OrdinalIgnoreCase) || groupName.Contains("GPT", StringComparison.OrdinalIgnoreCase);

                if (group.TryGetProperty("buckets", out var buckets) && buckets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var bucket in buckets.EnumerateArray())
                    {
                        string bucketId = bucket.TryGetProperty("bucketId", out var bi) ? bi.GetString() ?? "" : "";
                        string bucketWindow = bucket.TryGetProperty("window", out var bw) ? bw.GetString() ?? "" : "";
                        string bucketDisplayName = bucket.TryGetProperty("displayName", out var bdn) ? bdn.GetString() ?? "" : "";
                        string? description = bucket.TryGetProperty("description", out var bd) ? bd.GetString() : null;
                        float remainingFraction = bucket.TryGetProperty("remainingFraction", out var rf) ? rf.GetSingle() : 1f;
                        float usedPercent = (1f - remainingFraction) * 100f;

                        DateTimeOffset? resetTime = null;
                        if (bucket.TryGetProperty("resetTime", out var rt) && DateTimeOffset.TryParse(rt.GetString(), out var parsedRt))
                        {
                            resetTime = parsedRt;
                        }

                        string windowSuffix = bucketWindow.Equals("5h", StringComparison.OrdinalIgnoreCase) || bucketDisplayName.Contains("Five Hour", StringComparison.OrdinalIgnoreCase) || bucketId.Contains("5h", StringComparison.OrdinalIgnoreCase)
                            ? "5h"
                            : bucketWindow.Equals("weekly", StringComparison.OrdinalIgnoreCase) || bucketDisplayName.Contains("Weekly", StringComparison.OrdinalIgnoreCase) || bucketId.Contains("weekly", StringComparison.OrdinalIgnoreCase)
                                ? "Weekly"
                                : bucketWindow;

                        bool is3p = isClaudeGptGroup || bucketId.Contains("3p", StringComparison.OrdinalIgnoreCase) || bucketId.Contains("claude", StringComparison.OrdinalIgnoreCase) || bucketId.Contains("gpt", StringComparison.OrdinalIgnoreCase);
                        bool isGemini = (isGeminiGroup || bucketId.Contains("gemini", StringComparison.OrdinalIgnoreCase)) && !is3p;

                        string label;
                        string resetDesc;
                        long? windowSeconds = null;

                        if (isGemini)
                        {
                            if (windowSuffix == "5h")
                            {
                                label = "Session";
                                resetDesc = "5-hour session window";
                                windowSeconds = 5 * 3600;
                            }
                            else if (windowSuffix == "Weekly")
                            {
                                label = "Weekly";
                                resetDesc = "Weekly quota";
                                windowSeconds = 7 * 24 * 3600;
                            }
                            else
                            {
                                label = string.IsNullOrEmpty(windowSuffix) ? "Gemini" : $"Gemini ({windowSuffix})";
                                resetDesc = string.IsNullOrEmpty(description) ? $"Gemini {windowSuffix} Quota" : description;
                            }
                        }
                        else if (is3p)
                        {
                            if (windowSuffix == "5h")
                            {
                                label = "Claude/GPT (Session)";
                                resetDesc = "5-hour session window";
                                windowSeconds = 5 * 3600;
                            }
                            else if (windowSuffix == "Weekly")
                            {
                                label = "Claude/GPT (Weekly)";
                                resetDesc = "Weekly quota";
                                windowSeconds = 7 * 24 * 3600;
                            }
                            else
                            {
                                label = string.IsNullOrEmpty(windowSuffix) ? "Claude/GPT" : $"Claude/GPT ({windowSuffix})";
                                resetDesc = string.IsNullOrEmpty(description) ? $"Claude & GPT {windowSuffix} Quota" : description;
                            }
                        }
                        else
                        {
                            label = string.IsNullOrEmpty(groupName) ? bucketDisplayName : $"{groupName} ({windowSuffix})";
                            resetDesc = description ?? $"{label} Quota";
                        }

                        windows.Add(new UsageWindow
                        {
                            Label = label,
                            UsedPercent = Math.Clamp(usedPercent, 0f, 100f),
                            ResetAt = resetTime,
                            WindowSeconds = windowSeconds,
                            ResetDescription = resetDesc
                        });
                    }
                }
            }

            // Ensure Session limit is placed before Weekly limit, and Gemini group before 3P models
            windows.Sort((a, b) =>
            {
                bool aIs3p = a.Label.StartsWith("Claude/GPT", StringComparison.OrdinalIgnoreCase);
                bool bIs3p = b.Label.StartsWith("Claude/GPT", StringComparison.OrdinalIgnoreCase);
                if (aIs3p != bIs3p) return aIs3p ? 1 : -1;

                bool aIsSession = a.Label.Equals("Session", StringComparison.OrdinalIgnoreCase) || a.Label.Contains("Session", StringComparison.OrdinalIgnoreCase) || a.Label.Contains("5h", StringComparison.OrdinalIgnoreCase);
                bool bIsSession = b.Label.Equals("Session", StringComparison.OrdinalIgnoreCase) || b.Label.Contains("Session", StringComparison.OrdinalIgnoreCase) || b.Label.Contains("5h", StringComparison.OrdinalIgnoreCase);
                if (aIsSession != bIsSession) return aIsSession ? -1 : 1;

                return string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase);
            });
        }
        else if (root.TryGetProperty("buckets", out var legacyBuckets) && legacyBuckets.ValueKind == JsonValueKind.Array)
        {
            foreach (var bucket in legacyBuckets.EnumerateArray())
            {
                string modelId = bucket.TryGetProperty("modelId", out var mid) ? mid.GetString() ?? "" : "";
                float remainingFraction = bucket.TryGetProperty("remainingFraction", out var rf) ? rf.GetSingle() : 1f;
                float usedPercent = (1f - remainingFraction) * 100f;

                DateTimeOffset? resetTime = null;
                if (bucket.TryGetProperty("resetTime", out var rt) && DateTimeOffset.TryParse(rt.GetString(), out var parsedRt))
                {
                    resetTime = parsedRt;
                }

                string label = modelId.Contains("flash-lite", StringComparison.OrdinalIgnoreCase) ? "Lite" :
                               modelId.Contains("flash", StringComparison.OrdinalIgnoreCase) ? "Flash" :
                               modelId.Contains("pro", StringComparison.OrdinalIgnoreCase) ? "Pro" : modelId;

                windows.Add(new UsageWindow
                {
                    Label = label,
                    UsedPercent = Math.Clamp(usedPercent, 0f, 100f),
                    ResetAt = resetTime,
                    ResetDescription = $"{label} Quota"
                });
            }
        }

        string plan = tier switch
        {
            "free-tier" => "Free",
            "standard-tier" => "Standard",
            "enterprise-tier" => "Enterprise",
            "g1-pro-tier" => "Google AI Pro",
            "g1-ultra-tier" => "Google AI Ultra",
            null or "" => "Google AI",
            _ => tier
        };

        return new UsageSnapshot
        {
            Provider = ProviderId.Gemini,
            Source = "OAuth",
            UpdatedAt = DateTimeOffset.UtcNow,
            HeadlineIndex = 0,
            Windows = windows.Count > 0 ? windows : new List<UsageWindow> { new UsageWindow { Label = "Gemini", UsedPercent = 0f } },
            Identity = new ProviderIdentity
            {
                Email = account?.Email,
                Plan = plan
            }
        };
    }
}

