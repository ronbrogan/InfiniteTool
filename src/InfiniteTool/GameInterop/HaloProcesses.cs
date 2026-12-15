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
        /// <summary>The image path could not be read, so the process is left alone.</summary>
        Unknown,

        /// <summary>The campaign, which current builds run as their own executable under subgames\.</summary>
        Campaign,

        /// <summary>A build from before Easy Anti-Cheat was added (single HaloInfinite.exe, no EasyAntiCheat folder).</summary>
        Legacy,

        /// <summary>The Easy Anti-Cheat bootstrapper, which is also named HaloInfinite.exe.</summary>
        AntiCheatLauncher,

        /// <summary>The main game (multiplayer, Forge, custom games), which runs under Easy Anti-Cheat.</summary>
        AntiCheatProtected,
    }

    public sealed record HaloProcessInfo(Process Process, string? ImagePath, HaloProcessKind Kind)
    {
        /// <summary>Only processes that are not protected by Easy Anti-Cheat are ever opened.</summary>
        public bool CanAttach => Kind == HaloProcessKind.Campaign || Kind == HaloProcessKind.Legacy;
    }

    /// <summary>
    /// Finds running Halo Infinite processes and works out which one the tool may attach to.
    ///
    /// Current Steam builds run up to three processes that are all named HaloInfinite.exe:
    ///   &lt;root&gt;\HaloInfinite.exe                         Easy Anti-Cheat bootstrapper
    ///   &lt;root&gt;\game\HaloInfinite.exe                    main game, protected by Easy Anti-Cheat
    ///   &lt;root&gt;\subgames\CampaignS1\HaloInfinite.exe     campaign (no Easy Anti-Cheat)
    /// Only the campaign (or an old single-exe build) is attached to. The others are identified from
    /// their image path alone, which needs only PROCESS_QUERY_LIMITED_INFORMATION, so the tool never
    /// asks them for read access, let alone injects into them.
    /// </summary>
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

        /// <summary>The process to attach to: prefer the campaign, then the newest.</summary>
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

            // The bootstrapper sits next to the EasyAntiCheat folder.
            if (Directory.Exists(Path.Combine(dir, EacFolderName)))
                return HaloProcessKind.AntiCheatLauncher;

            // The protected game ships the EOS SDK (which carries the anti-cheat client) and is the
            // executable named in EasyAntiCheat\Settings.json.
            if (File.Exists(Path.Combine(dir, EosSdkFileName)) || IsEacTarget(fullPath))
                return HaloProcessKind.AntiCheatProtected;

            var parentName = Path.GetFileName(Path.GetDirectoryName(dir));
            if (string.Equals(parentName, "subgames", StringComparison.OrdinalIgnoreCase))
                return HaloProcessKind.Campaign;

            return HaloProcessKind.Legacy;
        }

        /// <summary>True if an EasyAntiCheat\Settings.json up to two folders above names this executable.</summary>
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
                    // Settings.json isn't strict JSON (it contains "game\HaloInfinite.exe" with a bare
                    // backslash), so pull the value out with a regex instead of a JSON parser.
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
