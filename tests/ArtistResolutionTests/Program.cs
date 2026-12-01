using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Emby.Plugins.Lastfm;

namespace ArtistResolutionTests
{
    /// <summary>
    /// v3.1 纯函数自测：Normalize / IsAlbumMatch / IsArtistMatch / DecideAlbumScript，
    /// 以及注入假 Apple 解析器后的完整 ResolveAsync 流程（无网络）。
    /// 运行：docker run --rm -v "$PWD":/src -w /src/tests/ArtistResolutionTests \
    ///         mcr.microsoft.com/dotnet/sdk:8.0 dotnet run -c Release
    /// </summary>
    internal static class Program
    {
        private static int _failures;

        private static int Main()
        {
            TestNormalize();
            TestAlbumMatch();
            TestArtistMatch();
            TestCounterExampleRejected();
            TestAlbumCandidates();
            TestArtistCandidates();
            TestDecideAlbumScript();
            TestTraditionalArtistFromApple();
            TestSimplifiedArtistFromApple();
            TestLatinArtistFromApple();
            TestKanaPassthrough();
            TestNetworkFailureDoesNotPersist();
            TestDefinitiveMissWritesPlaceholder();
            TestAliasHitSkipsApple();
            TestShortNameNotStolen();
            TestChooseName();
            TestDefaultForUnmatched();

            Console.WriteLine(_failures == 0
                ? "ALL TESTS PASSED"
                : _failures + " TEST(S) FAILED");
            return _failures == 0 ? 0 : 1;
        }

        private static void TestNormalize()
        {
            Check(
                AppleMusicNaming.Normalize("天外来物 (Deluxe)") == AppleMusicNaming.Normalize("天外來物"),
                "normalize: 天外来物 (Deluxe) == 天外來物");
            Check(
                AppleMusicNaming.Normalize("  Hello，World！ ") == "helloworld",
                "normalize: spaces / full-width punctuation removed");
            Check(
                AppleMusicNaming.Normalize("Message in a Bottle【伟大的渺小】") == "messageinabottle",
                "normalize: full-width bracket content removed");
        }

        private static void TestAlbumMatch()
        {
            Check(
                AppleMusicNaming.IsAlbumMatch("Message In A Bottle (Taylor's Version) - Single", "Message in a Bottle (伟大的渺小)"),
                "album: containment matches");
            Check(
                !AppleMusicNaming.IsAlbumMatch("HELP EVER HURT NEVER", "天外来物"),
                "album: unrelated names do not match");
            Check(
                !AppleMusicNaming.IsAlbumMatch(null, "天外来物"),
                "album: null -> false");
        }

        private static void TestArtistMatch()
        {
            Check(
                AppleMusicNaming.IsArtistMatch("林俊杰", "林俊傑"),
                "artist: 林俊杰 matches 林俊傑 after t2s");
            Check(
                !AppleMusicNaming.IsArtistMatch("林俊杰", "Taylor Swift"),
                "artist: 林俊杰 does NOT match Taylor Swift");
            Check(
                AppleMusicNaming.IsArtistMatch("Fujii Kaze", "Fujii Kaze"),
                "artist: exact Latin match");
            Check(
                !AppleMusicNaming.IsArtistMatch("Fujii Kaze", "藤井風"),
                "artist: different scripts do not match by text");
        }

        private static void TestCounterExampleRejected()
        {
            // 已实测反例：林俊杰 Message in a Bottle 只返回 Taylor Swift。
            // 专辑名包含匹配，但歌手名不匹配 —— 两步校验必须拒绝。
            const string albumCandidate = "Message In A Bottle (Taylor's Version) [Fat Max G Remix] - Single";
            const string libraryAlbum = "Message in a Bottle (伟大的渺小)";

            Check(AppleMusicNaming.IsAlbumMatch(albumCandidate, libraryAlbum), "counterexample: album would match");
            Check(!AppleMusicNaming.IsArtistMatch("Taylor Swift", "林俊杰"), "counterexample: artist rejected");
        }

        private static void TestAlbumCandidates()
        {
            // 反例：专辑包含匹配但歌手是 Taylor Swift —— A 步必须返回 null。
            var rejected = AlbumResponse(Album("Taylor Swift", "Message In A Bottle (Taylor's Version) [Fat Max G Remix] - Single"));
            Check(
                AppleMusicNaming.FindAlbumArtist(rejected, "林俊杰", "Message in a Bottle (伟大的渺小)") == null,
                "step-a: false-positive album candidate rejected by artist check");

            // 专辑与歌手同时匹配 —— A 步采信 Apple 原文。
            var accepted = AlbumResponse(Album("林俊傑", "偉大的渺小"));
            Check(
                AppleMusicNaming.FindAlbumArtist(accepted, "林俊杰", "伟大的渺小") == "林俊傑",
                "step-a: album + artist both match -> 林俊傑");

            // 专辑名精确相等且唯一 → 采信专辑条目里的官方名（跨语言情形靠这条兜住）。
            Check(
                AppleMusicNaming.FindAlbumArtist(AlbumResponse(Album("Joker Xue", "天外来物")), "薛之谦", "天外来物") == "Joker Xue",
                "step-a: unique exact album accepts官方名 (Joker Xue)");
        }

        private static void TestArtistCandidates()
        {
            var multi = ArtistResponse(Artist("YURI"), Artist("Yuuri"), Artist("优里"));
            Check(
                AppleMusicNaming.FindArtistName(multi, "林俊杰") == null,
                "step-b: no name match among multiple candidates -> null");
            Check(
                AppleMusicNaming.FindArtistName(ArtistResponse(Artist("林俊傑"), Artist("J.J.")), "林俊杰") == "林俊傑",
                "step-b: 林俊杰 -> 林俊傑");
            // 唯一候选不再无条件信任（曾把 优里 带到 森谷優里）；跨语言由 A 步专辑名精确相等兜底。
            Check(
                AppleMusicNaming.FindArtistName(ArtistResponse(Artist("Fujii Kaze")), "藤井風") == null,
                "step-b: 唯一但不同名的候选不再采信 (藤井風 交给 A 步)");
            Check(
                AppleMusicNaming.FindArtistName(ArtistResponse(Artist("薛之谦")), "薛之谦") == "薛之谦",
                "step-b: 薛之谦 -> 薛之谦");
        }

        private static AppleSearchResponse AlbumResponse(params AppleSearchItem[] items) =>
            new AppleSearchResponse { resultCount = items.Length, results = items };

        private static AppleSearchResponse ArtistResponse(params AppleSearchItem[] items) =>
            new AppleSearchResponse { resultCount = items.Length, results = items };

        private static AppleSearchItem Album(string artist, string collection) =>
            new AppleSearchItem
            {
                wrapperType = "collection",
                collectionType = "Album",
                artistName = artist,
                collectionName = collection
            };

        private static AppleSearchItem Artist(string name) =>
            new AppleSearchItem
            {
                wrapperType = "artist",
                artistName = name
            };

        private static void TestDecideAlbumScript()
        {
            Check(ArtistNamePolicy.DecideAlbumScript("林俊傑") == "t", "script: 林俊傑 -> t");
            Check(ArtistNamePolicy.DecideAlbumScript("薛之谦") == "s", "script: 薛之谦 -> s");
            Check(ArtistNamePolicy.DecideAlbumScript("Fujii Kaze") == "n", "script: Latin -> n");
            Check(ArtistNamePolicy.DecideAlbumScript("遥か") == "n", "script: kana -> n");
            Check(ArtistNamePolicy.DecideAlbumScript(null) == "n", "script: null -> n");
        }

        private static void TestTraditionalArtistFromApple()
        {
            // 林俊杰 -> 林俊傑（Apple 繁体官方名）：专辑必须转繁体，歌手保持原文。
            var names = ResolveWithApple(
                "林俊杰",
                "Message in a Bottle (伟大的渺小)",
                "Message in a Bottle",
                "林俊傑");

            Check(names.Artist == "林俊傑", "traditional: artist 林俊傑 (Apple original)");
            Check(names.Album == "Message in a Bottle (偉大的渺小)", "traditional: album -> 偉大的渺小");
            Check(names.Track == "Message in a Bottle", "traditional: Latin track unchanged");
            Check(names.PersistAlias && names.LibraryArtist == "林俊杰" && names.AliasValue == "林俊傑",
                "traditional: alias persisted 林俊杰=林俊傑");
        }

        private static void TestSimplifiedArtistFromApple()
        {
            // 薛之谦（Apple 简体官方名）：库内繁体专辑必须转简体。
            var names = ResolveWithApple("薛之谦", "天外來物", "天外來物", "薛之谦");

            Check(names.Artist == "薛之谦", "simplified: artist 薛之谦");
            Check(names.Album == "天外来物", "simplified: album 天外來物 -> 天外来物");
            Check(names.Track == "天外来物", "simplified: track 天外來物 -> 天外来物");
        }

        private static void TestLatinArtistFromApple()
        {
            // 藤井風 -> Fujii Kaze（Apple 转写官方名）：专辑/曲名原样。
            var names = ResolveWithApple("藤井風", "HELP EVER HURT NEVER", "Kirari", "Fujii Kaze");

            Check(names.Artist == "Fujii Kaze", "latin: artist Fujii Kaze");
            Check(names.Album == "HELP EVER HURT NEVER", "latin: album unchanged");
            Check(names.Track == "Kirari", "latin: track unchanged");
        }

        private static void TestKanaPassthrough()
        {
            var names = ArtistNamePolicy.Resolve("遥か", "梦", "恋", string.Empty);

            Check(names.Artist == "遥か", "kana: artist unchanged");
            Check(names.Album == "梦", "kana: album unchanged (not 夢)");
            Check(names.Track == "恋", "kana: track unchanged (not 戀)");
        }

        private static void TestNetworkFailureDoesNotPersist()
        {
            // 网络失败（null）：用库内名、按库内名字形转换，但不写表。
            var names = ResolveWithApple("林俊杰", "伟大的渺小", "不为谁而作的歌", null);

            Check(names.Artist == "林俊杰", "network failure: artist keeps library name");
            Check(names.Album == "伟大的渺小", "network failure: album keeps simplified glyph");
            Check(!names.PersistAlias, "network failure: no alias persisted");
        }

        private static void TestDefinitiveMissWritesPlaceholder()
        {
            // C：Apple 明确没匹配（返回库内名）→ 写占位避免每首重查。
            var names = ResolveWithApple("某冷门歌手", "某专辑", "某曲", "某冷门歌手");

            Check(names.PersistAlias && names.LibraryArtist == "某冷门歌手" && names.AliasValue == "某冷门歌手",
                "miss: placeholder 库内名=库内名 persisted");
        }

        private static void TestAliasHitSkipsApple()
        {
            var aliases = ArtistNamePolicy.ParseAliases("藤井风=Fujii Kaze");
            var invoked = false;
            Func<string, string, CancellationToken, Task<string>> resolver =
                (artist, album, token) =>
                {
                    invoked = true;
                    return Task.FromResult<string>(null);
                };

            var names = ArtistNamePolicy.ResolveAsync(
                    "藤井风", "梦想", "花", aliases, resolver, CancellationToken.None)
                .GetAwaiter().GetResult();

            Check(!invoked, "alias: Apple resolver not invoked on alias hit");
            Check(names.Artist == "Fujii Kaze", "alias: artist replaced by Fujii Kaze");
            Check(names.Album == "梦想", "alias: Latin artist leaves album unchanged");
            Check(!names.PersistAlias, "alias: already-present alias is not re-persisted");
        }

        private static ArtistNamePolicy.ResolvedNames ResolveWithApple(
            string libraryArtist,
            string album,
            string track,
            string appleName)
        {
            Func<string, string, CancellationToken, Task<string>> resolver =
                (artist, albumName, token) => Task.FromResult(appleName);

            return ArtistNamePolicy.ResolveAsync(
                    libraryArtist, album, track, new Dictionary<string, string>(), resolver, CancellationToken.None)
                .GetAwaiter().GetResult();
        }

        private static void TestDefaultForUnmatched()
        {
            Check(AppleMusicNaming.DefaultForUnmatched("某冷门歌手") == "某冷門歌手",
                "fallback: 中文默认转繁体");
            Check(AppleMusicNaming.DefaultForUnmatched("Aimer") == "Aimer",
                "fallback: 拉丁原样");
            Check(AppleMusicNaming.DefaultForUnmatched("遥か") == "遥か",
                "fallback: 含假名原样（不转 遙か）");
        }

        private static void TestChooseName()
        {
            Check(AppleMusicNaming.ChooseName("JJ Lin", "林俊傑", "林俊杰") == "林俊傑",
                "choose: 歌手条目的简繁异写优先 (林俊杰 -> 林俊傑，不用 JJ Lin)");
            Check(AppleMusicNaming.ChooseName("Yuuri", "优里", "优里") == "Yuuri",
                "choose: 歌手条目同名重复项不覆盖专辑官方名 (优里 -> Yuuri)");
            Check(AppleMusicNaming.ChooseName("Fujii Kaze", null, "藤井风") == "Fujii Kaze",
                "choose: 专辑官方名兜住跨语言 (藤井风 -> Fujii Kaze)");
            Check(AppleMusicNaming.ChooseName(null, "许嵩", "许嵩") == "许嵩",
                "choose: 只有歌手条目同名时原样采用");
            Check(AppleMusicNaming.ChooseName(null, null, "某歌手") == null,
                "choose: 都没有 -> null（回退库内名）");
        }

        private static void TestShortNameNotStolen()
        {
            // 实测事故：优里 被 Apple 的 musicArtist 搜索带到 森谷優里（包含匹配）。
            var artistResults = new AppleSearchResponse
            {
                resultCount = 3,
                results = new[]
                {
                    new AppleSearchItem { wrapperType = "artist", artistName = "YURI" },
                    new AppleSearchItem { wrapperType = "artist", artistName = "Yuuri" },
                    new AppleSearchItem { wrapperType = "artist", artistName = "森谷優里" }
                }
            };
            Check(AppleMusicNaming.FindArtistName(artistResults, "优里") == null,
                "short name: 优里 不被 森谷優里 抢走");

            // 专辑名精确相等但歌手是"包含关系"的别人 → 也要拒绝
            var albumResults = new AppleSearchResponse
            {
                resultCount = 1,
                results = new[]
                {
                    new AppleSearchItem
                    {
                        wrapperType = "collection", collectionType = "Album",
                        artistName = "森谷優里", collectionName = "壱"
                    }
                }
            };
            Check(AppleMusicNaming.FindAlbumArtist(albumResults, "优里", "壱") == null,
                "short name: 专辑精确相等也不采信 森谷優里");

            // 正常情形：专辑精确相等且歌手是跨语言官方名 → 采信
            var okResults = new AppleSearchResponse
            {
                resultCount = 1,
                results = new[]
                {
                    new AppleSearchItem
                    {
                        wrapperType = "collection", collectionType = "Album",
                        artistName = "Yuuri", collectionName = "壱"
                    }
                }
            };
            Check(AppleMusicNaming.FindAlbumArtist(okResults, "优里", "壱") == "Yuuri",
                "short name: 优里/壱 -> Yuuri 正常采信");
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
