using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Markup;

namespace TwinPlay
{
    internal static class PlaylistLibraryTest
    {
        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                if (args[0] == "--writer")
                {
                    WriteRepeatedly(args[1]);
                    return 0;
                }

                Environment.SetEnvironmentVariable("TWINPLAY_PLAYLIST_DATA", Path.Combine(args[0], "profile"));
                Environment.SetEnvironmentVariable("TWINPLAY_LOG_DIR", Path.Combine(args[0], "logs"));
                Storage(args[0]);
                Ordering();
                JoinedReplacement();
                ConcurrentWriters(args[0]);
                Console.WriteLine("All playlist library checks passed.");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
        }

        private static void Check(bool condition, string description)
        {
            if (!condition)
                throw new InvalidOperationException(description);
            Console.WriteLine("PASS " + description);
        }

        private static EpisodeSource Local(string name)
        {
            return new EpisodeSource(Path.Combine(Path.GetTempPath(), "TwinPlay-28-fixtures", name));
        }

        private static EpisodeLibrary.Snapshot Capture(params EpisodeSource[] sources)
        {
            return EpisodeLibrary.Snapshot.Capture(sources);
        }

        private static EpisodeSource Web(int part)
        {
            return new EpisodeSource("BV1Kb411W75N", part, 12345 + part, "Part " + part, "Collection");
        }

        private static EpisodeSource Bangumi(int part, long season = 77)
        {
            return new EpisodeSource(100 + part, season, "BV1Kb411W75N", part, 300 + part, "正片 " + part, "作品");
        }

        private static void Storage(string directory)
        {
            var library = new EpisodeLibrary();
            Check(library.LoadCurrent().Length == 0, "new profile starts as zero slots");
            var missing = Local("不存在 [03].mp4");
            var saved = Capture(missing, Web(3), Bangumi(5), null, null);
            library.Save(saved);
            var restored = new EpisodeLibrary().LoadCurrent();
            Check(restored.Length == 5 && restored[3] == null && restored[4] == null && !restored[0].IsAvailable &&
                restored[0].FilePath == missing.FilePath, "new library reopens unavailable absolute path and two trailing slots");
            Check(restored[1].Bvid == "BV1Kb411W75N" && restored[1].Part == 3 && restored[1].Cid == 12348 &&
                restored[1].Title == "Part 3" && restored[1].ShowTitle == "Collection",
                "BV part and display metadata round trip");
            Check(restored[2].EpisodeId == 105 && restored[2].SeasonId == 77 && restored[2].Part == 5 &&
                restored[2].Cid == 305 && restored[2].Title == "正片 5" && restored[2].ShowTitle == "作品",
                "official episode ID, season, order and metadata round trip");
            Check(library.LoadHistory().Count == 0, "current-only save leaves history unchanged");

            var external = Path.Combine(directory, "example.twinplaylist");
            library.SaveFile(external, Capture(Web(1)));
            library.SaveFile(external, saved);
            Check(saved.HasSameSources(Capture(library.OpenFile(external))), "export and atomic overwrite reopen with full slot layout");
            Check(saved.HasSameSources(Capture(library.LoadCurrent())), "export does not modify current table");
            library.Save(null, saved);
            library.Save(null, Capture(missing, new EpisodeSource("BV1Kb411W75N", 3, 0, "renamed"), Bangumi(5), null, null));
            Check(library.LoadHistory().Count == 1, "identical table layouts deduplicate despite refreshed titles");
            library.Save(null, Capture(missing, Web(3), Bangumi(5), null));
            Check(library.LoadHistory().Count == 2, "a trailing slot distinguishes two history tables");
            for (int index = 1; index <= 12; index++)
                library.Save(null, Capture(Web(index)));
            var history = library.LoadHistory();
            Check(history.Count == 10 && history.First().Slots[0].Part == 12 && history.Last().Slots[0].Part == 3,
                "recent history caps at ten distinct newest tables");
            var invalid = Path.Combine(directory, "malformed.twinplaylist");
            File.WriteAllText(invalid, "{");
            bool refused = false;
            try { library.OpenFile(invalid); }
            catch (InvalidDataException) { refused = true; }
            Check(refused && saved.HasSameSources(Capture(library.LoadCurrent())), "invalid portable file leaves current table intact");

            var cinema = new EpisodeLibrary(true);
            var cinemaSaved = Capture(new EpisodeSource((string)null), null, Bangumi(5), null, null);
            cinema.SaveFile(external, cinemaSaved);
            cinema.Save(null, cinemaSaved);
            var cinemaOpened = cinema.OpenFile(external);
            Check(cinemaOpened.Length == 5 && cinemaOpened[0].IsLocalPlaceholder && cinemaOpened[0].FilePath == null &&
                cinemaOpened[1] == null && cinemaOpened[4] == null && cinemaOpened[2].SeasonId == 77,
                "shared export and reopen preserve unbound local entries, season ID and trailing slots");
            Check(cinema.LoadHistory().Count == 1 && cinema.LoadHistory()[0].HasSameSources(cinemaSaved) &&
                saved.HasSameSources(Capture(library.LoadCurrent())) && library.LoadHistory().Count == 10,
                "cinema history round trips without changing the personal library");
        }

        private static void Ordering()
        {
            var firstWork3 = Local("北极第二季 S02E03 1080p x265.mp4");
            var firstWork1 = Local("北极第二季 S02E01.mp4");
            var firstWorkExtra = Local("北极第二季 S02 花絮.mp4");
            var regular3 = Web(3);
            var regular1 = Web(1);
            var regularDuplicate = Web(1);
            var unknown1 = Local("Other 1080p x265 [2024].mp4");
            var unknown2 = Local("Other [2160p] [x265] 1998.mp4");
            var local2 = Local("南岸第02集.mp4");
            var local1 = Local("南岸 [01].mkv");
            var localExtra = Local("南岸 第02集 花絮.mp4");
            var season3 = Bangumi(3);
            var season1 = Bangumi(1);
            var separateSeason1 = Bangumi(1, 88);
            var unknownSeason = new EpisodeSource(750, 0, part: 2);
            var noGroupFolder = Local("S01E01.mp4");
            List<EpisodeSource> result;
            Check(EpisodeOrdering.TryOrder(new[] {
                firstWork3, regular3, unknown1, local2, season3, unknownSeason, firstWorkExtra, localExtra,
                regular1, regularDuplicate, firstWork1, unknown2, season1, local1, separateSeason1, noGroupFolder, null
            }, out result) && result.SequenceEqual(new[] {
                firstWork1, null, firstWork3, firstWorkExtra, regular1, null, regular3, regularDuplicate,
                local1, local2, localExtra, season1, null, season3, separateSeason1, noGroupFolder,
                unknown1, unknownSeason, unknown2
            }), "mixed media group by first appearance, use their own ordinals and keep extras and unknowns");
            Check(EpisodeOrdering.TryOrder(new[] { local2, null, null, null }, out result) &&
                result.SequenceEqual(new[] { null, local2, null, null }), "existing gaps can fill missing episodes and retain spare tail gaps");
            var limit = new[] { Local("Limit S01E4096.mp4"), unknown1 };
            Check(!EpisodeOrdering.TryOrder(limit, out result) && result == null && limit[1] == unknown1,
                "overflow refuses the proposed sort without changing the input");
        }

        private static void JoinedReplacement()
        {
            var library = new EpisodeLibrary();
            var stale = Local("以前的本地路径.mp4");
            var original = Capture(stale, Web(1), Bangumi(2), null, Web(2), null, null);
            library.Save(original);
            new Application();
            Window window;
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("TwinPlay.MainWindow.xaml"))
                window = (Window)XamlReader.Load(stream);
            int published = 0;
            var panel = new EpisodePanel(window, null, (playlist, reopen) => published++, (message, error) => { });
            Check(panel.Playlist.Length == 7 && panel.SourceAt(1).FilePath == stale.FilePath, "real episode panel restores previous current at startup");
            var clip = Path.GetTempFileName();
            try
            {
                panel.ApplyJoinedPlaylist(EpisodePlaylist.FromSources(new[] { new EpisodeSource(clip), Web(3), Bangumi(2), null, null }));
                Check(panel.Playlist.Length == 5 && panel.SourceAt(1) == null && panel.SourceAt(2).Part == 3 &&
                    panel.SourceAt(3).EpisodeId == 102 && panel.SourceAt(4) == null && panel.SourceAt(5) == null &&
                    panel.SourceAt(6) == null, "joined mixed table strips local path and removes old tail while preserving incoming gaps");
                Check(original.HasSameSources(library.LoadHistory().First()) && library.LoadCurrent().Length == 5,
                    "joined replacement atomically records old whole table and new current");
                panel.ApplyJoinedPlaylist(EpisodePlaylist.FromSources(new[] { new EpisodeSource(clip), null }));
                Check(panel.Playlist.Length == 2 && panel.SourceAt(1) == null && library.LoadCurrent().All(source => source == null),
                    "joined pure-local redacted table survives as empty slots");
                panel.ApplyJoinedPlaylist(EpisodePlaylist.FromSources(new EpisodeSource[3]));
                Check(panel.Playlist.Length == 3 && library.LoadCurrent().Length == 3, "joined all-empty table keeps exact extent");
                panel.ApplyJoinedPlaylist(EpisodePlaylist.FromSources(new EpisodeSource[0]));
                Check(panel.Playlist.Length == 0 && library.LoadCurrent().Length == 0 && published == 0,
                    "joined zero-slot table replaces old table without firing regular edit callback");
                panel.UseSharedPlaylist(EpisodePlaylist.FromSources(new[] { Web(2), null }));
                Check(panel.Playlist.Length == 2 && published == 1 && library.LoadCurrent()[0].Part == 2,
                    "legacy manual copy still publishes through the regular edit callback");
            }
            finally
            {
                File.Delete(clip);
                window.Close();
            }
        }

        private static void WriteRepeatedly(string role)
        {
            var library = new EpisodeLibrary();
            var archive = Capture(Local("archive-" + role + ".mp4"));
            for (int index = 0; index < 16; index++)
            {
                var slots = new EpisodeSource[1024];
                slots[0] = Local(role + index + ".mp4");
                slots[slots.Length - 1] = Web(index + 1);
                library.Save(Capture(slots), archive);
            }
        }

        private static void ConcurrentWriters(string directory)
        {
            Environment.SetEnvironmentVariable("TWINPLAY_PLAYLIST_DATA", Path.Combine(directory, "parallel-profile"));
            var library = new EpisodeLibrary();
            var executable = Assembly.GetExecutingAssembly().Location;
            using (var first = Process.Start(new ProcessStartInfo(executable, "--writer first") { UseShellExecute = false, CreateNoWindow = true }))
            using (var second = Process.Start(new ProcessStartInfo(executable, "--writer second") { UseShellExecute = false, CreateNoWindow = true }))
            {
                int reads = 0;
                try
                {
                    while (!first.WaitForExit(10) || !second.WaitForExit(10))
                    {
                        var current = library.LoadCurrent();
                        if (current.Length != 0 && (current.Length != 1024 || current[0] == null || current[1023] == null))
                            throw new InvalidOperationException("A reader observed a partial concurrent write.");
                        if (++reads > 1000)
                            throw new TimeoutException("Playlist test writers did not exit.");
                    }
                    Check(reads > 0 && first.ExitCode == 0 && second.ExitCode == 0, "two writer processes complete while current is repeatedly read");
                }
                finally
                {
                    if (!first.HasExited) first.Kill();
                    if (!second.HasExited) second.Kill();
                }
            }
            Check(library.LoadCurrent()[1023].Part == 16 && library.LoadHistory().Count == 2,
                "last complete write and both process histories survive");
            Check(!Directory.EnumerateFiles(Path.Combine(directory, "parallel-profile"), "*.tmp").Any(),
                "atomic writes leave no temp files after clean completion");
        }
    }
}
