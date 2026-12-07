using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Expression = System.Linq.Expressions.Expression;

internal sealed partial class ShortcutWpfProbe
{
    private object BilibiliHandoffWork(int part)
    {
        return Type("ShortWork").GetMethod("Bilibili").Invoke(null, new object[] { "BV1Kb411W75N", part });
    }

    private void AdvertiseProbeWorks(params object[] works)
    {
        var candidates = Array.CreateInstance(Type("ShortWork"), works.Length);
        for (int index = 0; index < works.Length; index++)
            candidates.SetValue(works[index], index);
        Call(player, "SetShortPreloadWorks", (object)candidates);
    }

    private object StartProbePreload(object work)
    {
        var candidates = (IDictionary)Field(player, "shortPreloads");
        var url = (string)Property(work, "Url");
        AdvertiseProbeWorks(work);
        Wait(() => candidates[url] != null && Field(candidates[url], "Bilibili") != null,
            "The public work receives an actual preload browser.", 6);
        return candidates[url];
    }

    private void SelectProbeBilibili(object work, long run)
    {
        SetProbeWork(work, Call(work, "ToBilibiliSource"), run);
    }

    private void RequireOpeningPath(string expected)
    {
        Require(Field(player, "shortOpeningPath").ToString() == expected, "Expected playback path " + expected);
    }

    private void ProbeShortHandoff(TextWriter log)
    {
        var work = BilibiliHandoffWork(2);
        var next = BilibiliHandoffWork(1);
        var surface = Find<Grid>("VideoSurface");
        SetProbeWork(null, null, 20);
        var entry = StartProbePreload(work);
        var original = Field(entry, "Bilibili");
        var view = (FrameworkElement)Property(entry, "View");
        Require(!(bool)Property(entry, "Ready"), "The first candidate is still loading.");
        SelectProbeBilibili(work, 21);
        Require(ReferenceEquals(original, Field(player, "web")), "Selecting an in-flight work must keep the original browser.");
        RequireOpeningPath("InFlight");
        AdvertiseProbeWorks();
        Wait(() => Field(player, "loadingShortPreload") == null, "Old pump releases its slot.", 6);
        Require(surface.Children.Contains(view) && !(bool)Field(original, "disposed"), "Pump teardown and reservation withdrawal preserve the selected view.");
        SelectProbeBilibili(next, 22);
        Pump();
        Require(!surface.Children.Contains(view) && (bool)Field(original, "disposed"), "Quick switching disposes only the superseded browser.");
        RequireOpeningPath("Cold");
        log.WriteLine("PASS in-flight adoption, pump cancellation, snapshot withdrawal and rapid switch.");

        SetProbeWork(null, null, 23);
        entry = StartProbePreload(work);
        original = Field(entry, "Bilibili");
        SetField(entry, "Stamp", ulong.MaxValue);
        SelectProbeBilibili(work, 24);
        Require(!ReferenceEquals(original, Field(player, "web")) && (bool)Field(original, "disposed"), "A stale navigation stamp cannot be adopted.");
        RequireOpeningPath("Cold");

        SetProbeWork(null, null, 25);
        entry = StartProbePreload(work);
        original = Field(entry, "Bilibili");
        original.GetType().GetProperty("Error", Members).SetValue(original, "Fixture navigation error");
        SelectProbeBilibili(work, 26);
        Require(!ReferenceEquals(original, Field(player, "web")) && (bool)Field(original, "disposed"), "A failed candidate cannot be adopted.");
        RequireOpeningPath("Cold");

        SetProbeWork(null, null, 27);
        entry = StartProbePreload(work);
        original = Field(entry, "Bilibili");
        SelectProbeBilibili(work, 28);
        RequireOpeningPath("InFlight");
        original.GetType().GetProperty("Error", Members).SetValue(original, "Fixture failure after handoff");
        Call(player, "UpdateWeb");
        Require(!ReferenceEquals(original, Field(player, "web")) && (bool)Field(original, "disposed"), "A terminal error after adoption triggers a cold retry.");
        RequireOpeningPath("Cold");

        SetProbeWork(null, null, 29);
        entry = StartProbePreload(work);
        original = Field(entry, "Bilibili");
        AdvertiseProbeWorks();
        Require((bool)Field(original, "disposed"), "Withdrawal before selection disposes the reservation.");
        SelectProbeBilibili(work, 30);
        RequireOpeningPath("Cold");
        log.WriteLine("PASS stale navigation, candidate failure, failure after adoption, and withdrawal before selection.");
    }

    private static void WatchNavigation(FrameworkElement view, HashSet<ulong> navigation)
    {
        var starting = view.GetType().GetEvent("NavigationStarting");
        var parameters = starting.EventHandlerType.GetMethod("Invoke").GetParameters();
        var sender = Expression.Parameter(parameters[0].ParameterType);
        var args = Expression.Parameter(parameters[1].ParameterType);
        Action<object> record = value => navigation.Add((ulong)Property(value, "NavigationId"));
        var handler = Expression.Lambda(starting.EventHandlerType,
            Expression.Invoke(Expression.Constant(record), Expression.Convert(args, typeof(object))), sender, args).Compile();
        starting.AddEventHandler(view, handler);
    }

    private void ProbePublicHandoff(string output, TextWriter log)
    {
        var work = BilibiliHandoffWork(2);
        Call(player, "ShowCinema");
        SetProbeWork(null, null, 40);
        var entry = StartProbePreload(work);
        var original = Field(entry, "Bilibili");
        var view = (FrameworkElement)Property(entry, "View");
        var navigation = new HashSet<ulong>();
        WatchNavigation(view, navigation);
        Wait(() => navigation.Count > 0, "Native WebView2 navigation starts offscreen.", 20);
        Require(!(bool)Property(entry, "Ready"), "The cut occurs before offscreen readiness.");
        SelectProbeBilibili(work, 41);
        RequireOpeningPath("InFlight");
        Wait(() => (bool)Field(player, "shortForegroundPresented"), "Real Bilibili first frame is submitted after the early cut.", 65);
        Require(ReferenceEquals(original, Field(player, "web")) && navigation.Count == 1,
            "The promoted native view must present its first frame after exactly one navigation.");
        var core = Field(original, "core");
        var frame = Bounds(view);
        Require(frame == Bounds(Find<Grid>("VideoSurface")), "The promoted WebView fills the visible playback surface.");
        log.WriteLine("PASS native Bilibili WebView2 P2: same browser, one navigation ({0}), composed frame, visible bounds {1}.",
            string.Join(",", navigation), frame);
        log.Flush();
        var image = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue }
            .Deserialize<Dictionary<string, string>>(DevTools(core, "Page.captureScreenshot", "{\"format\":\"png\"}"));
        File.WriteAllBytes(Path.Combine(output, "handoff-video.png"), Convert.FromBase64String(image["data"]));

        var like = Find<Button>("ShortLike");
        var comment = Find<Button>("ShortComments");
        var favorite = Find<Button>("ShortFavorite");
        var more = Find<Button>("ShortMoreInteractions");
        Call(player, "ShowPlaybackControls");
        Find<Border>("ShortInteractions").Visibility = Visibility.Visible;
        Pump();
        chrome.UpdateLayout();
        var rail = Bounds(comment);
        foreach (var button in new[] { like, comment, favorite, more })
        {
            var bounds = Bounds(button);
            var icon = Bounds((FrameworkElement)button.Content);
            log.WriteLine("Rail {0}: button {1}, icon {2}", button.Name, bounds, icon);
            log.Flush();
            Require(Math.Abs(bounds.Left - rail.Left) <= 1 && bounds.Contains(icon) &&
                Math.Abs((bounds.Left + bounds.Right) - (icon.Left + icon.Right)) <= 3, "Social icons stay centered on the right rail.");
        }
        Click(comment);
        var close = Find<Button>("CloseWorkSocial");
        Wait(() => close.IsVisible && close.ActualWidth > 0 && close.ActualHeight > 0,
            "Comments lay out their close button in the right overlay.", 6);
        var panel = Bounds(Find<Border>("WorkSocialPanel"));
        log.WriteLine("Work overlay {0}; close button {1}; rail {2}.", panel, Bounds(close), rail);
        Require(panel.Width > 0 && panel.Height > 0 && panel.Contains(Bounds(close)) && panel.Right <= rail.Left && Bounds(view) == frame,
            "The close control stays inside the overlay, clear of the aligned action rail and without resizing the video.");
        SaveLayer(Path.Combine(output, "handoff-social-overlay.png"));
        Click(close);
        Wait(() => !close.IsVisible, "The right overlay closes.", 6);
        Require(Bounds(view) == frame, "Closing comments keeps the playback bounds.");
        log.WriteLine("PASS right rail button and icon alignment, overlay close button, and unchanged video geometry.");
        log.Flush();

        SetProbeWork(null, null, 42);
        entry = StartProbePreload(work);
        original = Field(entry, "Bilibili");
        Wait(() => (bool)Property(entry, "Ready"), "The same public work reaches muted readiness.", 62);
        SelectProbeBilibili(work, 43);
        RequireOpeningPath("Warm");
        Wait(() => (bool)Field(player, "shortForegroundPresented"), "Prepared playback submits a visible frame.", 15);
        Require(ReferenceEquals(original, Field(player, "web")), "Ready playback reuses the same browser.");
        log.WriteLine("PASS a genuinely ready candidate still adopts that browser and reports warm.");
    }
}
