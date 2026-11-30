using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

internal static class PlaylistProtocol
{
    private static Assembly product;
    private static Type TypeOf(string name) { return product.GetType("TwinPlay." + name, true); }
    private static object Call(object target, string name, params object[] args)
    {
        return target.GetType().GetMethod(name).Invoke(target, args);
    }
    private static object Static(string type, string name, params object[] args)
    {
        return TypeOf(type).GetMethod(name).Invoke(null, args);
    }
    private static object Property(object target, string name) { return target.GetType().GetProperty(name).GetValue(target); }
    private static object Field(object target, string name) { return target.GetType().GetField(name).GetValue(target); }
    private static object Video(string bv, int part)
    {
        return Activator.CreateInstance(TypeOf("EpisodeSource"), bv, part, 42L, "Video Title", null);
    }
    private static object Bangumi(long ep, int part)
    {
        return Activator.CreateInstance(TypeOf("EpisodeSource"), ep, 1540L, "BV1Kb411W75N", part, 44L, "Episode Title", "Season Title");
    }
    private static object Playlist(params object[] sources)
    {
        var exact = Array.CreateInstance(TypeOf("EpisodeSource"), sources.Length);
        for (int i = 0; i < sources.Length; i++) exact.SetValue(sources[i], i);
        return Static("EpisodePlaylist", "FromSources", (object)exact);
    }
    private static void Check(bool passes, string label)
    {
        if (!passes) throw new InvalidOperationException(label);
        Console.WriteLine("PASS " + label);
    }
    private static bool Rejects(Action action)
    {
        try { action(); return false; }
        catch (TargetInvocationException error) { return error.InnerException is IOException || error.InnerException is InvalidDataException; }
    }
    private static BinaryReader Read(byte[] bytes)
    {
        return (BinaryReader)Static("Wire", "Read", new MemoryStream(bytes, false));
    }
    private static object ReadReply(byte[] bytes, Guid request)
    {
        using (var reader = Read(bytes))
        {
            var kind = Enum.ToObject(TypeOf("Message"), reader.ReadByte()).ToString();
            if (kind != "PlaylistReply" || (Guid)Static("Wire", "ReadId", reader) != request)
                throw new InvalidDataException("Invalid reply identity");
            var result = reader.ReadBoolean() ? Static("EpisodePlaylist", "Read", reader, true) : null;
            Static("Wire", "RequireEnd", reader);
            return result;
        }
    }
    private static string KindAt(object playlist, int slot) { return Field(Call(playlist, "At", slot), "Kind").ToString(); }

    public static int Main(string[] args)
    {
        product = Assembly.LoadFrom(args[0]);
        string localPath = args[1];
        var local = Activator.CreateInstance(TypeOf("EpisodeSource"), localPath);
        var bv = Video("BV1Kb411W75N", 2);
        bv.GetType().GetProperty("Offset").SetValue(bv, 2.75);
        var ep = Bangumi(36425L, 5);
        var donor = Playlist(bv, local, null, ep);
        var other = Playlist(local, null);
        var prior = Playlist(null, local, null, null, local, null);
        var host = Guid.NewGuid();
        var receiver = Guid.NewGuid();
        var third = Guid.NewGuid();
        var request = Guid.NewGuid();
        var room = Activator.CreateInstance(TypeOf("Room"), host, "Host", donor, null);
        Call(room, "Join", receiver, "Guest", prior);
        Call(room, "Join", third, "Third", other);
        var commands = TypeOf("PlaybackAction");
        Check(!(bool)Call(room, "ApplyPlayback", receiver, Enum.Parse(commands, "Seek"), 15.0, 0L),
            "following guest cannot seek");
        Call(room, "ApplyPlayback", host, Enum.Parse(commands, "Seek"), 51.5, 0L);
        Call(room, "ApplyPlayback", host, Enum.Parse(commands, "Play"), 0.0, 0L);
        var before = Property(room, "Playback");
        var taken = Call(room, "SharedPlaylist", receiver, host);
        Check(taken != null && Call(room, "SharedPlaylist", receiver, receiver) == null,
            "following guest can request another member's playlist");
        var packet = (byte[])Static("Wire", "PlaylistReply", request, taken);
        var publish = (byte[])Static("Wire", "Playlist", donor);
        var encoded = Encoding.UTF8.GetString(publish) + Encoding.UTF8.GetString(packet);
        Check(!encoded.Contains(localPath) && !encoded.Contains(Path.GetFileName(localPath)) &&
            !encoded.Contains("Video Title") && !encoded.Contains("Episode Title") && !encoded.Contains("Season Title"),
            "publication and reply omit paths, filenames and titles");
        var copy = ReadReply(packet, request);
        Check((int)Property(copy, "Length") == 4 &&
            KindAt(copy, 1) == "Bilibili" && KindAt(copy, 2) == "Missing" &&
            KindAt(copy, 3) == "Missing" && KindAt(copy, 4) == "Bangumi", "exact four copied slots");
        var sources = ((IEnumerable)Call(copy, "CopySources")).Cast<object>().ToArray();
        Check((string)Property(sources[0], "Url") == "https://www.bilibili.com/video/BV1Kb411W75N/?p=2" &&
            (double)Property(sources[0], "Offset") == 0 && (long)Property(sources[0], "Cid") == 0 &&
            (string)Property(sources[3], "Url") == "https://www.bilibili.com/bangumi/play/ep36425" &&
            (long)Property(sources[3], "SeasonId") == 0, "canonical BV/P and ep resolve on receiver only");
        Call(room, "UpdatePlaylist", receiver, copy);
        var after = Property(room, "Playback");
        Check((int)Field(after, "LastSlot") == 4 &&
            new[] { "Slot", "Timeline", "EpisodeRun", "Playing", "Position", "Anchor" }.All(
                name => Field(after, name).Equals(Field(before, name))), "copy changes extent while preserving playing room clock");
        var members = ((IEnumerable)Call(room, "Snapshot")).Cast<object>().ToArray();
        Check((bool)Field(members[0], "CanSharePlaylist") &&
            Field(Field(members[2], "CurrentSource"), "Kind").ToString() == "Local",
            "copy leaves donor and third member intact");

        Call(room, "UpdatePlaylist", host, Playlist(null, local, bv, null));
        var updated = Call(room, "SharedPlaylist", receiver, host);
        Check(KindAt(updated, 1) == "Missing" && KindAt(updated, 4) == "Missing" &&
            KindAt(ReadReply(packet, request), 1) == "Bilibili", "new edits and in-flight snapshots each stay complete");
        var bounds = ReadReply((byte[])Static("Wire", "PlaylistReply", request, updated), request);
        Check((int)Property(bounds, "Length") == 4 && KindAt(bounds, 1) == "Missing" && KindAt(bounds, 4) == "Missing",
            "leading and trailing gaps survive transport");
        Call(room, "UpdatePlaylist", third, donor);
        Call(room, "Leave", third);
        Check(Call(room, "SharedPlaylist", receiver, third) == null &&
            ReadReply((byte[])Static("Wire", "PlaylistReply", request, null), request) == null, "departed donor gets an empty response");
        Check(Rejects(() => ReadReply(packet.Take(packet.Length - 1).ToArray(), request)), "a truncated reply cannot be applied");

        var max = Playlist(Enumerable.Repeat(bv, 4096).ToArray());
        var maxPacket = (byte[])Static("Wire", "PlaylistReply", request, max);
        Check((int)Property(ReadReply(maxPacket, request), "Length") == 4096 && maxPacket.Length > 4096,
            "full supported playlist travels in a single bounded frame");
        var wrongKind = (byte[])maxPacket.Clone();
        wrongKind[4] = 1;
        Check(Rejects(() => Read(wrongKind)), "extended payload cannot be used by non-playlist frames");
        Check(Rejects(() =>
        {
            using (var m = new MemoryStream())
            using (var writer = new BinaryWriter(m))
            {
                writer.Write((ushort)1);
                writer.Write((byte)2);
                writer.Write((ushort)2);
                writer.Write("https://unrelated.invalid/video");
                m.Position = 0;
                using (var reader = new BinaryReader(m))
                    Static("EpisodePlaylist", "Read", reader, true);
            }
        }), "only validated public identifiers are accepted");

        using (var reader = Read((byte[])Static("Wire", "Hello", receiver, "Guest")))
        {
            reader.ReadByte();
            Check((bool)Static("Wire", "IsCompatible", reader), "preview.24 handshake declares protocol 8");
        }
        using (var older = new BinaryReader(new MemoryStream(BitConverter.GetBytes(7))))
            Check(!(bool)Static("Wire", "IsCompatible", older), "preview.23 protocol is explicitly rejected");
        return 0;
    }
}
