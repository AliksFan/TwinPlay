using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Input;

namespace TwinPlay
{
    internal enum PlayerShortcut
    {
        ShortNext, PlayPause, SeekBack, SeekForward, SkipIntro, Fullscreen,
        PreviousEpisode, NextEpisode, Mute, VolumeDown, VolumeUp, Chat
    }

    internal sealed class PlayerShortcutPreferences
    {
        internal sealed class Command
        {
            public readonly PlayerShortcut Action;
            public readonly string Label, Group;
            public readonly Key First, Second;

            public Command(PlayerShortcut action, string label, string group, Key first = Key.None, Key second = Key.None)
            {
                Action = action;
                Label = label;
                Group = group;
                First = first;
                Second = second;
            }
        }

        public static readonly Command[] Commands =
        {
            new Command(PlayerShortcut.ShortNext, "短视频下一条", "短视频", Key.Down, Key.PageDown),
            new Command(PlayerShortcut.PlayPause, "播放 / 暂停", "播放", Key.Space),
            new Command(PlayerShortcut.SeekBack, "后退 5 秒", "播放", Key.Left),
            new Command(PlayerShortcut.SeekForward, "前进 5 秒", "播放", Key.Right),
            new Command(PlayerShortcut.SkipIntro, "跳过片头", "播放", Key.O),
            new Command(PlayerShortcut.Fullscreen, "切换全屏", "播放", Key.F),
            new Command(PlayerShortcut.PreviousEpisode, "上一集", "分集"),
            new Command(PlayerShortcut.NextEpisode, "下一集", "分集"),
            new Command(PlayerShortcut.Mute, "静音切换", "声音"),
            new Command(PlayerShortcut.VolumeDown, "降低音量", "声音"),
            new Command(PlayerShortcut.VolumeUp, "提高音量", "声音"),
            new Command(PlayerShortcut.Chat, "打开聊天", "房间", Key.Enter)
        };

        private readonly string path;
        private Key[,] bindings;

        public PlayerShortcutPreferences()
        {
            var directory = Environment.GetEnvironmentVariable("TWINPLAY_SHORTCUT_DATA");
            if (string.IsNullOrWhiteSpace(directory))
                directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinPlay");
            path = Path.Combine(directory, "player-shortcuts.txt");
            try { bindings = Read(); }
            catch (IOException) { bindings = Defaults(); }
            catch (UnauthorizedAccessException) { bindings = Defaults(); }
        }

        public Key Get(PlayerShortcut action, int slot) { return bindings[(int)action, slot]; }

        public Command Find(Key key)
        {
            return key == Key.None ? null : Commands.FirstOrDefault(command =>
                Get(command.Action, 0) == key || Get(command.Action, 1) == key);
        }

        public bool TrySet(PlayerShortcut action, int slot, Key key, out string error)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                // Serialize edits by isolated app instances sharing the same settings directory.
                using (File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    var latest = Read();
                    var conflict = key == Key.None ? null : Commands.FirstOrDefault(command =>
                        (command.Action != action || slot != 0) && latest[(int)command.Action, 0] == key ||
                        (command.Action != action || slot != 1) && latest[(int)command.Action, 1] == key);
                    if (conflict != null)
                    {
                        error = DisplayKey(key) + " 已用于「" + conflict.Label + "」，请换一个键。";
                        return false;
                    }
                    latest[(int)action, slot] = key;
                    File.WriteAllLines(temporary, Commands.Select(command => command.Action + "=" +
                        latest[(int)command.Action, 0] + "," + latest[(int)command.Action, 1]));
                    if (File.Exists(path))
                        File.Replace(temporary, path, null);
                    else
                        File.Move(temporary, path);
                    bindings = latest;
                }
                error = null;
                return true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            error = "无法保存快捷键，请重试。";
            return false;
        }

        private Key[,] Read()
        {
            var result = Defaults();
            string[] lines;
            try { lines = File.ReadAllLines(path); }
            catch (FileNotFoundException) { return result; }
            catch (DirectoryNotFoundException) { return result; }
            foreach (var line in lines)
            {
                int separator = line.IndexOf('=');
                if (separator < 1)
                    continue;
                PlayerShortcut action;
                if (!Enum.TryParse(line.Substring(0, separator), out action) || !Enum.IsDefined(typeof(PlayerShortcut), action))
                    continue;
                string[] pair = line.Substring(separator + 1).Split(',');
                Key first, second;
                if (pair.Length == 2 && TryParseKey(pair[0], out first) && TryParseKey(pair[1], out second))
                {
                    result[(int)action, 0] = first;
                    result[(int)action, 1] = second;
                }
            }
            var used = new HashSet<Key>();
            foreach (var command in Commands)
                for (int slot = 0; slot < 2; slot++)
                {
                    var key = result[(int)command.Action, slot];
                    if (key != Key.None && !used.Add(key))
                        result[(int)command.Action, slot] = Key.None;
                }
            return result;
        }

        private static Key[,] Defaults()
        {
            var result = new Key[Commands.Length, 2];
            foreach (var command in Commands)
            {
                result[(int)command.Action, 0] = command.First;
                result[(int)command.Action, 1] = command.Second;
            }
            return result;
        }

        private static bool TryParseKey(string text, out Key key)
        {
            return Enum.TryParse(text, out key) && (key == Key.None || IsBindable(key));
        }

        public static bool IsBindable(Key key)
        {
            return key >= Key.A && key <= Key.Z || key >= Key.D0 && key <= Key.D9 ||
                key >= Key.NumPad0 && key <= Key.Divide || key >= Key.F1 && key <= Key.F24 ||
                key >= Key.PageUp && key <= Key.Down || key >= Key.Oem1 && key <= Key.Oem3 ||
                key >= Key.Oem4 && key <= Key.Oem8 || key == Key.Oem102 ||
                key == Key.Space || key == Key.Enter || key == Key.Insert || key == Key.Back;
        }

        public static string DisplayKey(Key key)
        {
            switch (key)
            {
                case Key.None: return "未绑定";
                case Key.Space: return "空格";
                case Key.Enter: return "Enter";
                case Key.Back: return "退格";
                case Key.PageDown: return "PageDown";
                case Key.PageUp: return "PageUp";
                case Key.Down: return "↓";
                case Key.Up: return "↑";
                case Key.Left: return "←";
                case Key.Right: return "→";
            }
            if (key >= Key.D0 && key <= Key.D9)
                return ((int)(key - Key.D0)).ToString();
            return new KeyConverter().ConvertToString(key);
        }
    }
}
