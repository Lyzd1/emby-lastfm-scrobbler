using System;
using Emby.Plugins.Lastfm;

namespace ArtistResolutionTests
{
    /// <summary>
    /// v3.0 纯函数自测：别名表 → 字形决策（繁体转换 / 假名原样 / 拉丁原样 / 别名命中）。
    /// 运行：docker run --rm -v "$PWD":/src -w /src/tests/ArtistResolutionTests \
    ///         mcr.microsoft.com/dotnet/sdk:8.0 dotnet run -c Release
    /// </summary>
    internal static class Program
    {
        private static int _failures;

        private static int Main()
        {
            TestHanToTraditional();
            TestLatinPassthrough();
            TestKanaPassthrough();
            TestAliasHit();

            Console.WriteLine(_failures == 0
                ? "ALL TESTS PASSED"
                : _failures + " TEST(S) FAILED");
            return _failures == 0 ? 0 : 1;
        }

        private static void TestHanToTraditional()
        {
            var names = ArtistNamePolicy.Resolve("薛之谦", "天外来物", "天外来物", string.Empty);

            Check(names.Artist == "薛之謙", "han: artist 薛之谦 -> 薛之謙");
            Check(names.Album == "天外來物", "han: album 天外来物 -> 天外來物");
            Check(names.Track == "天外來物", "han: track 天外来物 -> 天外來物");
        }

        private static void TestLatinPassthrough()
        {
            var names = ArtistNamePolicy.Resolve("Aimer", "Penny Rain", "Penny Rain", string.Empty);

            Check(names.Artist == "Aimer", "latin: artist unchanged");
            Check(names.Album == "Penny Rain", "latin: album unchanged");
            Check(names.Track == "Penny Rain", "latin: track unchanged");
        }

        private static void TestKanaPassthrough()
        {
            // 艺术家含假名 → 三处全部原样，即使专辑/曲名含会被 s2t 改写的汉字。
            var names = ArtistNamePolicy.Resolve("遥か", "梦", "恋", string.Empty);

            Check(names.Artist == "遥か", "kana: artist 遥か unchanged (not 遙か)");
            Check(names.Album == "梦", "kana: album 梦 unchanged (not 夢)");
            Check(names.Track == "恋", "kana: track 恋 unchanged (not 戀)");
        }

        private static void TestAliasHit()
        {
            var aliases = "藤井风=Fujii Kaze";
            var names = ArtistNamePolicy.Resolve("藤井风", "梦想", "花", aliases);

            Check(names.Artist == "Fujii Kaze", "alias: artist replaced by Fujii Kaze");
            Check(names.Album == "梦想", "alias: latin artist leaves album unchanged");
            Check(names.Track == "花", "alias: latin artist leaves track unchanged");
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
