using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace QuickTransfer.Services;

public sealed class SingleInstanceManager : IDisposable
{
    private const string MutexName = @"Local\com.chongyang.quicktransfer.client";
    private const string ActivateEventName = @"Local\com.chongyang.quicktransfer.activate";
    private const string TerminateEventName = @"Local\com.chongyang.quicktransfer.terminate";
    private static readonly string[] KnownProcessNames = ["QuickTransfer", "QuickTransfer.Desktop"];
    private static readonly string[] KnownAssemblyNames =
    [
        "QuickTransfer.Desktop.dll",
        "QuickTransfer.Desktop.exe",
        "QuickTransfer.exe",
        "QuickTransfer.Desktop"
    ];

    private Mutex? instance;
    private EventWaitHandle? activate;
    private RegisteredWaitHandle? activationWait;
    private EventWaitHandle? terminate;
    private RegisteredWaitHandle? terminateWait;
    private bool ownsInstance;
    private bool disposed;

    private static string PidFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuickTransfer", "instance.pid");

    public void AcquireAndReplaceExisting(Action onActivate, Action onTerminateRequested)
    {
        instance = new Mutex(false, MutexName);
        ownsInstance = TryAcquireMutex(instance, 0);

        var existingProcesses = FindExistingProcesses(deepScan: !ownsInstance);
        if (!ownsInstance || existingProcesses.Count > 0)
        {
            ReplaceExistingInstances(existingProcesses);
        }

        if (!ownsInstance)
        {
            throw new InvalidOperationException("无法结束已运行的旧快传进程，请手动退出旧快传或以管理员身份运行");
        }

        WriteCurrentPid();

        terminate = new EventWaitHandle(false, EventResetMode.AutoReset, TerminateEventName);
        terminate.Reset();
        terminateWait = ThreadPool.RegisterWaitForSingleObject(terminate, (_, _) =>
        {
            if (!disposed) onTerminateRequested();
        }, null, Timeout.Infinite, true);

        activate = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        activate.Reset();
        activationWait = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) =>
        {
            if (!disposed) onActivate();
        }, null, Timeout.Infinite, false);
    }

    private void ReplaceExistingInstances(List<Process> initialProcesses)
    {
        try
        {
            var gracefulSignaled = TrySignalGracefulExit();
            if (gracefulSignaled)
            {
                if (!ownsInstance && instance != null)
                {
                    ownsInstance = TryAcquireMutex(instance, 600);
                }
                else
                {
                    WaitForProcessesExit(initialProcesses, 600);
                }
            }
        }
        finally
        {
            DisposeProcesses(initialProcesses);
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var remaining = FindExistingProcesses(deepScan: !ownsInstance);
            try
            {
                foreach (var process in remaining)
                {
                    KillProcess(process);
                }
            }
            finally
            {
                DisposeProcesses(remaining);
            }

            if (!ownsInstance && instance != null)
            {
                ownsInstance = TryAcquireMutex(instance, 1000);
            }

            if (ownsInstance && !HasAnyRemainingQuickTransferProcess())
            {
                break;
            }
        }
    }

    private static bool TrySignalGracefulExit()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(TerminateEventName, out var existing))
            {
                using (existing)
                {
                    Trace.WriteLine("检测到已运行的旧快传，正在通知其退出");
                    existing.Set();
                    return true;
                }
            }
        }
        catch (Exception error)
        {
            Trace.WriteLine("发送旧快传退出信号失败：" + error.Message);
        }
        return false;
    }

    private static bool TryAcquireMutex(Mutex mutex, int timeoutMs)
    {
        try
        {
            return mutex.WaitOne(timeoutMs);
        }
        catch (AbandonedMutexException)
        {
            Trace.WriteLine("已接管旧快传遗留的实例锁");
            return true;
        }
    }

    private static bool HasAnyRemainingQuickTransferProcess()
    {
        var list = FindExistingProcesses(deepScan: false);
        try
        {
            return list.Count > 0;
        }
        finally
        {
            DisposeProcesses(list);
        }
    }

    private static List<Process> FindExistingProcesses(bool deepScan)
    {
        var currentPid = Environment.ProcessId;
        var currentSession = Process.GetCurrentProcess().SessionId;
        var found = new Dictionary<int, Process>();

        var recordedPid = ReadRecordedPid();
        if (recordedPid is > 0 && recordedPid.Value != currentPid)
        {
            TryAddIfQuickTransfer(recordedPid.Value, currentSession, found);
        }

        foreach (var name in KnownProcessNames)
        {
            Process[] matches;
            try { matches = Process.GetProcessesByName(name); }
            catch { continue; }

            foreach (var process in matches)
            {
                if (process.Id == currentPid || found.ContainsKey(process.Id))
                {
                    process.Dispose();
                    continue;
                }
                if (IsSameSession(process, currentSession))
                {
                    found[process.Id] = process;
                }
                else
                {
                    process.Dispose();
                }
            }
        }

        if (deepScan && found.Count == 0)
        {
            Process[] all;
            try { all = Process.GetProcesses(); }
            catch { all = Array.Empty<Process>(); }

            foreach (var process in all)
            {
                if (process.Id == currentPid || found.ContainsKey(process.Id))
                {
                    process.Dispose();
                    continue;
                }
                if (IsSameSession(process, currentSession) && MatchesQuickTransferMetadata(process))
                {
                    found[process.Id] = process;
                }
                else
                {
                    process.Dispose();
                }
            }
        }

        return found.Values.ToList();
    }

    private static void TryAddIfQuickTransfer(int pid, int currentSession, Dictionary<int, Process> found)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(pid);
            if (!process.HasExited && IsSameSession(process, currentSession) &&
                (IsKnownProcessName(process.ProcessName) || MatchesQuickTransferMetadata(process)))
            {
                found[pid] = process;
                process = null;
            }
        }
        catch { }
        finally
        {
            process?.Dispose();
        }
    }

    private static bool IsKnownProcessName(string name) =>
        KnownProcessNames.Any(known => string.Equals(known, name, StringComparison.OrdinalIgnoreCase));

    private static bool IsSameSession(Process process, int currentSession)
    {
        try { return process.SessionId == currentSession; }
        catch { return false; }
    }

    private static bool MatchesQuickTransferMetadata(Process process)
    {
        try
        {
            var info = process.MainModule?.FileVersionInfo;
            if (info == null) return false;
            return MatchesKnownAssembly(info.OriginalFilename) ||
                   MatchesKnownAssembly(info.InternalName) ||
                   MatchesKnownAssembly(info.ProductName);
        }
        catch
        {
            return false;
        }
    }

    private static bool MatchesKnownAssembly(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        KnownAssemblyNames.Any(known => string.Equals(known, value.Trim(), StringComparison.OrdinalIgnoreCase));

    private static void WaitForProcessesExit(List<Process> processes, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        foreach (var process in processes)
        {
            var remaining = (int)Math.Max(0, deadline - Environment.TickCount64);
            if (remaining <= 0) break;
            try
            {
                if (!process.HasExited) process.WaitForExit(remaining);
            }
            catch { }
        }
    }

    private static void KillProcess(Process process)
    {
        try
        {
            if (process.HasExited) return;
            Trace.WriteLine($"正在强制结束旧快传进程：{process.ProcessName} (PID={process.Id})");
            process.Kill(entireProcessTree: true);
            process.WaitForExit(3000);
        }
        catch (InvalidOperationException) { }
        catch (Exception error)
        {
            Trace.WriteLine($"结束旧快传进程失败 (PID={process.Id})：{error.Message}");
        }
    }

    private static void DisposeProcesses(List<Process> processes)
    {
        foreach (var process in processes)
        {
            try { process.Dispose(); }
            catch { }
        }
    }

    private static int? ReadRecordedPid()
    {
        try
        {
            if (!File.Exists(PidFilePath)) return null;
            var text = File.ReadAllText(PidFilePath).Trim();
            return int.TryParse(text, out var pid) ? pid : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteCurrentPid()
    {
        try
        {
            var directory = Path.GetDirectoryName(PidFilePath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(PidFilePath, Environment.ProcessId.ToString());
        }
        catch (Exception error)
        {
            Trace.WriteLine("写入实例进程号失败：" + error.Message);
        }
    }

    private static void ClearCurrentPid()
    {
        try
        {
            if (ReadRecordedPid() == Environment.ProcessId)
            {
                File.Delete(PidFilePath);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        terminateWait?.Unregister(null);
        terminate?.Dispose();
        activationWait?.Unregister(null);
        activate?.Dispose();

        ClearCurrentPid();

        if (ownsInstance && instance != null)
        {
            try { instance.ReleaseMutex(); }
            catch { }
        }
        instance?.Dispose();
        ownsInstance = false;
    }
}
