using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace TwinPlay
{
    internal enum GuideTopic { Mode, Invite, Permission, Episodes, Alignment, Chat, ShortSources, ShortNext }

    internal sealed class PlayerGuidePreferences
    {
        private readonly string path;
        private readonly HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        public bool Enabled { get; private set; }

        public PlayerGuidePreferences()
        {
            var directory = Environment.GetEnvironmentVariable("TWINPLAY_GUIDE_DATA");
            if (string.IsNullOrWhiteSpace(directory))
                directory = Environment.GetEnvironmentVariable("TWINPLAY_SHORTCUT_DATA");
            if (string.IsNullOrWhiteSpace(directory))
                directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinPlay");
            path = Path.Combine(directory, "player-guide.txt");
            Enabled = true;
            try { Read(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public bool ShouldShow(GuideTopic topic) { return Enabled && !seen.Contains(topic.ToString()); }

        public bool Complete(GuideTopic topic)
        {
            return !ShouldShow(topic) || Update(null, topic.ToString(), false);
        }

        public bool SetEnabled(bool enabled) { return Update(enabled, null, false); }
        public bool Restart() { return Update(true, null, true); }

        private bool Update(bool? enabled, string completed, bool reset)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using (File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    Read();
                    Apply(enabled, completed, reset);
                    var lines = new[] { Enabled ? "enabled=1" : "enabled=0" };
                    File.WriteAllLines(temporary, lines.Concat(seen.OrderBy(item => item, StringComparer.Ordinal)
                        .Select(item => "seen=" + item)), new UTF8Encoding(false));
                    if (File.Exists(path))
                        File.Replace(temporary, path, null);
                    else
                        File.Move(temporary, path);
                }
                return true;
            }
            catch (IOException) { Apply(enabled, completed, reset); return false; }
            catch (UnauthorizedAccessException) { Apply(enabled, completed, reset); return false; }
            finally
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private void Apply(bool? enabled, string completed, bool reset)
        {
            if (reset)
                seen.Clear();
            if (completed != null)
                seen.Add(completed);
            if (enabled.HasValue)
                Enabled = enabled.Value;
        }

        private void Read()
        {
            var lines = File.Exists(path) ? File.ReadAllLines(path) : new string[0];
            Enabled = true;
            seen.Clear();
            foreach (string line in lines)
            {
                if (line == "enabled=0")
                    Enabled = false;
                else if (line == "enabled=1")
                    Enabled = true;
                else if (line.StartsWith("seen=", StringComparison.Ordinal) && line.Length > 5)
                    seen.Add(line.Substring(5));
            }
        }
    }
}
