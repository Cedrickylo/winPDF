using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Windows.System.Power;
using WinPdf.Core.Rendering;
using WinPdf.Core.Services;

namespace WinPdf.App.Services;

public enum AppPowerMode
{
    Normal = 0,
    Efficiency = 1,
    Suspended = 2
}

public enum HardwareTier
{
    Low = 0,
    Standard = 1,
    High = 2
}

/// <summary>
/// Manages Windows EcoQoS (Efficiency Mode), process priority, working set trimming,
/// and automatic resource-pressure / idle / battery triggers with hysteresis.
/// </summary>
public static partial class PowerEfficiencyService
{
    private const int ProcessPowerThrottlingInfoClass = 4;
    private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;
    private const uint PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION = 0x4;

    private const uint NORMAL_PRIORITY_CLASS = 0x00000020;
    private const uint IDLE_PRIORITY_CLASS = 0x00000040;
    private const uint DEVICE_NOTIFY_CALLBACK = 2;

    // Windows 11 24H2+ three-state Energy Saver (0 = Off, 1 = Standard, 2 = HighSavings).
    private static readonly Guid GUID_ENERGY_SAVER_STATUS = new("550E8400-E29B-41D4-A716-446655440000");
    // Legacy Windows 10 / Windows 11 <=23H2 Battery Saver (0 = Off, 1 = On).
    private static readonly Guid GUID_POWER_SAVING_STATUS = new("E00958C0-C213-4ACE-AC77-FECCED2EEEA5");

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public uint Data;
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSettingRegisterNotification(
        ref Guid settingGuid,
        uint flags,
        ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient,
        out IntPtr registrationHandle);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation,
        int processInformationSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        out PROCESS_POWER_THROTTLING_STATE processInformation,
        int processInformationSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetPriorityClass(IntPtr hProcess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessWorkingSetSize(
        IntPtr hProcess,
        nint dwMinimumWorkingSetSize,
        nint dwMaximumWorkingSetSize);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    private static readonly Lock Gate = new();
    private static DispatcherQueue? _uiDispatcherQueue;
    private static DispatcherQueueTimer? _monitorTimer;
    private static bool _initialized;
    private static bool _energySaverMonitorStarted;
    private static DeviceNotifyCallbackRoutine? _modernEnergySaverCallback;
    private static DeviceNotifyCallbackRoutine? _legacyPowerSavingCallback;
    private static IntPtr _modernEnergySaverHandle;
    private static IntPtr _legacyPowerSavingHandle;
    private static volatile bool _modernEnergySaverOn;
    private static volatile bool _legacyPowerSavingOn;
    private static bool _isAnyWindowActive = true;
    private static bool _isAllMinimized;
    private static bool _isConversionActive;
    private static DateTimeOffset _lastActiveUtc = DateTimeOffset.UtcNow;
    private static DateTimeOffset _minimizedSinceUtc = DateTimeOffset.MaxValue;
    private static DateTimeOffset _lastCpuSampleUtc = DateTimeOffset.UtcNow;
    private static TimeSpan _lastCpuTotal = TimeSpan.Zero;
    private static int _highCpuStreak;
    private static int _lowPressureStreak;
    private static bool _appAppliedEco;
    private static string _currentReason = string.Empty;
    private static volatile bool _isEnergySaverActive;

    public static HardwareTier DetectedTier { get; } = DetectHardwareTier();
    public static bool IsLowEndHardware => DetectedTier == HardwareTier.Low;

    public static AppPowerMode CurrentMode { get; private set; } = AppPowerMode.Normal;
    public static bool IsEnergySaverActive
    {
        get
        {
            EnsureEnergySaverMonitoring();
            return _isEnergySaverActive;
        }
    }
    public static string CurrentReason => _currentReason;
    public static long LastWorkingSetBytes { get; private set; }
    public static double LastCpuPercent { get; private set; }

    public static event Action<AppPowerMode, string>? ModeChanged;
    public static event Action<bool>? EnergySaverChanged;
    public static event Action? MonitorTick;

    /// <summary>
    /// Registers Win32 power-setting notifications for both Windows 11 24H2+ <c>GUID_ENERGY_SAVER_STATUS</c>
    /// (Standard + HighSavings) and legacy <c>GUID_POWER_SAVING_STATUS</c>. Safe to call before
    /// <see cref="Initialize"/> so initial window creation immediately sees the live Energy Saver state.
    /// </summary>
    public static void EnsureEnergySaverMonitoring()
    {
        lock (Gate)
        {
            if (_energySaverMonitorStarted) return;
            _energySaverMonitorStarted = true;
        }

        try
        {
            using var initialModernReady = new ManualResetEventSlim(false);
            var modernReceived = false;

            _modernEnergySaverCallback = (_, _, settingPtr) =>
            {
                if (settingPtr != IntPtr.Zero)
                {
                    var setting = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(settingPtr);
                    if (setting.DataLength >= sizeof(uint))
                    {
                        _modernEnergySaverOn = setting.Data != 0;
                        if (!modernReceived)
                        {
                            modernReceived = true;
                            try { initialModernReady.Set(); } catch { }
                        }
                        RefreshEnergySaverStateFromCallbacks();
                    }
                }
                return 0;
            };

            var modernGuid = GUID_ENERGY_SAVER_STATUS;
            var modernParams = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
            {
                Callback = Marshal.GetFunctionPointerForDelegate(_modernEnergySaverCallback),
                Context = IntPtr.Zero
            };
            if (PowerSettingRegisterNotification(ref modernGuid, DEVICE_NOTIFY_CALLBACK, ref modernParams, out _modernEnergySaverHandle) == 0)
            {
                // PowerSettingRegisterNotification delivers the initial state almost immediately.
                initialModernReady.Wait(150);
            }
        }
        catch { }

        try
        {
            _legacyPowerSavingCallback = (_, _, settingPtr) =>
            {
                if (settingPtr != IntPtr.Zero)
                {
                    var setting = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(settingPtr);
                    if (setting.DataLength >= sizeof(uint))
                    {
                        _legacyPowerSavingOn = setting.Data != 0;
                        RefreshEnergySaverStateFromCallbacks();
                    }
                }
                return 0;
            };

            var legacyGuid = GUID_POWER_SAVING_STATUS;
            var legacyParams = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
            {
                Callback = Marshal.GetFunctionPointerForDelegate(_legacyPowerSavingCallback),
                Context = IntPtr.Zero
            };
            PowerSettingRegisterNotification(ref legacyGuid, DEVICE_NOTIFY_CALLBACK, ref legacyParams, out _legacyPowerSavingHandle);
        }
        catch { }

        _isEnergySaverActive = QueryEnergySaverStatus();
    }

    private static void RefreshEnergySaverStateFromCallbacks()
    {
        var active = QueryEnergySaverStatus();
        if (active == _isEnergySaverActive)
            return;

        _isEnergySaverActive = active;
        var dq = _uiDispatcherQueue;
        if (dq is not null)
        {
            dq.TryEnqueue(() =>
            {
                EnergySaverChanged?.Invoke(active);
                EvaluateNow("Energy Saver changed", energySaverToggledOverride: true);
            });
        }
        else
        {
            EnergySaverChanged?.Invoke(active);
        }
    }

    private static bool QueryEnergySaverStatus()
    {
        if (_modernEnergySaverOn || _legacyPowerSavingOn)
            return true;

        try
        {
            return PowerManager.EnergySaverStatus == EnergySaverStatus.On;
        }
        catch
        {
            return false;
        }
    }

    private static PowerBudget ActiveBudget => PowerBudgetPolicy.Compute(
        (PowerState)CurrentMode,
        (PowerTier)DetectedTier,
        _isEnergySaverActive,
        AppSettingsStore.Current.BackgroundTabSleepSeconds);

    private static HardwareTier DetectHardwareTier()
    {
        try
        {
            var totalBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            var totalGb = totalBytes / (1024.0 * 1024.0 * 1024.0);
            var cores = Environment.ProcessorCount;
            if (totalGb <= 8.5 || cores <= 4)
                return HardwareTier.Low;
            if (totalGb > 17.0 && cores >= 8)
                return HardwareTier.High;
            return HardwareTier.Standard;
        }
        catch
        {
            return HardwareTier.Standard;
        }
    }

    public static int ActivePrefetchMargin => ActiveBudget.PrefetchMargin;

    public static long ActiveCacheBudgetBytes => ActiveBudget.CacheBudgetBytes;

    public static int ActiveMaxRenderWidthPx => ActiveBudget.MaxRenderWidthPx;

    public static double ActiveMaxRenderMegapixels => ActiveBudget.MaxRenderMegapixels;

    public static int ActiveMaxRenderConcurrency => ActiveBudget.MaxRenderConcurrency;

    public static int ActiveMaxTileCount => ActiveBudget.MaxTileCount;

    public static int ActiveIdleTrimDelaySeconds => ActiveBudget.IdleTrimDelaySeconds;

    public static int ActiveMaxConversionConcurrency => (CurrentMode == AppPowerMode.Normal && !_isEnergySaverActive)
        ? Math.Max(1, Environment.ProcessorCount / 2)
        : 1;

    public static int EffectiveTabSleepSeconds => ActiveBudget.EffectiveTabSleepSeconds;

    public static void Initialize(DispatcherQueue dispatcherQueue)
    {
        EnsureEnergySaverMonitoring();
        lock (Gate)
        {
            if (_initialized) return;
            _initialized = true;
            _uiDispatcherQueue = dispatcherQueue;
            _lastActiveUtc = DateTimeOffset.UtcNow;
            _lastCpuSampleUtc = DateTimeOffset.UtcNow;
            try
            {
                using var proc = Process.GetCurrentProcess();
                _lastCpuTotal = proc.TotalProcessorTime;
                LastWorkingSetBytes = proc.WorkingSet64;
            }
            catch { }
        }

        AppSettingsStore.SettingsChanged += () => EvaluateNow("Settings changed");

        try
        {
            PowerManager.EnergySaverStatusChanged += (_, _) =>
                dispatcherQueue.TryEnqueue(() => EvaluateNow("Energy Saver changed"));
        }
        catch { }

        _monitorTimer = dispatcherQueue.CreateTimer();
        _monitorTimer.Interval = TimeSpan.FromSeconds(10);
        _monitorTimer.IsRepeating = true;
        _monitorTimer.Tick += (_, _) => EvaluateNow();
        _monitorTimer.Start();

        EvaluateNow("Startup");
    }

    public static void UpdateWindowActivity(bool anyWindowActive, bool allMinimized)
    {
        var now = DateTimeOffset.UtcNow;
        var wokeFromMinimized = false;
        var justMinimized = false;
        lock (Gate)
        {
            _isAnyWindowActive = anyWindowActive;
            if (anyWindowActive)
                _lastActiveUtc = now;

            if (allMinimized && !_isAllMinimized)
            {
                _minimizedSinceUtc = now;
                justMinimized = true;
            }
            else if (!allMinimized && _isAllMinimized)
            {
                _minimizedSinceUtc = DateTimeOffset.MaxValue;
                wokeFromMinimized = true;
            }
            _isAllMinimized = allMinimized;
        }

        if (wokeFromMinimized && CurrentMode == AppPowerMode.Suspended)
        {
            EvaluateNow("Window restored");
        }
        else if (justMinimized && AppSettingsStore.Current.SuspendWhenMinimized)
        {
            EvaluateNow("Window minimized");
        }
        else if (anyWindowActive && CurrentMode != AppPowerMode.Normal)
        {
            EvaluateNow("Window focused");
        }
    }

    public static void SetConversionActive(bool active)
    {
        lock (Gate)
        {
            _isConversionActive = active;
        }
        if (!active)
            EvaluateNow("Conversion completed");
    }

    public static void EvaluateNow(string? triggerHint = null, bool energySaverToggledOverride = false)
    {
        var settings = AppSettingsStore.Current;
        var now = DateTimeOffset.UtcNow;
        long wsBytes = 0;
        double cpuPct = 0;

        try
        {
            using var proc = Process.GetCurrentProcess();
            wsBytes = proc.WorkingSet64;
            var totalCpu = proc.TotalProcessorTime;
            var elapsed = (now - _lastCpuSampleUtc).TotalSeconds;
            if (elapsed >= 1.0)
            {
                var cpuDelta = (totalCpu - _lastCpuTotal).TotalSeconds;
                cpuPct = Math.Clamp((cpuDelta / elapsed) * 100.0, 0.0, 100.0 * Environment.ProcessorCount);
                _lastCpuTotal = totalCpu;
                _lastCpuSampleUtc = now;
            }
            else
            {
                cpuPct = LastCpuPercent;
            }
        }
        catch { }

        LastWorkingSetBytes = wsBytes;
        LastCpuPercent = cpuPct;

        var memThresholdBytes = Math.Clamp(settings.MemoryPressureThresholdMb, 128, 8192) * 1024L * 1024L;
        var highMem = wsBytes >= memThresholdBytes;
        var lowMem = wsBytes < (long)(memThresholdBytes * 0.80);

        bool energySaverOn = QueryEnergySaverStatus();
        bool energySaverToggled = energySaverToggledOverride || energySaverOn != _isEnergySaverActive;
        if (energySaverOn != _isEnergySaverActive)
        {
            _isEnergySaverActive = energySaverOn;
            EnergySaverChanged?.Invoke(energySaverOn);
        }

        bool allMinimized;
        bool anyWindowActive;
        bool conversionActive;
        TimeSpan idleDuration;
        TimeSpan minimizedDuration;

        lock (Gate)
        {
            allMinimized = _isAllMinimized;
            anyWindowActive = _isAnyWindowActive;
            conversionActive = _isConversionActive;
            idleDuration = now - _lastActiveUtc;
            minimizedDuration = allMinimized && _minimizedSinceUtc != DateTimeOffset.MaxValue
                ? now - _minimizedSinceUtc
                : TimeSpan.Zero;

            if (!conversionActive && cpuPct >= 65.0)
                _highCpuStreak++;
            else
                _highCpuStreak = 0;

            if (lowMem && !energySaverOn && _highCpuStreak == 0 && (anyWindowActive || idleDuration < TimeSpan.FromSeconds(60)))
                _lowPressureStreak++;
            else
                _lowPressureStreak = 0;
        }

        var externalWindowsEco = IsExternalWindowsEfficiencyModeActive();
        AppPowerMode targetMode = AppPowerMode.Normal;
        string reason = string.Empty;

        if (allMinimized && settings.SuspendWhenMinimized)
        {
            targetMode = AppPowerMode.Suspended;
            reason = "Window minimized";
        }
        else if (externalWindowsEco)
        {
            targetMode = AppPowerMode.Efficiency;
            reason = "Windows Efficiency Mode";
        }
        else if (settings.EfficiencyMode == EfficiencyModePreference.AlwaysOn)
        {
            targetMode = AppPowerMode.Efficiency;
            reason = "Always on";
        }
        else if (settings.EfficiencyMode == EfficiencyModePreference.Auto)
        {
            if (energySaverOn)
            {
                targetMode = AppPowerMode.Efficiency;
                reason = "Energy Saver";
            }
            else if (highMem)
            {
                targetMode = AppPowerMode.Efficiency;
                reason = $"High memory ({wsBytes / (1024 * 1024)} MB)";
            }
            else if (_highCpuStreak >= 2)
            {
                targetMode = AppPowerMode.Efficiency;
                reason = "High CPU load";
            }
            else if (!anyWindowActive && idleDuration >= TimeSpan.FromSeconds(60))
            {
                targetMode = AppPowerMode.Efficiency;
                reason = "Idle in background";
            }
            else if (CurrentMode == AppPowerMode.Efficiency &&
                     _lowPressureStreak < 2 &&
                     triggerHint != "Window focused" &&
                     triggerHint != "Energy Saver changed")
            {
                // Hysteresis to prevent rapid mode flapping.
                targetMode = AppPowerMode.Efficiency;
                reason = _currentReason;
            }
        }

        if (targetMode != CurrentMode || energySaverToggled || (!string.IsNullOrEmpty(reason) && reason != _currentReason))
        {
            TransitionTo(targetMode, reason, isExternalWindowsEco: externalWindowsEco, energySaverActivated: energySaverToggled && energySaverOn);
        }

        UpdateMonitorTimerInterval();
        MonitorTick?.Invoke();
    }

    private static void UpdateMonitorTimerInterval()
    {
        var timer = _monitorTimer;
        if (timer is null) return;
        var desired = TimeSpan.FromSeconds(ActiveBudget.MonitorIntervalSeconds);
        if (timer.Interval != desired)
            timer.Interval = desired;
    }

    private static bool IsExternalWindowsEfficiencyModeActive()
    {
        if (_appAppliedEco) return false;
        try
        {
            var proc = GetCurrentProcess();
            var hasEcoThrottling = GetProcessInformation(
                proc,
                ProcessPowerThrottlingInfoClass,
                out var state,
                Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>()) &&
                (state.StateMask & PROCESS_POWER_THROTTLING_EXECUTION_SPEED) != 0;

            var isIdlePriority = GetPriorityClass(proc) == IDLE_PRIORITY_CLASS;
            return hasEcoThrottling || isIdlePriority;
        }
        catch
        {
            return false;
        }
    }

    private static void TransitionTo(AppPowerMode newMode, string reason, bool isExternalWindowsEco, bool energySaverActivated = false)
    {
        var previous = CurrentMode;
        CurrentMode = newMode;
        _currentReason = reason;

        var shouldTrim = newMode == AppPowerMode.Suspended ||
            energySaverActivated ||
            (newMode == AppPowerMode.Efficiency && previous == AppPowerMode.Normal);

        ApplyOsPowerState(
            newMode,
            trimWorkingSet: shouldTrim,
            isExternalWindowsEco: isExternalWindowsEco);
        ModeChanged?.Invoke(newMode, reason);

        if (shouldTrim)
        {
            // Trim shared worker and host working set after ModeChanged listeners release caches/bitmaps/tiles.
            SharedPdfWorkerHost.Default.TrimWorkingSet();
            TrimProcessWorkingSet();
        }
    }

    public static void TrimProcessWorkingSet()
    {
        try
        {
            SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
        }
        catch { }
    }

    private static void ApplyOsPowerState(AppPowerMode mode, bool trimWorkingSet, bool isExternalWindowsEco)
    {
        var proc = GetCurrentProcess();
        var throttleWorker = mode != AppPowerMode.Normal || _isEnergySaverActive;
        SharedPdfWorkerHost.Default.SetBackgroundPriority(throttleWorker);

        if (!isExternalWindowsEco)
        {
            var enableEco = mode != AppPowerMode.Normal || _isEnergySaverActive;

            if (enableEco)
            {
                try
                {
                    var flags = PROCESS_POWER_THROTTLING_EXECUTION_SPEED | PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION;
                    var throttling = new PROCESS_POWER_THROTTLING_STATE
                    {
                        Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                        ControlMask = flags,
                        StateMask = flags
                    };
                    if (!SetProcessInformation(
                        proc,
                        ProcessPowerThrottlingInfoClass,
                        ref throttling,
                        Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>()))
                    {
                        throttling.ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED;
                        throttling.StateMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED;
                        SetProcessInformation(
                            proc,
                            ProcessPowerThrottlingInfoClass,
                            ref throttling,
                            Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
                    }
                }
                catch { }

                try
                {
                    // Windows 11 Efficiency Mode requires both EcoQoS throttling and IDLE_PRIORITY_CLASS.
                    SetPriorityClass(proc, IDLE_PRIORITY_CLASS);
                }
                catch { }

                _appAppliedEco = true;
            }
            else if (_appAppliedEco)
            {
                try
                {
                    // Reset ControlMask=0, StateMask=0 to let Windows manage EcoQoS (never opt out of Windows Efficiency Mode).
                    var throttling = new PROCESS_POWER_THROTTLING_STATE
                    {
                        Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                        ControlMask = 0,
                        StateMask = 0
                    };
                    SetProcessInformation(
                        proc,
                        ProcessPowerThrottlingInfoClass,
                        ref throttling,
                        Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
                }
                catch { }

                try
                {
                    SetPriorityClass(proc, NORMAL_PRIORITY_CLASS);
                }
                catch { }

                _appAppliedEco = false;
            }
        }

        if (trimWorkingSet)
        {
            TrimProcessWorkingSet();
        }
    }
}
