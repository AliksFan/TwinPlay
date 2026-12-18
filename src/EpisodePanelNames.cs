using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Threading;

namespace TwinPlay
{
    internal sealed partial class EpisodePanel
    {
        private readonly Dictionary<string, BilibiliSample> cinemaNames = new Dictionary<string, BilibiliSample>(StringComparer.Ordinal);
        private bool cinemaNameRead;

        private static string CatalogKey(EpisodeSource source)
        {
            if (!source.IsBangumi)
                return source.Bvid;
            return source.SeasonId > 0 ? "season:" + source.SeasonId : "episode:" + source.EpisodeId;
        }

        private void QueueCinemaNames()
        {
            if (cinemaNameRead || !InCinema || !inRoom || !list.IsVisible)
                return;
            cinemaNameRead = true;
            list.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ReadVisibleCinemaNames));
        }

        private async void ReadVisibleCinemaNames()
        {
            int room = roomGeneration;
            try
            {
                while (room == roomGeneration && InCinema && inRoom && list.IsVisible)
                {
                    EpisodeSource next = null;
                    for (int index = 0; index < list.Items.Count; index++)
                    {
                        var item = list.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement;
                        if (item == null)
                            continue;
                        double y = item.TranslatePoint(new Point(), list).Y;
                        if (y >= list.ActualHeight || y + item.ActualHeight <= 0)
                            continue;
                        var source = CinemaSourceAt(index + 1);
                        if (source == null || !source.IsWeb || !string.IsNullOrWhiteSpace(source.Title))
                            continue;
                        BilibiliSample catalog;
                        if (cinemaNames.TryGetValue(CatalogKey(source), out catalog))
                            UpdateEpisodeRowName(index, source, catalog);
                        else if (next == null)
                            next = source;
                    }
                    if (next == null)
                        return;
                    string key = CatalogKey(next);
                    var read = await BilibiliSeasonCatalog.LoadAsync(next);
                    if (room != roomGeneration || !InCinema || !inRoom)
                        return;
                    if (read != null || !cinemaNames.ContainsKey(key))
                        cinemaNames[key] = read;
                    if (read != null && read.SeasonId != 0)
                        cinemaNames["season:" + read.SeasonId] = read;
                    RefreshPlayableEpisodeNames(next, read);
                }
            }
            finally
            {
                cinemaNameRead = false;
                if (room != roomGeneration)
                    QueueCinemaNames();
            }
        }

        public void RefreshPlayableEpisodeNames(EpisodeSource resolved, BilibiliSample catalog)
        {
            if (resolved == null)
                return;
            string key = CatalogKey(resolved);
            if (catalog != null && catalog.Parts != null && catalog.Parts.Length > 0 && InCinema)
                cinemaNames[key] = catalog;
            for (int index = 0; index < list.Items.Count; index++)
            {
                var source = SourceAt(index + 1);
                if (source != null && source.IsWeb &&
                    (ReferenceEquals(source, resolved) || CatalogKey(source) == key))
                    UpdateEpisodeRowName(index, source, catalog);
            }
        }

        private void UpdateEpisodeRowName(int index, EpisodeSource source, BilibiliSample catalog)
        {
            source.ReadCatalogName(catalog);
            ((EpisodeRow)list.Items[index]).RefreshWebName(source);
        }
    }
}
