using System;
using System.Collections.Generic;
using Emby.Plugins.Lastfm.Lastfm;

namespace PendingScrobbleStoreTests
{
    /// <summary>
    /// PendingScrobbleStore 纯函数自测：去重、500 上限、按三元组删除、文件格式往返。
    /// 运行：docker run --rm -v "$PWD":/src -w /src/tests/PendingScrobbleStoreTests \
    ///         mcr.microsoft.com/dotnet/sdk:8.0 dotnet run -c Release
    /// </summary>
    internal static class Program
    {
        private static int _failures;

        private static int Main()
        {
            TestDeduplicate();
            TestCap();
            TestRemove();
            TestUpdateAttempts();
            TestRoundTrip();
            TestParseInvalid();

            Console.WriteLine(_failures == 0
                ? "ALL TESTS PASSED"
                : _failures + " TEST(S) FAILED");
            return _failures == 0 ? 0 : 1;
        }

        private static PendingScrobble New(string artist, string track, long timestamp, string album = "album", int duration = 200)
        {
            return new PendingScrobble
            {
                Artist = artist,
                Track = track,
                Album = album,
                Timestamp = timestamp,
                Duration = duration,
                Attempts = 0,
                AddedAt = timestamp + 10
            };
        }

        private static void TestDeduplicate()
        {
            var items = new List<PendingScrobble>();
            PendingScrobble dropped;

            Check(PendingScrobbleStore.AddCore(items, New("林俊杰", "谢幕", 100), 500, out dropped), "dedupe: first add succeeds");
            Check(items.Count == 1, "dedupe: count after first add is 1");

            Check(!PendingScrobbleStore.AddCore(items, New("林俊杰", "谢幕", 100), 500, out dropped), "dedupe: same triple is rejected");
            Check(items.Count == 1, "dedupe: duplicate does not grow list");

            Check(PendingScrobbleStore.AddCore(items, New("林俊杰", "谢幕", 101), 500, out dropped), "dedupe: different timestamp is allowed");
            Check(PendingScrobbleStore.AddCore(items, New("林俊杰", "茉莉雨", 100), 500, out dropped), "dedupe: different track is allowed");
            Check(items.Count == 3, "dedupe: final count is 3");
        }

        private static void TestCap()
        {
            var items = new List<PendingScrobble>();
            PendingScrobble dropped = null;

            for (var i = 0; i < 505; i++)
            {
                PendingScrobble lastDropped;
                PendingScrobbleStore.AddCore(items, New("artist", "track" + i, i), PendingScrobbleStore.MaxItems, out lastDropped);
                if (lastDropped != null)
                {
                    dropped = lastDropped;
                }
            }

            Check(items.Count == 500, "cap: list is capped at 500");
            Check(dropped != null && dropped.Track == "track4", "cap: oldest items 0..4 were dropped (last dropped=track4)");
            Check(items[0].Track == "track5", "cap: newest list starts at track5");
            Check(items[items.Count - 1].Track == "track504", "cap: newest item track504 retained");
        }

        private static void TestRemove()
        {
            var items = new List<PendingScrobble>();
            PendingScrobble dropped;
            PendingScrobbleStore.AddCore(items, New("A", "T1", 1), 500, out dropped);
            PendingScrobbleStore.AddCore(items, New("A", "T2", 2), 500, out dropped);
            PendingScrobbleStore.AddCore(items, New("B", "T1", 1), 500, out dropped);

            Check(!PendingScrobbleStore.RemoveCore(items, New("A", "T1", 99)), "remove: timestamp mismatch does not remove");
            Check(items.Count == 3, "remove: count unchanged after mismatch");

            Check(PendingScrobbleStore.RemoveCore(items, New("A", "T1", 1)), "remove: matching triple is removed");
            Check(items.Count == 2, "remove: count drops to 2");
            Check(items[0].Track == "T2", "remove: only the exact triple removed (B/T1 kept)");

            Check(!PendingScrobbleStore.RemoveCore(items, New("A", "T1", 1)), "remove: second removal returns false");
        }

        private static void TestUpdateAttempts()
        {
            var items = new List<PendingScrobble>();
            PendingScrobble dropped;
            PendingScrobbleStore.AddCore(items, New("A", "T1", 1), 500, out dropped);
            PendingScrobbleStore.AddCore(items, New("A", "T2", 2), 500, out dropped);

            Check(PendingScrobbleStore.UpdateAttemptsCore(items, New("A", "T2", 2), 3), "attempts: matching item updated");
            Check(items[1].Attempts == 3, "attempts: T2 attempts == 3");
            Check(items[0].Attempts == 0, "attempts: T1 untouched");

            Check(!PendingScrobbleStore.UpdateAttemptsCore(items, New("A", "T3", 3), 1), "attempts: missing item returns false");
        }

        private static void TestRoundTrip()
        {
            var items = new List<PendingScrobble>
            {
                New("林俊杰", "谢幕 \"Live\"", 1796122401, "专辑\\名", 282),
                New("Aimer", "残響散歌\n(tv size)", 1796122502, null, 0),
                New("测试", "tab\there", 1796122603, "", 1)
            };
            items[0].Attempts = 2;
            items[0].AddedAt = 1796122500;

            var json = PendingScrobbleStore.Serialize(items);
            Check(json.StartsWith("[", StringComparison.Ordinal) && json.EndsWith("]", StringComparison.Ordinal), "roundtrip: array shape");

            var parsed = PendingScrobbleStore.Parse(json);
            Check(parsed.Count == items.Count, "roundtrip: item count preserved");

            for (var i = 0; i < items.Count && i < parsed.Count; i++)
            {
                var a = items[i];
                var b = parsed[i];
                Check(a.Artist == b.Artist, "roundtrip[" + i + "]: artist");
                Check(a.Track == b.Track, "roundtrip[" + i + "]: track");
                Check((a.Album ?? string.Empty) == (b.Album ?? string.Empty), "roundtrip[" + i + "]: album");
                Check(a.Timestamp == b.Timestamp, "roundtrip[" + i + "]: timestamp");
                Check(a.Duration == b.Duration, "roundtrip[" + i + "]: duration");
                Check(a.Attempts == b.Attempts, "roundtrip[" + i + "]: attempts");
                Check(a.AddedAt == b.AddedAt, "roundtrip[" + i + "]: added_at");
            }

            var empty = PendingScrobbleStore.Serialize(new List<PendingScrobble>());
            Check(empty == "[]", "roundtrip: empty list serializes to []");
            Check(PendingScrobbleStore.Parse(empty).Count == 0, "roundtrip: [] parses to empty");
        }

        private static void TestParseInvalid()
        {
            Check(PendingScrobbleStore.Parse(null).Count == 0, "parse: null -> empty");
            Check(PendingScrobbleStore.Parse("").Count == 0, "parse: empty -> empty");
            Check(PendingScrobbleStore.Parse("not json").Count == 0, "parse: garbage -> empty");
            Check(PendingScrobbleStore.Parse("[{\"artist\":\"A\",\"track\":\"T\",\"timestamp\":1}]").Count == 1, "parse: minimal object accepted");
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
