using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace TDM.Services
{
    public sealed class SystemUsageSnapshot
    {
        public double CpuPercent { get; init; }
        public double RamUsedGB { get; init; }
        public double RamTotalGB { get; init; }
        public double RamPercent { get; init; }
        public TimeSpan Uptime { get; init; }
    }

    public sealed class ProcessUsageSnapshot
    {
        public double CpuPercent { get; init; }
        public double RamMB { get; init; }
    }

    public static class SystemMonitorService
    {
        private static readonly DispatcherTimer _timer = new()
        {
            Interval = TimeSpan.FromSeconds(1),
        };

        // System-wide
        private static long _prevIdleTime;
        private static long _prevKernelTime;
        private static long _prevUserTime;
        private static bool _cpuInitialized;

        // TDM self
        private static TimeSpan _prevProcCpu;
        private static DateTime _prevProcTimestamp;

        public static SystemUsageSnapshot SystemUsage { get; private set; } = new();
        public static ProcessUsageSnapshot SelfUsage { get; private set; } = new();

        public static event Action? Updated;

        static SystemMonitorService()
        {
            InitCpuCounters();
            InitSelfCounters();
            _timer.Tick += (_, _) => Refresh();
            _timer.Start();
        }

        public static void EnsureStarted() { /* static ctor does the work */
        }

        private static bool _notified12h;
        private static bool _notified72h;

        private static void Refresh()
        {
            SystemUsage = ReadSystemUsage();
            SelfUsage = ReadSelfUsage();
            CheckUptimeNotifications(SystemUsage.Uptime);
            Updated?.Invoke();
        }

        private static void CheckUptimeNotifications(TimeSpan uptime)
        {
            if (!_notified72h && uptime.TotalHours >= 72)
            {
                _notified72h = true;
                _notified12h = true;
                NotificationService.AddOrUpdate(
                    new Notification
                    {
                        Key = "uptime-warning",
                        Title = "\u26a0\ufe0f System uptime: " + FormatUptime(uptime),
                        Description =
                            "Your PC has been running for over 3 days straight. Performance, memory leaks, and stability degrade significantly. You should really restart soon.",
                        ActionText = "Dismiss",
                        Action = () => NotificationService.Remove("uptime-warning"),
                        SecondaryActionText = "Restart now",
                        SecondaryAction = RestartNow,
                    }
                );
            }
            else if (!_notified12h && uptime.TotalHours >= 12)
            {
                _notified12h = true;
                NotificationService.AddOrUpdate(
                    new Notification
                    {
                        Key = "uptime-warning",
                        Title = "\u23f0 System uptime: " + FormatUptime(uptime),
                        Description =
                            "Your PC has been running for over 12 hours. Consider restarting if things feel sluggish.",
                        ActionText = "Dismiss",
                        Action = () => NotificationService.Remove("uptime-warning"),
                        SecondaryActionText = "Restart now",
                        SecondaryAction = RestartNow,
                    }
                );
            }
        }

        private static void RestartNow()
        {
            try
            {
                Process.Start(
                    new ProcessStartInfo
                    {
                        FileName = "shutdown.exe",
                        Arguments = "/r /t 0",
                        UseShellExecute = true,
                    }
                );
            }
            catch (Exception ex)
            {
                NotificationService.AddOrUpdate(
                    new Notification
                    {
                        Key = "uptime-restart-error",
                        Title = "Restart failed",
                        Description =
                            $"Could not trigger restart automatically: {ex.Message}",
                        ActionText = "Dismiss",
                        Action = () => NotificationService.Remove("uptime-restart-error"),
                    }
                );
            }
        }

        public static string FormatUptime(TimeSpan t)
        {
            if (t.TotalDays >= 1)
                return $"{(int)t.TotalDays}d {t.Hours:00}h {t.Minutes:00}m";
            if (t.TotalHours >= 1)
                return $"{(int)t.TotalHours}h {t.Minutes:00}m";
            return $"{t.Minutes}m {t.Seconds:00}s";
        }

        // ── System CPU via GetSystemTimes ──────────────────────────────────
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(
            out long idleTime,
            out long kernelTime,
            out long userTime
        );

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        private static void InitCpuCounters()
        {
            if (GetSystemTimes(out var idle, out var kernel, out var user))
            {
                _prevIdleTime = idle;
                _prevKernelTime = kernel;
                _prevUserTime = user;
                _cpuInitialized = true;
            }
        }

        private static void InitSelfCounters()
        {
            var proc = Process.GetCurrentProcess();
            _prevProcCpu = proc.TotalProcessorTime;
            _prevProcTimestamp = DateTime.UtcNow;
        }

        private static SystemUsageSnapshot ReadSystemUsage()
        {
            // CPU
            double cpuPct = 0;
            if (_cpuInitialized && GetSystemTimes(out var idle, out var kernel, out var user))
            {
                var idleDelta = idle - _prevIdleTime;
                var kernelDelta = kernel - _prevKernelTime;
                var userDelta = user - _prevUserTime;
                var totalDelta = kernelDelta + userDelta;

                cpuPct = totalDelta > 0 ? (1.0 - (double)idleDelta / totalDelta) * 100.0 : 0;

                _prevIdleTime = idle;
                _prevKernelTime = kernel;
                _prevUserTime = user;

                cpuPct = Math.Clamp(cpuPct, 0, 100);
            }

            // RAM
            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            double ramUsed = 0,
                ramTotal = 0,
                ramPct = 0;
            if (GlobalMemoryStatusEx(ref mem))
            {
                ramTotal = mem.ullTotalPhys / (1024.0 * 1024 * 1024);
                var ramAvail = mem.ullAvailPhys / (1024.0 * 1024 * 1024);
                ramUsed = ramTotal - ramAvail;
                ramPct = ramTotal > 0 ? ramUsed / ramTotal * 100.0 : 0;
            }

            return new SystemUsageSnapshot
            {
                CpuPercent = Math.Round(cpuPct, 1),
                RamUsedGB = Math.Round(ramUsed, 1),
                RamTotalGB = Math.Round(ramTotal, 1),
                RamPercent = Math.Round(ramPct, 1),
                Uptime = TimeSpan.FromMilliseconds(Environment.TickCount64),
            };
        }

        private static ProcessUsageSnapshot ReadSelfUsage()
        {
            try
            {
                var proc = Process.GetCurrentProcess();
                var now = DateTime.UtcNow;
                var elapsed = (now - _prevProcTimestamp).TotalMilliseconds;

                double cpuPct = 0;
                if (elapsed > 0)
                {
                    var cpuDelta = (proc.TotalProcessorTime - _prevProcCpu).TotalMilliseconds;
                    cpuPct = cpuDelta / elapsed / Environment.ProcessorCount * 100.0;
                    cpuPct = Math.Clamp(cpuPct, 0, 100);
                }

                _prevProcCpu = proc.TotalProcessorTime;
                _prevProcTimestamp = now;

                var ramMB = proc.WorkingSet64 / (1024.0 * 1024);

                return new ProcessUsageSnapshot
                {
                    CpuPercent = Math.Round(cpuPct, 1),
                    RamMB = Math.Round(ramMB, 1),
                };
            }
            catch
            {
                return new ProcessUsageSnapshot();
            }
        }
    }
}
