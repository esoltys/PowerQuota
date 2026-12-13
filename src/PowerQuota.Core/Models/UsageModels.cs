using System.Globalization;
using System.Text.Json.Serialization;

namespace PowerQuota.Core.Models;

public class UsageWindow
{
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("used_percent")]
    public float UsedPercent { get; set; }

    [JsonPropertyName("reset_at")]
    public DateTimeOffset? ResetAt { get; set; }

    [JsonPropertyName("window_seconds")]
    public long? WindowSeconds { get; set; }

    [JsonPropertyName("reset_description")]
    public string? ResetDescription { get; set; }

    private const long FiveHoursSeconds = 5 * 3600;
    private const long SevenDaysSeconds = 7 * 24 * 3600;
    private const long WindowDurationToleranceSeconds = 60;
    private const int DefaultBarCount = 8;

    /// <summary>
    /// Returns the number of progress bar segments suited to this window's duration:
    /// 5 for 5-hour blocks (1 per hour), 7 for weekly windows (1 per day), and 8 otherwise.
    /// </summary>
    public int GetPreferredBarCount(DateTimeOffset? now = null)
    {
        if (WindowSeconds is { } seconds)
        {
            if (Math.Abs(seconds - FiveHoursSeconds) <= WindowDurationToleranceSeconds)
            {
                return 5;
            }
            if (Math.Abs(seconds - SevenDaysSeconds) <= WindowDurationToleranceSeconds)
            {
                return 7;
            }
            return DefaultBarCount;
        }

        if (Label.Contains("Weekly", StringComparison.OrdinalIgnoreCase)
            || Label.Contains("7d", StringComparison.OrdinalIgnoreCase))
        {
            return 7;
        }

        if (Label.Contains("5h", StringComparison.OrdinalIgnoreCase)
            || Label.Contains("Session", StringComparison.OrdinalIgnoreCase))
        {
            return 5;
        }

        if (ResetAt is { } resetAt)
        {
            var remaining = resetAt - (now ?? DateTimeOffset.UtcNow);
            if (remaining.TotalSeconds > 0 && remaining.TotalSeconds <= FiveHoursSeconds + WindowDurationToleranceSeconds)
            {
                return 5;
            }
        }

        return DefaultBarCount;
    }

    /// <summary>
    /// Formats a visual progress bar (using '▰' and '▱') for the given percentage (0–100),
    /// sized to <see cref="GetPreferredBarCount"/>.
    /// </summary>
    public string FormatProgressBar(float percent, DateTimeOffset? now = null)
    {
        int totalBlocks = GetPreferredBarCount(now);
        float clamped = float.IsNaN(percent) ? 0f : Math.Clamp(percent, 0f, 100f);
        int filled = (int)Math.Round((clamped / 100f) * totalBlocks);
        filled = Math.Clamp(filled, 0, totalBlocks);
        return new string('▰', filled) + new string('▱', totalBlocks - filled);
    }

    public string FormatResetText(bool showRelative = true)
    {
        if (!ResetAt.HasValue) return string.Empty;
        return FormatResetTime(ResetAt.Value, showRelative);
    }

    public static string FormatResetTime(DateTimeOffset resetAtUtc, bool showRelative = true)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var span = resetAtUtc - nowUtc;
        if (span.TotalSeconds <= 0) return "Resetting soon";

        var localReset = resetAtUtc.ToLocalTime();
        var localNow = nowUtc.ToLocalTime();

        // 1. Multi-day / 24+ hours away: Always show day and time (e.g. "Friday at 2:00 PM")
        if (span.TotalHours >= 24)
        {
            if (localReset.Date == localNow.Date.AddDays(1))
            {
                return $"Resets tomorrow at {localReset.ToString("t", CultureInfo.CurrentCulture)}";
            }

            if (span.TotalDays < 7)
            {
                return $"Resets {localReset.ToString("dddd", CultureInfo.CurrentCulture)} at {localReset.ToString("t", CultureInfo.CurrentCulture)}";
            }

            return $"Resets {localReset.ToString("MMM d", CultureInfo.CurrentCulture)} at {localReset.ToString("t", CultureInfo.CurrentCulture)}";
        }

        // 2. Short window (< 24 hours): If absolute time is preferred
        if (!showRelative)
        {
            if (localReset.Date == localNow.Date)
            {
                return $"Resets today at {localReset.ToString("t", CultureInfo.CurrentCulture)}";
            }
            return $"Resets tomorrow at {localReset.ToString("t", CultureInfo.CurrentCulture)}";
        }

        // 3. Short window (< 24 hours): Relative countdown (e.g. "Resets in 2h 32m")
        int hours = (int)span.TotalHours;
        int minutes = span.Minutes;
        if (hours > 0)
        {
            return $"Resets in {hours}h {minutes}m";
        }
        return $"Resets in {minutes}m";
    }
}

public class ProviderCost
{
    [JsonPropertyName("used")]
    public double Used { get; set; }

    [JsonPropertyName("limit")]
    public double? Limit { get; set; }

    [JsonPropertyName("units")]
    public string Units { get; set; } = string.Empty;
}

public class ExtraUsageState
{
    [JsonPropertyName("is_active")]
    public bool IsActive { get; set; }

    [JsonPropertyName("used_percent")]
    public float UsedPercent { get; set; }

    [JsonPropertyName("cost")]
    public ProviderCost? Cost { get; set; }
}

public class ProviderIdentity
{
    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("account_id")]
    public string? AccountId { get; set; }

    [JsonPropertyName("plan")]
    public string? Plan { get; set; }

    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }
}

public class UsageSnapshot
{
    [JsonPropertyName("provider")]
    public ProviderId Provider { get; set; }

    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("headline_index")]
    public int HeadlineIndex { get; set; }

    [JsonPropertyName("windows")]
    public List<UsageWindow> Windows { get; set; } = new();

    [JsonPropertyName("provider_cost")]
    public ProviderCost? ProviderCost { get; set; }

    [JsonPropertyName("extra_usage")]
    public ExtraUsageState? ExtraUsage { get; set; }

    [JsonPropertyName("identity")]
    public ProviderIdentity Identity { get; set; } = new();

    [JsonIgnore]
    public UsageWindow? HeadlineWindow => Windows.Count > HeadlineIndex && HeadlineIndex >= 0 ? Windows[HeadlineIndex] : Windows.FirstOrDefault();
}

public enum ProviderHealth
{
    Ok,
    Error
}

public enum AuthState
{
    Ready,
    ActionRequired,
    Error
}

public enum AccountSelectionStatus
{
    Ready,
    LoginRequired,
    SelectionRequired,
    Unavailable
}

public class ProviderAccountRuntimeState
{
    public ProviderId Provider { get; set; }
    public string AccountId { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string? SourceLabel { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public UsageSnapshot? Snapshot { get; set; }
    public ProviderHealth Health { get; set; } = ProviderHealth.Ok;
    public AuthState AuthState { get; set; } = AuthState.Ready;
    public string? Error { get; set; }
    public DateTimeOffset? RetryAfter { get; set; }
    public uint ConsecutiveFailures { get; set; }

    public bool IsBackingOff => RetryAfter.HasValue && RetryAfter.Value > DateTimeOffset.UtcNow;

    public string GetStatusLine(bool displayRemaining = false)
    {
        if (Snapshot?.HeadlineWindow is { } window)
        {
            float percent = displayRemaining ? Math.Clamp(100f - window.UsedPercent, 0f, 100f) : window.UsedPercent;
            string prefix = displayRemaining ? $"{window.Label} left" : window.Label;
            string line = $"{prefix} {percent:0}%";
            bool isStale = Health == ProviderHealth.Error || !LastSuccessAt.HasValue || (DateTimeOffset.UtcNow - LastSuccessAt.Value > TimeSpan.FromMinutes(15));
            return isStale ? $"{line} (stale)" : line;
        }

        if (IsBackingOff)
        {
            var remainingSec = Math.Max(0, (int)Math.Ceiling((RetryAfter!.Value - DateTimeOffset.UtcNow).TotalSeconds));
            return $"{Error ?? "Rate limited"}, retrying in {remainingSec}s";
        }

        return Error ?? "No usage data yet";
    }
}

public class ProviderRuntimeState
{
    public ProviderId Provider { get; set; }
    public bool Enabled { get; set; } = true;
    public List<string> SelectedAccountIds { get; set; } = new();
    public string? ActiveAccountId { get; set; }
    public string? SystemActiveAccountId { get; set; }
    public AccountSelectionStatus AccountStatus { get; set; } = AccountSelectionStatus.Ready;
    public bool IsRefreshing { get; set; }
    public DateTimeOffset? RefreshStartedAt { get; set; }
    public string? Error { get; set; }

    public static ProviderRuntimeState Create(ProviderId provider) => new()
    {
        Provider = provider,
        Enabled = true,
        AccountStatus = AccountSelectionStatus.Ready
    };
}

public class AppState
{
    public List<ProviderRuntimeState> Providers { get; set; } = new();
    public List<ProviderAccountRuntimeState> ProviderAccounts { get; set; } = new();
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

