using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.CSharp.RuntimeBinder;

internal static class ExplorerWindow
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Window;
        public uint Id;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    public static void Open(string path, bool selectFile)
    {
        path = Path.GetFullPath(path);
        var folder = selectFile ? Path.GetDirectoryName(path) : path;
        uint initiatingProcess;
        GetWindowThreadProcessId(GetForegroundWindow(), out initiatingProcess);
        Marshal.ThrowExceptionForHR(CoInitializeEx(IntPtr.Zero, 2)); // COINIT_APARTMENTTHREADED
        try
        {
            AllowForeground(GetShellWindow());
            if (selectFile)
            {
                IntPtr item;
                Marshal.ThrowExceptionForHR(SHParseDisplayName(path, IntPtr.Zero, out item, 0, IntPtr.Zero));
                try { Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0)); }
                finally { Marshal.FreeCoTaskMem(item); }
            }
            else
            {
                Directory.CreateDirectory(folder);
                using (Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Normal })) { }
            }
            ActivateFolder(folder, initiatingProcess);
        }
        finally { CoUninitialize(); }
    }

    private static void ActivateFolder(string folder, uint initiatingProcess)
    {
        object shell = null, windows = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true));
            windows = ((dynamic)shell).Windows();
            var wait = Stopwatch.StartNew();
            bool triedForegroundThread = false;
            while (wait.ElapsedMilliseconds < 2200)
            {
                var target = FindFolderWindow((dynamic)windows, folder);
                if (target != IntPtr.Zero)
                {
                    var foreground = GetForegroundWindow();
                    if (target == foreground)
                    {
                        Thread.Sleep(100);
                        if (GetForegroundWindow() == target)
                            return;
                        continue;
                    }
                    uint foregroundProcess, targetProcess;
                    var foregroundThread = GetWindowThreadProcessId(foreground, out foregroundProcess);
                    GetWindowThreadProcessId(target, out targetProcess);
                    if (foregroundProcess != 0 && foregroundProcess != initiatingProcess && foregroundProcess != targetProcess)
                        return;
                    if (IsIconic(target))
                        ShowWindowAsync(target, 9); // SW_RESTORE
                    AllowForeground(target);
                    SetForegroundWindow(target);
                    Thread.Sleep(75);
                    if (!triedForegroundThread && GetForegroundWindow() == foreground)
                    {
                        triedForegroundThread = true;
                        ActivateFromForegroundThread(target, foreground, foregroundThread);
                    }
                    continue;
                }
                Thread.Sleep(75);
            }
        }
        catch (COMException) { /* Explorer has already received the open request. */ }
        catch (RuntimeBinderException) { /* Shell automation may be unavailable. */ }
        finally
        {
            if (windows != null) Marshal.ReleaseComObject(windows);
            if (shell != null) Marshal.ReleaseComObject(shell);
        }
    }

    private static void ActivateFromForegroundThread(IntPtr target, IntPtr foreground, uint foregroundThread)
    {
        var caller = GetCurrentThreadId();
        if (foregroundThread == 0 || foregroundThread == caller ||
            IsHungAppWindow(foreground) || IsHungAppWindow(target))
            return;

        Message message;
        PeekMessage(out message, IntPtr.Zero, 0, 0, 0); // Give this worker an input queue.
        if (!AttachThreadInput(caller, foregroundThread, true))
            return;
        try { BringWindowToTop(target); SetForegroundWindow(target); }
        finally { AttachThreadInput(caller, foregroundThread, false); }
    }

    private static IntPtr FindFolderWindow(dynamic windows, string folder)
    {
        int count = windows.Count;
        var foreground = GetForegroundWindow();
        var target = IntPtr.Zero;
        for (int i = count - 1; i >= 0; i--)
        {
            object entry = null;
            try
            {
                entry = windows.Item(i);
                if (entry == null)
                    continue;
                dynamic window = entry;
                if (SameFolder((string)window.LocationURL, folder) || SameFolder(ReadFolderPath(window), folder))
                {
                    var handle = GetAncestor(new IntPtr((long)window.HWND), 2); // GA_ROOT
                    if (handle == foreground)
                        return handle;
                    if (target == IntPtr.Zero)
                        target = handle;
                }
            }
            catch (COMException) { /* Explorer can close a window during enumeration. */ }
            catch (RuntimeBinderException) { /* Ignore non-folder Shell windows. */ }
            finally { if (entry != null) Marshal.ReleaseComObject(entry); }
        }
        return target;
    }

    private static bool SameFolder(string location, string folder)
    {
        if (String.IsNullOrEmpty(location))
            return false;
        Uri uri;
        if (Uri.TryCreate(location, UriKind.Absolute, out uri) && uri.IsFile)
            location = uri.LocalPath;
        return String.Equals(location.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    private static string ReadFolderPath(dynamic window)
    {
        object document = null, folder = null, item = null;
        try
        {
            document = window.Document;
            folder = ((dynamic)document).Folder;
            item = ((dynamic)folder).Self;
            return (string)((dynamic)item).Path;
        }
        finally
        {
            if (item != null) Marshal.ReleaseComObject(item);
            if (folder != null) Marshal.ReleaseComObject(folder);
            if (document != null) Marshal.ReleaseComObject(document);
        }
    }

    private static void AllowForeground(IntPtr window)
    {
        uint process;
        if (window != IntPtr.Zero && GetWindowThreadProcessId(window, out process) != 0)
            AllowSetForegroundWindow(process);
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr item, uint attributes, IntPtr result);
    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr item, uint count, IntPtr children, uint flags);
    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint process);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")]
    private static extern bool IsHungAppWindow(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out Message message, IntPtr window, uint min, uint max, uint remove);
    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint caller, uint target, bool attach);
    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr window);
}
