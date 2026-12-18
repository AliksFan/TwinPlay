using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace TwinPlay
{
    internal sealed class EpisodeLibrary
    {
        internal const int HistoryLimit = 10;
        private const int FormatVersion = 1;
        private readonly string path;
        private readonly string mutexName;

        internal sealed class Slot
        {
            public string FilePath { get; set; }
            public bool LocalPlaceholder { get; set; }
            public string Bvid { get; set; }
            public int Part { get; set; }
            public long Cid { get; set; }
            public string Title { get; set; }
            public string ShowTitle { get; set; }
            public long EpisodeId { get; set; }
            public long SeasonId { get; set; }

            internal static Slot FromSource(EpisodeSource source)
            {
                if (source == null)
                    return null;
                return new Slot
                {
                    FilePath = source.FilePath, LocalPlaceholder = source.IsLocalPlaceholder, Bvid = source.Bvid, Part = source.Part, Cid = source.Cid,
                    Title = source.Title, ShowTitle = source.ShowTitle,
                    EpisodeId = source.EpisodeId, SeasonId = source.SeasonId
                };
            }

            internal EpisodeSource ToSource()
            {
                if (Part < 0 || Part > EpisodePlaylist.MaxSlots || Cid < 0 || EpisodeId < 0 || SeasonId < 0 ||
                    (Bvid != null && !EpisodeSource.IsBvid(Bvid)))
                    throw new InvalidDataException("Invalid playlist source.");
                if (LocalPlaceholder)
                {
                    if (FilePath != null || Bvid != null || EpisodeId != 0 || SeasonId != 0 || Part != 0 || Cid != 0)
                        throw new InvalidDataException("Invalid local placeholder.");
                    return new EpisodeSource((string)null);
                }
                if (FilePath != null)
                {
                    if (Bvid != null || EpisodeId != 0 || SeasonId != 0 || Part != 0 || Cid != 0 ||
                        !Path.IsPathRooted(FilePath) || FilePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                        throw new InvalidDataException("Invalid playlist path.");
                    return new EpisodeSource(FilePath);
                }
                if (EpisodeId > 0 || SeasonId > 0)
                    return new EpisodeSource(EpisodeId, SeasonId, Bvid, Part, Cid, Title, ShowTitle);
                if (Bvid != null && Part > 0)
                    return new EpisodeSource(Bvid, Part, Cid, Title, ShowTitle);
                throw new InvalidDataException("Missing playlist source identity.");
            }

            internal bool HasSameIdentity(Slot other)
            {
                if (LocalPlaceholder || other.LocalPlaceholder)
                    return LocalPlaceholder == other.LocalPlaceholder;
                if (FilePath != null || other.FilePath != null)
                    return string.Equals(FilePath, other.FilePath, StringComparison.OrdinalIgnoreCase);
                if (EpisodeId != 0 || other.EpisodeId != 0)
                    return EpisodeId == other.EpisodeId;
                if (SeasonId != 0 || other.SeasonId != 0)
                    return SeasonId == other.SeasonId;
                return Bvid == other.Bvid && Part == other.Part;
            }
        }

        internal sealed class Snapshot
        {
            public DateTime SavedUtc { get; set; }
            public Slot[] Slots { get; set; }

            internal static Snapshot Capture(IEnumerable<EpisodeSource> sources)
            {
                return new Snapshot { SavedUtc = DateTime.UtcNow, Slots = sources.Select(Slot.FromSource).ToArray() };
            }

            internal EpisodeSource[] ToSources()
            {
                if (Slots == null || Slots.Length > EpisodePlaylist.MaxSlots)
                    throw new InvalidDataException("Invalid playlist size.");
                return Slots.Select(slot => slot == null ? null : slot.ToSource()).ToArray();
            }

            internal bool HasSameSources(Snapshot other)
            {
                return Slots.Length == other.Slots.Length && Slots.Zip(other.Slots, (left, right) =>
                    left == null || right == null ? left == right : left.HasSameIdentity(right)).All(equal => equal);
            }
        }

        internal sealed class SoloResume
        {
            public int Slot { get; set; }
            public double Position { get; set; }
            public Slot Source { get; set; }
        }

        private sealed class Profile
        {
            public int Version { get; set; }
            public Snapshot Current { get; set; }
            public List<Snapshot> History { get; set; }
            public SoloResume Resume { get; set; }
        }

        private sealed class Export
        {
            public int Version { get; set; }
            public Snapshot Playlist { get; set; }
        }

        internal EpisodeLibrary() : this(false) { }

        internal EpisodeLibrary(bool cinema)
        {
            var directory = Environment.GetEnvironmentVariable("TWINPLAY_PLAYLIST_DATA");
            if (string.IsNullOrWhiteSpace(directory))
                directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwinPlay");
            path = Path.GetFullPath(Path.Combine(directory, cinema ? "cinema-episode-library.json" : "episode-library.json"));
            using (var hash = SHA256.Create())
                mutexName = "Global\\TwinPlay.EpisodeLibrary." +
                    Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(path.ToUpperInvariant()))).Replace('/', '_');
        }

        internal EpisodeSource[] LoadCurrent()
        {
            return WithProfileLock(() => ReadProfile().Current.ToSources());
        }

        internal IReadOnlyList<Snapshot> LoadHistory()
        {
            return WithProfileLock<IReadOnlyList<Snapshot>>(() => ReadProfile().History);
        }

        internal SoloResume LoadSoloResume(EpisodeSource[] sources)
        {
            var resume = WithProfileLock(() => ReadProfile().Resume);
            if (resume == null || resume.Slot < 1 || resume.Slot > sources.Length || resume.Source == null ||
                sources[resume.Slot - 1] == null || !PlaybackState.IsValidPosition(resume.Position) ||
                !resume.Source.HasSameIdentity(Slot.FromSource(sources[resume.Slot - 1])))
                return null;
            return resume;
        }

        internal void SaveSoloResume(int slot, EpisodeSource source, double position)
        {
            if (source == null || !PlaybackState.IsValidPosition(position))
                return;
            WithProfileLock(() =>
            {
                var profile = ReadProfile();
                var identity = Slot.FromSource(source);
                if (slot >= 1 && slot <= profile.Current.Slots.Length && profile.Current.Slots[slot - 1] != null &&
                    identity.HasSameIdentity(profile.Current.Slots[slot - 1]))
                {
                    profile.Resume = new SoloResume { Slot = slot, Source = identity, Position = position };
                    WriteAtomic(path, profile);
                }
                return profile;
            });
        }

        internal void Save(Snapshot current, Snapshot archive = null, Snapshot expected = null)
        {
            WithProfileLock(() =>
            {
                var profile = ReadProfile();
                if (expected != null && (!profile.Current.HasSameSources(expected) ||
                    profile.Current.SavedUtc.Ticks / TimeSpan.TicksPerMillisecond != expected.SavedUtc.Ticks / TimeSpan.TicksPerMillisecond))
                    throw new InvalidDataException("The local playlist has changed.");
                if (current != null)
                    profile.Current = current;
                if (archive != null)
                {
                    profile.History.RemoveAll(entry => entry.HasSameSources(archive));
                    profile.History.Insert(0, archive);
                    if (profile.History.Count > HistoryLimit)
                        profile.History.RemoveAt(HistoryLimit);
                }
                WriteAtomic(path, profile);
                return profile;
            });
        }

        private T WithProfileLock<T>(Func<T> operation)
        {
            using (var mutex = new Mutex(false, mutexName))
            {
                try
                {
                    if (!mutex.WaitOne(TimeSpan.FromSeconds(3)))
                        throw new IOException("The playlist profile is busy.");
                }
                catch (AbandonedMutexException)
                {
                    // Windows granted the lock. A previous incomplete write only left a temporary file.
                }
                try { return operation(); }
                finally { mutex.ReleaseMutex(); }
            }
        }

        internal EpisodeSource[] OpenFile(string file)
        {
            var export = Read<Export>(file);
            if (export == null || export.Version != FormatVersion || export.Playlist == null)
                throw new InvalidDataException("Invalid playlist file.");
            return export.Playlist.ToSources();
        }

        internal void SaveFile(string file, Snapshot snapshot)
        {
            if (string.Equals(path, Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
                throw new IOException("The export cannot replace the playlist profile.");
            WriteAtomic(file, new Export { Version = FormatVersion, Playlist = snapshot });
        }

        private Profile ReadProfile()
        {
            Profile profile;
            try { profile = Read<Profile>(path); }
            catch (FileNotFoundException) { return EmptyProfile(); }
            catch (DirectoryNotFoundException) { return EmptyProfile(); }
            if (profile == null || profile.Version != FormatVersion || profile.Current == null || profile.History == null ||
                profile.History.Count > HistoryLimit || profile.History.Any(snapshot => snapshot == null))
                throw new InvalidDataException("Invalid playlist profile.");
            profile.Current.ToSources();
            foreach (var snapshot in profile.History)
                snapshot.ToSources();
            return profile;
        }

        private static Profile EmptyProfile()
        {
            return new Profile
            {
                Version = FormatVersion,
                Current = Snapshot.Capture(new EpisodeSource[0]),
                History = new List<Snapshot>()
            };
        }

        private static JavaScriptSerializer Serializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 16 };
        }

        private static T Read<T>(string file)
        {
            // ReplaceFile opens the old name for write and delete before switching it to the complete new file.
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                try { return Serializer().Deserialize<T>(reader.ReadToEnd()); }
                catch (Exception error)
                {
                    if (!(error is ArgumentException || error is InvalidOperationException ||
                        error is FormatException || error is OverflowException))
                        throw;
                    throw new InvalidDataException("Unreadable playlist data.", error);
                }
            }
        }

        private static void WriteAtomic<T>(string file, T data)
        {
            var directory = Path.GetDirectoryName(file);
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, ".twinplaylist-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    writer.Write(Serializer().Serialize(data));
                    writer.Flush();
                    stream.Flush(true);
                }
                if (File.Exists(file))
                    File.Replace(temporary, file, null);
                else
                    File.Move(temporary, file);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
    }
}
