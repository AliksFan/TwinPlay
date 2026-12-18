using System;
using System.Diagnostics;
using System.IO;
using LibVLCSharp.Shared;
using Microsoft.Win32;

namespace TwinPlay
{
    internal static class VlcRuntime
    {
        public const string MissingMessage = "未找到 VLC 3 x64。请安装 64 位 VLC，或在 TwinPlay 目录旁放置 VLC 运行时。";

        public static bool IsMp4Family(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".mp4":
                case ".m4v":
                case ".mov":
                    return true;
                default:
                    return false;
            }
        }

        public static LibVLC Open()
        {
            var lookup = Stopwatch.StartNew();
            RoomLog.Write("VLC_LOOKUP_START");
            var directory = FindRuntime();
            RoomLog.Write("VLC_LOOKUP_READY elapsedMs=" + lookup.ElapsedMilliseconds);
            return OpenFrom(directory);
        }

        private static string FindRuntime()
        {
            var explicitDirectory = Environment.GetEnvironmentVariable("TWINPLAY_VLC_HOME");
            if (!string.IsNullOrWhiteSpace(explicitDirectory))
            {
                if (!HasRuntime(explicitDirectory))
                    throw new DirectoryNotFoundException(MissingMessage);
                return explicitDirectory;
            }

            var bundled = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "libvlc", "win-x64");
            if (HasRuntime(bundled))
                return bundled;

            var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VideoLAN", "VLC");
            if (HasRuntime(installed))
                return installed;

            var registered = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\VideoLAN\VLC", "InstallDir", null) as string ??
                             Registry.GetValue(@"HKEY_CURRENT_USER\SOFTWARE\VideoLAN\VLC", "InstallDir", null) as string;
            if (HasRuntime(registered))
                return registered;

            throw new DirectoryNotFoundException(MissingMessage);
        }

        private static LibVLC OpenFrom(string directory)
        {
            var elapsed = Stopwatch.StartNew();
            RoomLog.Write("VLC_CORE_START");
            Core.Initialize(Path.GetFullPath(directory));
            RoomLog.Write("VLC_CORE_READY elapsedMs=" + elapsed.ElapsedMilliseconds);
            elapsed.Restart();
            RoomLog.Write("VLC_INSTANCE_START");
            var engine = new LibVLC("--no-video-title-show", "--no-osd", "--no-metadata-network-access", "--no-snapshot-preview");
            RoomLog.Write("VLC_INSTANCE_READY elapsedMs=" + elapsed.ElapsedMilliseconds);
            RoomLog.Write("PLAYER_ENGINE VLC " + engine.Version);
            return engine;
        }

        private static bool HasRuntime(string directory)
        {
            return !string.IsNullOrEmpty(directory) && File.Exists(Path.Combine(directory, "libvlc.dll")) &&
                   File.Exists(Path.Combine(directory, "libvlccore.dll")) &&
                   Directory.Exists(Path.Combine(directory, "plugins"));
        }
    }
}
