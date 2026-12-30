namespace WinPdf.Core.Services;

public enum PowerTier
{
    Low = 0,
    Standard = 1,
    High = 2
}

public enum PowerState
{
    Normal = 0,
    Efficiency = 1,
    Suspended = 2
}

public readonly record struct PowerBudget(
    int PrefetchMargin,
    long CacheBudgetBytes,
    int MaxRenderWidthPx,
    double MaxRenderMegapixels,
    int MaxRenderConcurrency,
    int MaxTileCount,
    int EffectiveTabSleepSeconds,
    int MonitorIntervalSeconds,
    int IdleTrimDelaySeconds);

/// <summary>
/// Pure policy calculations for WinPDF's power-saving resource budgets and visual effects gating.
/// </summary>
public static class PowerBudgetPolicy
{
    public const long EnergySaverCacheBudgetBytes = 12L * 1024 * 1024;
    public const long EfficiencyCacheBudgetBytes = 24L * 1024 * 1024;
    public const long StandardCacheBudgetBytes = 64L * 1024 * 1024;
    public const long HighCacheBudgetBytes = 96L * 1024 * 1024;

    public const int EnergySaverMaxTiles = 8;
    public const int LowOrEfficiencyMaxTiles = 16;
    public const int StandardOrHighMaxTiles = 28;

    public static PowerBudget Compute(
        PowerState mode,
        PowerTier tier,
        bool isEnergySaverActive,
        int configuredTabSleepSeconds)
    {
        var clampedSleep = Math.Clamp(configuredTabSleepSeconds, 5, 3600);

        if (mode == PowerState.Suspended)
        {
            return new PowerBudget(
                PrefetchMargin: 0,
                CacheBudgetBytes: 0,
                MaxRenderWidthPx: 1600,
                MaxRenderMegapixels: 3.0,
                MaxRenderConcurrency: 0,
                MaxTileCount: 0,
                EffectiveTabSleepSeconds: Math.Min(clampedSleep, 10),
                MonitorIntervalSeconds: 60,
                IdleTrimDelaySeconds: 4);
        }

        if (isEnergySaverActive)
        {
            return new PowerBudget(
                PrefetchMargin: 0,
                CacheBudgetBytes: EnergySaverCacheBudgetBytes,
                MaxRenderWidthPx: 1600,
                MaxRenderMegapixels: 3.0,
                MaxRenderConcurrency: 1,
                MaxTileCount: EnergySaverMaxTiles,
                EffectiveTabSleepSeconds: Math.Min(clampedSleep, 10),
                MonitorIntervalSeconds: 30,
                IdleTrimDelaySeconds: 4);
        }

        if (mode == PowerState.Efficiency)
        {
            return new PowerBudget(
                PrefetchMargin: 0,
                CacheBudgetBytes: EfficiencyCacheBudgetBytes,
                MaxRenderWidthPx: tier == PowerTier.Low ? 1920 : 2048,
                MaxRenderMegapixels: tier == PowerTier.Low ? 4.0 : 5.0,
                MaxRenderConcurrency: 1,
                MaxTileCount: LowOrEfficiencyMaxTiles,
                EffectiveTabSleepSeconds: Math.Min(clampedSleep, 15),
                MonitorIntervalSeconds: 30,
                IdleTrimDelaySeconds: 6);
        }

        return new PowerBudget(
            PrefetchMargin: tier switch
            {
                PowerTier.Low => 0,
                PowerTier.High => 2,
                _ => 1
            },
            CacheBudgetBytes: tier switch
            {
                PowerTier.Low => EfficiencyCacheBudgetBytes,
                PowerTier.High => HighCacheBudgetBytes,
                _ => StandardCacheBudgetBytes
            },
            MaxRenderWidthPx: tier == PowerTier.Low ? 1920 : 2560,
            MaxRenderMegapixels: tier == PowerTier.Low ? 4.0 : 8.0,
            MaxRenderConcurrency: tier == PowerTier.Low ? 1 : 2,
            MaxTileCount: tier == PowerTier.Low ? LowOrEfficiencyMaxTiles : StandardOrHighMaxTiles,
            EffectiveTabSleepSeconds: tier == PowerTier.Low ? Math.Min(clampedSleep, 20) : clampedSleep,
            MonitorIntervalSeconds: 10,
            IdleTrimDelaySeconds: 12);
    }

    public static bool ShouldEnableTransparency(
        bool isHighContrast,
        bool systemTransparencyEnabled,
        bool isEnergySaverActive,
        WindowBackdropPreference backdrop)
    {
        return !isHighContrast &&
               systemTransparencyEnabled &&
               !isEnergySaverActive &&
               backdrop != WindowBackdropPreference.None;
    }

    public static bool ShouldEnableAnimations(
        AnimationPreference preference,
        bool systemAnimationsEnabled,
        bool isEnergySaverActive)
    {
        return preference switch
        {
            AnimationPreference.AlwaysOn => true,
            AnimationPreference.Off => false,
            _ => systemAnimationsEnabled && !isEnergySaverActive
        };
    }
}
