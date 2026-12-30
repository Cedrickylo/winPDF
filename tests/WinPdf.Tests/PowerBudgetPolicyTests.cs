using PdfSharp.Pdf;
using WinPdf.Core.Models;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;
using Xunit;

namespace WinPdf.Tests;

public sealed class PowerBudgetPolicyTests
{
    [Theory]
    [InlineData(WindowBackdropPreference.Mica)]
    [InlineData(WindowBackdropPreference.MicaAlt)]
    [InlineData(WindowBackdropPreference.Acrylic)]
    public void EnergySaver_DisablesAllTransparencyEffects(WindowBackdropPreference backdrop)
    {
        Assert.True(PowerBudgetPolicy.ShouldEnableTransparency(
            isHighContrast: false,
            systemTransparencyEnabled: true,
            isEnergySaverActive: false,
            backdrop: backdrop));

        Assert.False(PowerBudgetPolicy.ShouldEnableTransparency(
            isHighContrast: false,
            systemTransparencyEnabled: true,
            isEnergySaverActive: true,
            backdrop: backdrop));
    }

    [Fact]
    public void Transparency_StaysOff_WhenHighContrastOrBackdropNoneOrSystemOff()
    {
        Assert.False(PowerBudgetPolicy.ShouldEnableTransparency(true, true, false, WindowBackdropPreference.Mica));
        Assert.False(PowerBudgetPolicy.ShouldEnableTransparency(false, false, false, WindowBackdropPreference.Mica));
        Assert.False(PowerBudgetPolicy.ShouldEnableTransparency(false, true, false, WindowBackdropPreference.None));
    }

    [Fact]
    public void EnergySaver_PausesSystemAnimations_ButRespectsExplicitOverrides()
    {
        Assert.False(PowerBudgetPolicy.ShouldEnableAnimations(AnimationPreference.System, true, isEnergySaverActive: true));
        Assert.True(PowerBudgetPolicy.ShouldEnableAnimations(AnimationPreference.System, true, isEnergySaverActive: false));
        Assert.True(PowerBudgetPolicy.ShouldEnableAnimations(AnimationPreference.AlwaysOn, true, isEnergySaverActive: true));
        Assert.False(PowerBudgetPolicy.ShouldEnableAnimations(AnimationPreference.Off, true, isEnergySaverActive: false));
    }

    [Theory]
    [InlineData(PowerState.Normal, PowerTier.High)]
    [InlineData(PowerState.Normal, PowerTier.Standard)]
    [InlineData(PowerState.Efficiency, PowerTier.Standard)]
    [InlineData(PowerState.Efficiency, PowerTier.Low)]
    public void EnergySaver_AppliesTightestActiveResourceBudget(PowerState state, PowerTier tier)
    {
        var normal = PowerBudgetPolicy.Compute(PowerState.Normal, PowerTier.Standard, isEnergySaverActive: false, configuredTabSleepSeconds: 60);
        var saver = PowerBudgetPolicy.Compute(state, tier, isEnergySaverActive: true, configuredTabSleepSeconds: 60);

        Assert.Equal(0, saver.PrefetchMargin);
        Assert.Equal(PowerBudgetPolicy.EnergySaverCacheBudgetBytes, saver.CacheBudgetBytes);
        Assert.True(saver.CacheBudgetBytes < normal.CacheBudgetBytes);
        Assert.Equal(1600, saver.MaxRenderWidthPx);
        Assert.Equal(3.0, saver.MaxRenderMegapixels);
        Assert.Equal(1, saver.MaxRenderConcurrency);
        Assert.Equal(PowerBudgetPolicy.EnergySaverMaxTiles, saver.MaxTileCount);
        Assert.Equal(10, saver.EffectiveTabSleepSeconds);
        Assert.Equal(30, saver.MonitorIntervalSeconds);
        Assert.Equal(4, saver.IdleTrimDelaySeconds);
    }

    [Fact]
    public void EfficiencyMode_OnLowTier_DoesNotExceedLowTierRenderCaps()
    {
        var lowNormal = PowerBudgetPolicy.Compute(PowerState.Normal, PowerTier.Low, isEnergySaverActive: false, configuredTabSleepSeconds: 60);
        var lowEfficiency = PowerBudgetPolicy.Compute(PowerState.Efficiency, PowerTier.Low, isEnergySaverActive: false, configuredTabSleepSeconds: 60);

        Assert.True(lowEfficiency.MaxRenderWidthPx <= lowNormal.MaxRenderWidthPx);
        Assert.True(lowEfficiency.MaxRenderMegapixels <= lowNormal.MaxRenderMegapixels);
        Assert.Equal(30, lowEfficiency.MonitorIntervalSeconds);
    }

    [Fact]
    public void SuspendedMode_ZeroesCachesAndTiles_AndBacksOffMonitorTimer()
    {
        var suspended = PowerBudgetPolicy.Compute(PowerState.Suspended, PowerTier.High, isEnergySaverActive: false, configuredTabSleepSeconds: 60);

        Assert.Equal(0, suspended.PrefetchMargin);
        Assert.Equal(0, suspended.CacheBudgetBytes);
        Assert.Equal(0, suspended.MaxRenderConcurrency);
        Assert.Equal(0, suspended.MaxTileCount);
        Assert.Equal(60, suspended.MonitorIntervalSeconds);
    }

    [Fact]
    public async Task ViewportPageCache_EvictsImmediately_WhenShrunkToEnergySaverBudget()
    {
        var tempPdf = Path.Combine(Path.GetTempPath(), $"winpdf_power_test_{Guid.NewGuid():N}.pdf");
        try
        {
            using (var doc = new PdfDocument())
            {
                for (var i = 0; i < 4; i++)
                    doc.AddPage();
                doc.Save(tempPdf);
            }
            using var session = await PdfiumDocumentSession.OpenAsync(tempPdf);
            using var cache = new ViewportPageCache(session, prefetchMargin: 1, maxCacheBytes: PowerBudgetPolicy.StandardCacheBudgetBytes);

            for (var i = 0; i < 4; i++)
            {
                await cache.GetOrRenderAsync(i, targetWidthPx: 1200, ReadingTheme.Light, rotationSteps: 0, CancellationToken.None);
            }

            Assert.Equal(4, cache.CachedPageCount);
            var beforeBytes = cache.CachedBytes;
            Assert.True(beforeBytes > 0);

            var evictedPages = new List<int>();
            cache.PageEvicted += evictedPages.Add;

            // Shrink budget to hold at most 1 page
            var onePageBytes = beforeBytes / 4;
            cache.MaxCacheBytes = onePageBytes;

            Assert.True(cache.CachedPageCount <= 1);
            Assert.True(cache.CachedBytes <= onePageBytes);
            Assert.NotEmpty(evictedPages);
        }
        finally
        {
            try { if (File.Exists(tempPdf)) File.Delete(tempPdf); } catch { }
        }
    }
}
