using PowerQuota.CommandPalette.Pages;
using PowerQuota.CommandPalette.Providers;
using PowerQuota.Core.Engine;
using PowerQuota.Core.Models;
using PowerQuota.Core.Storage;
using Xunit;

namespace PowerQuota.Core.Tests;

public class UsageWindowBarTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ConfigStorage _storage;
    private readonly WindowsCredentialVault _vault;

    public UsageWindowBarTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"PowerQuotaBarTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _storage = new ConfigStorage(Path.Combine(_tempDir, "config.json"));
        _vault = new WindowsCredentialVault(Path.Combine(_tempDir, "vault.dat"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch { }
    }

    [Theory]
    [InlineData(5 * 3600L, "Session", 5)]
    [InlineData(5 * 3600L + 30, "Session", 5)]
    [InlineData(7 * 24 * 3600L, "Weekly", 7)]
    [InlineData(7 * 24 * 3600L - 30, "Weekly", 7)]
    [InlineData(24 * 3600L, "Daily", 8)]
    [InlineData(30 * 24 * 3600L, "Monthly", 8)]
    [InlineData(300L, "Rate Limit (5m)", 8)]
    [InlineData(null, "Weekly", 7)]
    [InlineData(null, "Sonnet (7d)", 7)]
    [InlineData(null, "Minimax (5h)", 5)]
    [InlineData(null, "Session", 5)]
    [InlineData(null, "Usage", 8)]
    [InlineData(null, "", 8)]
    public void GetPreferredBarCount_ReturnsExpectedCount(long? windowSeconds, string label, int expectedBars)
    {
        var window = new UsageWindow
        {
            Label = label,
            WindowSeconds = windowSeconds
        };

        Assert.Equal(expectedBars, window.GetPreferredBarCount());
    }

    [Fact]
    public void GetPreferredBarCount_InfersFiveBarsFromResetAt_WhenDurationAndLabelAreGeneric()
    {
        var now = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

        var geminiFiveHour = new UsageWindow
        {
            Label = "Gemini",
            ResetDescription = "Model quota",
            WindowSeconds = null,
            ResetAt = now.AddHours(4).AddMinutes(37)
        };
        Assert.Equal(5, geminiFiveHour.GetPreferredBarCount(now));
        Assert.Equal("▱▱▱▱▱", geminiFiveHour.FormatProgressBar(0f, now));

        var genericMultiDay = new UsageWindow
        {
            Label = "Gemini",
            WindowSeconds = null,
            ResetAt = now.AddDays(3)
        };
        Assert.Equal(8, genericMultiDay.GetPreferredBarCount(now));

        // Explicit weekly WindowSeconds still yields 7 bars even when <5h remains before reset
        var weeklyEndingSoon = new UsageWindow
        {
            Label = "Weekly",
            WindowSeconds = 7 * 24 * 3600,
            ResetAt = now.AddHours(2)
        };
        Assert.Equal(7, weeklyEndingSoon.GetPreferredBarCount(now));
    }

    [Theory]
    [InlineData(5 * 3600L, "Session", 0f, "▱▱▱▱▱")]
    [InlineData(5 * 3600L, "Session", 40f, "▰▰▱▱▱")]
    [InlineData(5 * 3600L, "Session", 100f, "▰▰▰▰▰")]
    [InlineData(7 * 24 * 3600L, "Weekly", 0f, "▱▱▱▱▱▱▱")]
    [InlineData(7 * 24 * 3600L, "Weekly", 28.5f, "▰▰▱▱▱▱▱")]
    [InlineData(7 * 24 * 3600L, "Weekly", 100f, "▰▰▰▰▰▰▰")]
    [InlineData(30 * 24 * 3600L, "Monthly", 50f, "▰▰▰▰▱▱▱▱")]
    [InlineData(5 * 3600L, "Session", -10f, "▱▱▱▱▱")]
    [InlineData(5 * 3600L, "Session", 150f, "▰▰▰▰▰")]
    [InlineData(7 * 24 * 3600L, "Weekly", float.NaN, "▱▱▱▱▱▱▱")]
    public void FormatProgressBar_FormatsExpectedBars(long? windowSeconds, string label, float percent, string expected)
    {
        var window = new UsageWindow
        {
            Label = label,
            WindowSeconds = windowSeconds
        };

        Assert.Equal(expected, window.FormatProgressBar(percent));
    }

    [Fact]
    public void DockBandsAndDetailsPage_UseDurationBasedBarCounts()
    {
        const string accountId = "acc-bar-test";
        _storage.Mutate(cfg =>
        {
            cfg.DockDisplayMode = DockDisplayMode.Bars;
            cfg.DisplayRemainingNotUsed = false;
            cfg.Accounts.Clear();
            cfg.Accounts.Add(new AccountConfig
            {
                Id = accountId,
                Provider = ProviderId.Claude,
                Label = "Claude Test"
            });
        });

        using var service = new QuotaRefreshService(_storage, _vault, autoStartTimer: false);
        service.State.ProviderAccounts.Add(new ProviderAccountRuntimeState
        {
            Provider = ProviderId.Claude,
            AccountId = accountId,
            Label = "Claude Test",
            Snapshot = new UsageSnapshot
            {
                Provider = ProviderId.Claude,
                Windows = new List<UsageWindow>
                {
                    new() { Label = "Session", UsedPercent = 40f, WindowSeconds = 5 * 3600 },
                    new() { Label = "Weekly", UsedPercent = 28.5f, WindowSeconds = 7 * 24 * 3600 },
                    new() { Label = "Monthly", UsedPercent = 50f, WindowSeconds = 30 * 24 * 3600 }
                }
            }
        });

        using var provider = new PowerQuotaCommandProvider(_storage, _vault, service);
        var dockBands = provider.GetDockBands();
        Assert.Equal(3, dockBands.Length);
        Assert.Equal("▰▰▱▱▱", dockBands[0].Title);
        Assert.Equal("▰▰▱▱▱▱▱", dockBands[1].Title);
        Assert.Equal("▰▰▰▰▱▱▱▱", dockBands[2].Title);

        var detailsPage = new ProviderDetailsPage(ProviderId.Claude, service, _storage, _vault);
        var detailItems = detailsPage.GetItems();
        Assert.Equal("▰▰▱▱▱", detailItems[0].Title);
        Assert.Equal("▰▰▱▱▱▱▱", detailItems[1].Title);
        Assert.Equal("▰▰▰▰▱▱▱▱", detailItems[2].Title);
    }
}
