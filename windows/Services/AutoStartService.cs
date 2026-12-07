using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace QuickTransfer.Services;

public static class AutoStartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "QuickTransfer";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception error)
        {
            Trace.WriteLine("读取开机自启动状态失败：" + error.Message);
            return false;
        }
    }

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
            ?? throw new IOException("无法访问系统启动项注册表");
        if (enabled)
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                throw new FileNotFoundException("无法定位当前程序路径");
            var command = $"\"{Path.GetFullPath(exePath)}\" --background";
            key.SetValue(ValueName, command, RegistryValueKind.String);
            Trace.WriteLine("已开启开机自启动：" + command);
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
            Trace.WriteLine("已关闭开机自启动");
        }
    }

    public static void SyncIfEnabled()
    {
        try
        {
            if (!IsEnabled()) return;
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;
            var expected = $"\"{Path.GetFullPath(exePath)}\" --background";
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key == null) return;
            var current = key.GetValue(ValueName) as string;
            if (!string.Equals(current, expected, StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue(ValueName, expected, RegistryValueKind.String);
                Trace.WriteLine("已更新开机自启动路径：" + expected);
            }
        }
        catch (Exception error)
        {
            Trace.WriteLine("同步开机自启动路径失败：" + error.Message);
        }
    }
}
