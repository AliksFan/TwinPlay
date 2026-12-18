using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TwinPlay
{
    internal enum ShortSource
    {
        BilibiliRecommended, DouyinRecommended, DouyinFollowing, DouyinNearby, DouyinFeatured
    }

    internal sealed class ShortSourcePreferences
    {
        private readonly string path;
        private readonly List<ShortSource> selected = new List<ShortSource>();
        private ShortSource? next;

        public ShortSourcePreferences()
        {
            var directory = Environment.GetEnvironmentVariable("TWINPLAY_SHORT_DATA");
            if (string.IsNullOrWhiteSpace(directory))
                directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinPlay");
            path = Path.Combine(directory, "short-sources.txt");
            try
            {
                var lines = File.ReadAllLines(path);
                ShortSource source;
                foreach (var line in lines.Skip(1))
                    if (TryParse(line, out source) && !selected.Contains(source))
                        selected.Add(source);
                if (lines.Length > 0 && TryParse(lines[0], out source) && selected.Contains(source))
                    next = source;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static bool TryParse(string text, out ShortSource source)
        {
            return Enum.TryParse(text, out source) && Enum.IsDefined(typeof(ShortSource), source) &&
                source.ToString() == text;
        }

        public bool Contains(ShortSource source) { return selected.Contains(source); }

        public static ShortPlatform? RequiredAccount(ShortSource source)
        {
            switch (source)
            {
                case ShortSource.BilibiliRecommended: return ShortPlatform.Bilibili;
                case ShortSource.DouyinRecommended:
                case ShortSource.DouyinFollowing: return ShortPlatform.Douyin;
                default: return null;
            }
        }

        public bool ClearRestricted(ShortPlatform platform)
        {
            if (!selected.Any(source => RequiredAccount(source) == platform))
                return true;
            if (next.HasValue && RequiredAccount(next.Value) == platform)
                next = Rotation().Where(source => RequiredAccount(source) != platform)
                    .Select(source => (ShortSource?)source).FirstOrDefault();
            selected.RemoveAll(source => RequiredAccount(source) == platform);
            return Save();
        }

        public bool Set(ShortSource source, bool enabled)
        {
            if (enabled && !selected.Contains(source))
                selected.Add(source);
            else if (!enabled && selected.Remove(source) && next == source)
                next = null;
            return Save();
        }

        public ShortSource[] Rotation()
        {
            int start = next.HasValue ? selected.IndexOf(next.Value) : 0;
            start = Math.Max(start, 0);
            return selected.Skip(start).Concat(selected.Take(start)).ToArray();
        }

        public bool AdvanceAfter(ShortSource source)
        {
            int index = selected.IndexOf(source);
            if (index < 0)
                return true;
            next = selected[(index + 1) % selected.Count];
            return Save();
        }

        private bool Save()
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllLines(temporary, new[] { next.HasValue ? next.Value.ToString() : "" }
                    .Concat(selected.Select(source => source.ToString())));
                if (File.Exists(path))
                    File.Replace(temporary, path, null);
                else
                    File.Move(temporary, path);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            finally
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
