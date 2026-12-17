using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace InfiniteTool.GameInterop
{
    public enum HaloProcessKind
    {
        Unknown,
        Campaign,

        // pre-EAC single exe builds
        Legacy,

        AntiCheatLauncher,
        AntiCheatProtected,
    }

    public sealed record HaloProcessInfo(Process Process, string? ImagePath, HaloProcessKind Kind)
    {
        // never touch anything EAC protected
        public bool CanAttach => Kind == HaloProcessKind.Campaign || Kind == HaloProcessKind.Legacy;
    }

    // steam builds run the EAC launcher, the main game and the campaign all as HaloInfinite.exe.
    // the others are only ever identified by their image path, we never open them
    public static class HaloProcesses
    {
        public const string ProcessName = "HaloInfinite";

        private const string EacFolderName = "EasyAntiCheat";
        private const string EosSdkFileName = "EOSSDK-Win64-Shipping.dll";

        public static List<HaloProcessInfo> Find()
        {
            var found = new List<HaloProcessInfo>();
            foreach (var process in Process.GetProcessesByName(ProcessName))
            {
                var path = QueryImagePath(process.Id);
                found.Add(new HaloProcessInfo(process, path, Classify(path)));
            }
            return found;
        }

        public static HaloProcessInfo? FindAttachable()
        {
            return Find()
                .Where(p => p.CanAttach)
                .OrderByDescending(p => p.Kind == HaloProcessKind.Campaign)
                .ThenByDescending(p => SafeStartTime(p.Process))
                .FirstOrDefault();
        }

        public static HaloProcessKind Classify(string? imagePath)
        {
            if (string.IsNullOrEmpty(imagePath))
                return HaloProcessKind.Unknown;

            var fullPath = Path.GetFullPath(imagePath);
            var dir = Path.GetDirectoryName(fullPath);
            if (dir == null)
                return HaloProcessKind.Unknown;

            if (Directory.Exists(Path.Combine(dir, EacFolderName)))
                return HaloProcessKind.AntiCheatLauncher;

            if (File.Exists(Path.Combine(dir, EosSdkFileName)) || IsEacTarget(fullPath))
                return HaloProcessKind.AntiCheatProtected;

            var parentName = Path.GetFileName(Path.GetDirectoryName(dir));
            if (string.Equals(parentName, "subgames", StringComparison.OrdinalIgnoreCase))
                return HaloProcessKind.Campaign;

            return HaloProcessKind.Legacy;
        }

        private static bool IsEacTarget(string fullPath)
        {
            var root = Directory.GetParent(fullPath);
            for (var depth = 0; depth < 3 && root != null; depth++, root = root.Parent)
            {
                var settings = Path.Combine(root.FullName, EacFolderName, "Settings.json");
                if (!File.Exists(settings))
                    continue;

                try
                {
                    // not valid json (bare backslash in the path), so just regex it
                    var m = Regex.Match(File.ReadAllText(settings), "\"executable\"\\s*:\\s*\"([^\"]+)\"");
                    if (m.Success)
                    {
                        var target = Path.GetFullPath(Path.Combine(root.FullName, m.Groups[1].Value.Replace("\\\\", "\\")));
                        if (string.Equals(target, fullPath, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    Debug.WriteLine($"[HaloProcesses] Couldn't read {settings}: {ex.Message}");
                }
            }
            return false;
        }

        private static DateTime SafeStartTime(Process process)
        {
            try { return process.StartTime; }
            catch { return DateTime.MinValue; }
        }

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder exeName, ref int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        private static string? QueryImagePath(int processId)
        {
            var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (handle == IntPtr.Zero)
                return null;

            try
            {
                var buffer = new StringBuilder(1024);
                var size = buffer.Capacity;
                return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString(0, size) : null;
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }
}
