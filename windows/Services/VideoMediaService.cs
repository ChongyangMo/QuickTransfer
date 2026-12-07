using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace QuickTransfer.Services;

internal static class VideoMediaService
{
    private const int GpsDefault = 0;
    private const int GpsFastPropertiesOnly = 0x8;
    private const ushort VtUi4 = 19;
    private const ushort VtUi8 = 21;

    private static readonly PropertyKey VideoFrameWidthKey = new(new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), 3);
    private static readonly PropertyKey VideoFrameHeightKey = new(new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), 4);
    private static readonly PropertyKey VideoOrientationKey = new(new Guid("64440491-4C8B-11D1-8B70-080036B11A03"), 42);
    private static readonly PropertyKey MediaDurationKey = new(new Guid("64440490-4C8B-11D1-8B70-080036B11A03"), 3);

    private static readonly BlockingCollection<Action> StaQueue = new();
    private static readonly Thread StaWorker = StartStaWorker();

    public static bool IsVideo(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".mp4" or ".mov" or ".m4v" or ".mkv" or ".avi" or ".webm" or ".wmv" or ".flv" or ".3gp" or ".3g2" or ".mpg" or ".mpeg" or ".ts" or ".mts" or ".m2ts" or ".asf" or ".ogv" or ".rmvb";

    public static string FormatDuration(TimeSpan? duration)
    {
        if (duration is not { TotalSeconds: >= 0.5 } value) return "";
        var total = (int)Math.Round(value.TotalSeconds, MidpointRounding.AwayFromZero);
        var hours = total / 3600;
        var minutes = (total % 3600) / 60;
        var seconds = total % 60;
        return hours > 0 ? $"{hours}:{minutes:00}:{seconds:00}" : $"{minutes}:{seconds:00}";
    }

    public static (double AspectRatio, TimeSpan? Duration) ReadMetadata(string path)
    {
        double ratio = 16.0 / 9.0;
        TimeSpan? duration = null;
        try
        {
            var fullPath = Path.GetFullPath(path);
            var iid = typeof(IPropertyStore).GUID;
            var hr = SHGetPropertyStoreFromParsingName(fullPath, IntPtr.Zero, GpsFastPropertiesOnly, ref iid, out var store);
            if (hr != 0 || store == null)
                hr = SHGetPropertyStoreFromParsingName(fullPath, IntPtr.Zero, GpsDefault, ref iid, out store);
            if (hr != 0 || store == null) return (ratio, duration);

            try
            {
                var width = TryGetUInt32(store, VideoFrameWidthKey);
                var height = TryGetUInt32(store, VideoFrameHeightKey);
                var orientation = TryGetUInt32(store, VideoOrientationKey);
                if (width > 0 && height > 0)
                {
                    if (orientation is 90 or 270) (width, height) = (height, width);
                    ratio = (double)width / height;
                }
                var ticks = TryGetUInt64(store, MediaDurationKey);
                if (ticks > 0 && ticks <= (ulong)TimeSpan.MaxValue.Ticks)
                    duration = TimeSpan.FromTicks((long)ticks);
            }
            finally
            {
                Marshal.FinalReleaseComObject(store);
            }
        }
        catch (Exception error)
        {
            Trace.WriteLine("读取视频元数据失败：" + error.Message);
        }
        return (ratio, duration);
    }

    public static Task<BitmapSource?> LoadThumbnailAsync(string path, int maxPixels = 640)
    {
        _ = StaWorker;
        var completion = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        StaQueue.Add(() =>
        {
            try { completion.TrySetResult(LoadThumbnailOnSta(path, maxPixels)); }
            catch (Exception error)
            {
                Trace.WriteLine("生成视频缩略图失败：" + error.Message);
                completion.TrySetResult(null);
            }
        });
        return completion.Task;
    }

    private static BitmapSource? LoadThumbnailOnSta(string path, int maxPixels)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath)) return null;
        var iid = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromParsingName(fullPath, IntPtr.Zero, ref iid, out var factory) != 0 || factory == null)
            return null;

        try
        {
            var size = new NativeSize { Width = maxPixels, Height = maxPixels };
            var hr = factory.GetImage(size, Siigbf.ThumbnailOnly | Siigbf.BiggerSizeOk, out var hBitmap);
            if (hr != 0 || hBitmap == IntPtr.Zero) return null;
            try
            {
                var bitmap = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                bitmap.Freeze();
                return bitmap;
            }
            finally
            {
                DeleteObject(hBitmap);
            }
        }
        finally
        {
            Marshal.FinalReleaseComObject(factory);
            CoFreeUnusedLibraries();
        }
    }

    private static Thread StartStaWorker()
    {
        var thread = new Thread(() =>
        {
            foreach (var action in StaQueue.GetConsumingEnumerable())
                action();
        })
        {
            IsBackground = true,
            Name = "QuickTransferVideoThumbnails"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread;
    }

    private static uint TryGetUInt32(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(ref key, out var value) != 0) return 0;
        try { return value.VariantType == VtUi4 ? (uint)value.Data1 : 0; }
        finally { PropVariantClear(ref value); }
    }

    private static ulong TryGetUInt64(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(ref key, out var value) != 0) return 0;
        try { return value.VariantType == VtUi8 ? value.Data1 : 0; }
        finally { PropVariantClear(ref value); }
    }

    [Flags]
    private enum Siigbf : uint
    {
        ResizeToFit = 0x00,
        BiggerSizeOk = 0x01,
        ThumbnailOnly = 0x08
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey(Guid formatId, uint propertyId)
    {
        public Guid FormatId = formatId;
        public uint PropertyId = propertyId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort VariantType;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public ulong Data1;
        public ulong Data2;
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, Siigbf flags, out IntPtr phbm);
    }

    [ComImport]
    [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint count);
        [PreserveSig]
        int GetAt(uint index, out PropertyKey key);
        [PreserveSig]
        int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string path,
        IntPtr bindContext,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetPropertyStoreFromParsingName(
        string path,
        IntPtr bindContext,
        int flags,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? ppv);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    [DllImport("ole32.dll")]
    private static extern void CoFreeUnusedLibraries();

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);
}
