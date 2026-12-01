using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Emby.Plugins.Lastfm.Lastfm;

namespace ArtistResolutionTests
{
    /// <summary>
    /// SPEC8 纯函数自测：OrderByListeners 排序、高置信路径回退到拉丁候选、
    /// 全无封面时的同语种繁体兜底、MB 路径兜底行为不变。
    /// 运行：docker run --rm -v "$PWD":/src -w /src/tests/ArtistResolutionTests \
    ///         mcr.microsoft.com/dotnet/sdk:8.0 dotnet run -c Release
    /// </summary>
    internal static class Program
    {
        private static int _failures;

        private static async Task<int> Main()
        {
            TestOrderByListeners();
            TestOrderByListenersTie();
            await TestHighConfidenceFallsBackToLatin();
            await TestAllNoCoverSameScriptTraditional();
            await TestAllNoCoverResolvedTraditional();
            await TestMbidPathFallbackUnchanged();

            Console.WriteLine(_failures == 0
                ? "ALL TESTS PASSED"
                : _failures + " TEST(S) FAILED");
            return _failures == 0 ? 0 : 1;
        }

        private static ArtistProbe Probe(string name, long listeners, long playcount = 0, bool hasImage = false)
        {
            return new ArtistProbe(name, name, listeners, playcount, hasImage);
        }

        private static void TestOrderByListeners()
        {
            var probes = new List<ArtistProbe>
            {
                Probe("林俊杰", 100),
                Probe("JJ Lin", 5000),
                Probe("林俊傑", 3000)
            };

            var ordered = ArtistSelector.OrderByListeners(probes);

            Check(ordered.Count == 3, "orderbylisteners: count");
            Check(ordered[0].Name == "JJ Lin", "orderbylisteners: most-listened Latin candidate first");
            Check(ordered[1].Name == "林俊傑", "orderbylisteners: second by listeners");
            Check(ordered[2].Name == "林俊杰", "orderbylisteners: least-listened last");
        }

        private static void TestOrderByListenersTie()
        {
            var probes = new List<ArtistProbe>
            {
                Probe("A", 100, 10),
                Probe("B", 100, 20),
                Probe("C", 100, 20)
            };

            var ordered = ArtistSelector.OrderByListeners(probes);

            Check(ordered[0].Name == "B", "orderbylisteners: tie on listeners resolved by playcount");
            Check(ordered[1].Name == "C", "orderbylisteners: full tie keeps input order (C)");
            Check(ordered[2].Name == "A", "orderbylisteners: lower playcount last");
        }

        private static async Task TestHighConfidenceFallsBackToLatin()
        {
            var candidates = new List<ArtistProbe>
            {
                Probe("林俊杰", 20630),
                Probe("JJ Lin", 5000)
            };

            var tried = new List<string>();
            Func<string, string, Task<bool>> hasCover = (artist, album) =>
            {
                tried.Add(artist);
                return Task.FromResult(artist == "JJ Lin");
            };

            var choice = await ArtistScriptPlanner.PlanAsync("林俊杰", "她說", candidates, true, hasCover)
                .ConfigureAwait(false);

            Check(tried.Count == 2 && tried[0] == "林俊杰" && tried[1] == "JJ Lin",
                "high-confidence: tries getinfo entry first, then Latin candidate");
            Check(choice.CandidateIndex == 1, "high-confidence: selects second candidate (Latin)");
            Check(choice.ArtistName == "JJ Lin", "high-confidence: Latin candidate name kept as-is");
            Check(choice.Script == "n", "high-confidence: Latin candidate uses no conversion");
            Check(choice.Reason == "candidate:原样(不转换)", "high-confidence: reason labels no-conversion");
            Check(choice.AlbumForm == "她說", "high-confidence: Latin candidate leaves album unchanged");
        }

        private static async Task TestAllNoCoverSameScriptTraditional()
        {
            var candidates = new List<ArtistProbe>
            {
                Probe("林俊杰", 20630),
                Probe("JJ Lin", 5000)
            };

            var choice = await ArtistScriptPlanner.PlanAsync(
                "林俊杰",
                "她说",
                candidates,
                true,
                (artist, album) => Task.FromResult(false)).ConfigureAwait(false);

            Check(choice.CandidateIndex == -1, "no-cover: marks default fallback");
            Check(choice.Reason == "default:t", "no-cover: reason is default:t");
            Check(choice.Script == "t", "no-cover: script is traditional");
            Check(choice.ArtistName == "林俊傑", "no-cover: keeps highest same-script candidate in traditional");
            Check(choice.AlbumForm == "她說", "no-cover: album converted to traditional");
        }

        private static async Task TestAllNoCoverResolvedTraditional()
        {
            // 没有同语种候选时退回 resolvedName 的繁体写法。
            var candidates = new List<ArtistProbe>
            {
                Probe("JJ Lin", 5000)
            };

            var choice = await ArtistScriptPlanner.PlanAsync(
                "林俊杰",
                "专辑",
                candidates,
                true,
                (artist, album) => Task.FromResult(false)).ConfigureAwait(false);

            Check(choice.ArtistName == "林俊傑", "no-cover: no same-script candidate falls back to resolved traditional");
            Check(choice.Reason == "default:t", "no-cover: fallback reason still default:t");
        }

        private static async Task TestMbidPathFallbackUnchanged()
        {
            // MB 路径全部没封面：保持旧行为，艺术家名沿用 resolvedName（不强制繁转）。
            var candidates = new List<ArtistProbe>
            {
                Probe("林俊杰", 100),
                Probe("JJ Lin", 50)
            };

            var choice = await ArtistScriptPlanner.PlanAsync(
                "林俊杰",
                "她说",
                candidates,
                false,
                (artist, album) => Task.FromResult(false)).ConfigureAwait(false);

            Check(choice.ArtistName == "林俊杰", "mbid-path: fallback keeps resolvedName unchanged");
            Check(choice.Reason == "default:t", "mbid-path: fallback reason is default:t");
            Check(choice.AlbumForm == "她說", "mbid-path: album still converted to traditional");
        }

        private static void Check(bool condition, string message)
        {
            if (condition)
            {
                Console.WriteLine("PASS  " + message);
                return;
            }

            _failures++;
            Console.WriteLine("FAIL  " + message);
        }
    }
}
