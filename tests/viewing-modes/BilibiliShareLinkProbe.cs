using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

internal static class BilibiliShareLinkProbe
{
    private const string Bv = "https://www.bilibili.com/video/BV1Kb411W75N";
    private const string Part = Bv + "/?p=2";
    private const string Episode = "https://www.bilibili.com/bangumi/play/ep29097";
    private const string Short = "https://b23.tv/sample";
    private static Type share;

    private static int Main(string[] args)
    {
        try
        {
            share = Assembly.LoadFrom(args[0]).GetType("TwinPlay.BilibiliShareLink", true);
            var direct = Find("【标题】 " + Part + "&share_source=copy_web ，复制这段文字");
            Assert(Url(direct) == Part, "share text keeps P2 and drops tracking");
            var mobile = Find("《节目》http://m.bilibili.com/bangumi/play/ep29097）");
            Assert(Url(mobile) == Episode, "mobile share upgrades canonical HTTPS and keeps episode");
            Assert(Find(Part + " 和 " + Episode) == null, "ambiguous share is rejected");
            Assert(Find("https://www.bilibili.com.example.org/video/BV1Kb411W75N/?p=2") == null, "lookalike site is rejected");
            Assert(Find("https://b23.tv@example.org/sample") == null, "userinfo is rejected");
            Assert(Find("https://b23.tv:444/sample") == null, "nonstandard port is rejected");
            Assert(Find(Bv + "?p=2&p=3") == null, "invalid multi-part index is rejected");
            Assert(Find("https://www.bilibili.com/read/cv123") == null, "an unsupported official path is rejected");
            Assert(Issue("plain text") == "UnsupportedLink", "non-link text gets format guidance");
            Assert(Issue("https://other.invalid/video/BV1Kb411W75N") == "UnsupportedDomain", "an unsupported domain is distinct");
            Assert(Issue(Bv + "?p=9999") == "InvalidPart", "p=9999 is outside the valid integer range");
            Assert(Issue(Bv + "?p=abc") == "InvalidPart" && Issue(Short + "?p=0") == "InvalidPart", "malformed parts in direct and short links");
            Assert(Issue(Bv + "?p=100") == "None", "valid integer syntax is left for the actual catalog to check");

            var hops = new List<Uri>();
            Func<Uri, CancellationToken, Task<Uri>> allowed = (uri, token) =>
            {
                hops.Add(uri);
                return Task.FromResult(new Uri(hops.Count == 1 ? "https://b23.tv/next" : Part));
            };
            var result = Follow(Short, allowed);
            Assert(UrlOf(result) == Part && hops.Count == 2 && hops[1].Host == "b23.tv", "approved chain keeps P2");
            Assert(UrlOf(Follow(Short + "?p=2", (uri, token) => Task.FromResult(new Uri(Bv)))) == Part,
                "explicit part survives a shortener that strips its query");
            Assert(UrlOf(Follow(Short + "?p=1", (uri, token) => Task.FromResult(new Uri(Part)))) == Part,
                "an explicit official destination part takes precedence");
            foreach (var target in new[] { "https://example.org/redirect", "http://b23.tv/next", "https://127.0.0.1/",
                "https://b23.tv:8443/next", "https://www.bilibili.com/other", "https://www.bilibili.com@example.org/" })
            {
                int requests = 0;
                Assert(Follow(Short, (uri, token) =>
                {
                    requests++;
                    return Task.FromResult(new Uri(target));
                }) == null && requests == 1, "never requests " + target);
            }
            int loop = 0;
            Assert(Follow(Short, (uri, token) =>
            {
                loop++;
                return Task.FromResult(uri);
            }) == null && loop == 5, "redirect loop has a fixed request limit");

            if (args.Length > 1)
            {
                var task = (Task)share.GetMethod("ResolveAsync").Invoke(null, new object[] { Find(args[1]), CancellationToken.None });
                task.GetAwaiter().GetResult();
                var resolved = Result(task);
                Assert(resolved != null, "public short link reaches an official episode");
                Console.WriteLine("Official destination " + UrlOf(resolved));
            }
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static string Issue(string value)
    {
        return share.GetMethod("Inspect", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] { value, null }).ToString();
    }

    private static Uri Find(string value)
    {
        return (Uri)share.GetMethod("Find").Invoke(null, new object[] { value });
    }

    private static string Url(Uri uri)
    {
        var args = new object[] { uri, null };
        return (bool)share.GetMethod("TryEpisode").Invoke(null, args) ? UrlOf(args[1]) : null;
    }

    private static object Follow(string url, Func<Uri, CancellationToken, Task<Uri>> redirect)
    {
        var task = (Task)share.GetMethod("FollowAsync", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] { new Uri(url), redirect, CancellationToken.None });
        task.GetAwaiter().GetResult();
        return Result(task);
    }

    private static object Result(Task task)
    {
        return task.GetType().GetProperty("Result").GetValue(task, null);
    }

    private static string UrlOf(object source)
    {
        return (string)source.GetType().GetProperty("Url").GetValue(source, null);
    }

    private static void Assert(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException(scenario);
        Console.WriteLine("PASS " + scenario);
    }
}
