using System.IO.Compression;
using System.Text;
using OsuDualSync;
using Xunit;

namespace OsuDualSync.Tests;

public sealed class SyncTests : IDisposable
{
    private readonly string _tempDir;

    public SyncTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"OsuDualSync_Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void OsuString_RoundTrips_EmptyAsciiAndMultiByteUleb128()
    {
        string longUnicode = string.Concat(Enumerable.Repeat("測試收藏夾_日本語_★", 30));
        string[] inputs = { "", "aim", "if fc", "叠", longUnicode };

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            foreach (var s in inputs)
                StableDb.WriteOsuString(bw, s);
        }

        ms.Position = 0;
        using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);
        foreach (var expected in inputs)
        {
            Assert.Equal(expected, StableDb.ReadOsuString(br));
        }
    }

    [Fact]
    public void CollectionDb_RoundTrips_UnicodeAndDeduplicatedHashes()
    {
        string dbPath = Path.Combine(_tempDir, "collection.db");
        var original = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["叠"] = new(StringComparer.OrdinalIgnoreCase) { "ABCDEF0123456789", "abcdef0123456789", "1111222233334444" },
            ["if fc"] = new(StringComparer.OrdinalIgnoreCase) { "9999aaaa8888bbbb" },
            ["empty"] = new(StringComparer.OrdinalIgnoreCase),
        };

        StableDb.WriteCollectionDb(dbPath, 20250107, original);
        var (version, loaded) = StableDb.ReadCollectionDb(dbPath);

        Assert.Equal(20250107, version);
        Assert.Equal(3, loaded.Count);
        Assert.Equal(2, loaded["叠"].Count);
        Assert.Contains("abcdef0123456789", loaded["叠"]);
        Assert.Contains("1111222233334444", loaded["叠"]);
        Assert.Single(loaded["if fc"]);
        Assert.Empty(loaded["empty"]);
    }

    [Fact]
    public void MergeCollections_ComputesUnionAndAccurateCounts()
    {
        var stable = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["aim"] = new(StringComparer.OrdinalIgnoreCase) { "aaa", "bbb" },
            ["stableOnly"] = new(StringComparer.OrdinalIgnoreCase) { "ccc" },
        };
        var lazer = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["aim"] = new(StringComparer.OrdinalIgnoreCase) { "BBB", "ddd" },
            ["lazerOnly"] = new(StringComparer.OrdinalIgnoreCase) { "eee", "fff" },
        };

        var res = SyncEngine.MergeCollections(stable, lazer, syncLazerToStable: true, syncStableToLazer: true);

        Assert.Equal(3, res.Merged.Count);
        Assert.Equal(3, res.Merged["aim"].Count);
        Assert.Equal(1, res.AddedToStable);       // lazerOnly
        Assert.Equal(3, res.HashesAddedToStable); // ddd + eee + fff
        Assert.Equal(1, res.AddedToLazer);        // stableOnly
        Assert.Equal(2, res.HashesAddedToLazer);  // aaa + ccc
    }

    [Fact]
    public void BuildCliBatches_RespectsMaxCountAndMaxChars()
    {
        var files = Enumerable.Range(0, 10).Select(i => $@"E:\osu!lazer\OsuDualSync_Staging\map_{i:D2}.osz").ToList();

        var byCount = SyncEngine.BuildCliBatches(files, maxCount: 4, maxChars: 16000);
        Assert.Equal(3, byCount.Count);
        Assert.Equal(4, byCount[0].Count);
        Assert.Equal(4, byCount[1].Count);
        Assert.Equal(2, byCount[2].Count);

        var byChars = SyncEngine.BuildCliBatches(files, maxCount: 40, maxChars: 110);
        Assert.True(byChars.Count >= 4);
        Assert.All(byChars, b => Assert.True(b.Sum(f => f.Length + 3) <= 110 || b.Count == 1));
    }

    [Fact]
    public void HardlinkHelper_CreatesTrueHardlinkOnSameVolume()
    {
        string src = Path.Combine(_tempDir, "source.osu");
        string dst = Path.Combine(_tempDir, "sub", "linked.osu");
        File.WriteAllText(src, "osu file format v14");

        bool linked = HardlinkHelper.LinkOrCopy(src, dst);

        Assert.True(linked);
        Assert.True(File.Exists(dst));

        // Modifying source must be visible through hardlink (same underlying inode/MFT record)
        File.AppendAllText(src, "\n[Metadata]");
        Assert.Equal(File.ReadAllText(src), File.ReadAllText(dst));
    }

    [Fact]
    public void SanitizeFileName_RemovesInvalidCharsAndTrailingDots()
    {
        string result = HardlinkHelper.SanitizeFileName("12345 Artist: <Test> / Song? ...");
        Assert.DoesNotContain('<', result);
        Assert.DoesNotContain('>', result);
        Assert.DoesNotContain(':', result);
        Assert.DoesNotContain('/', result);
        Assert.DoesNotContain('?', result);
        Assert.False(result.EndsWith('.'));
        Assert.Equal("untitled", HardlinkHelper.SanitizeFileName("   ...   "));
    }

    [Fact]
    public void SyncConfig_PersistsLazerToStableModeEnumAsString()
    {
        string cfgPath = Path.Combine(_tempDir, "config.json");
        var cfg = new SyncConfig
        {
            LazerToStableMode = LazerToStableBeatmapMode.Osz,
            SyncScoresStableToLazer = false,
        };
        cfg.Save(cfgPath);

        string rawJson = File.ReadAllText(cfgPath);
        Assert.Contains("\"Osz\"", rawJson);

        var loaded = SyncConfig.LoadOrCreate(cfgPath);
        Assert.Equal(LazerToStableBeatmapMode.Osz, loaded.LazerToStableMode);
        Assert.False(loaded.SyncScoresStableToLazer);
    }

    [Fact]
    public void ExportLazerSetAsOsz_CreatesValidArchiveAndBlocksPathTraversal()
    {
        string lazerDir = Path.Combine(_tempDir, "lazer");
        string songsDir = Path.Combine(_tempDir, "Songs");

        string hash1 = "aa11223344556677889900aabbccddeeff00112233445566778899aabbccddee";
        string hash2 = "bb11223344556677889900aabbccddeeff00112233445566778899aabbccddee";
        string src1 = LazerDb.GetHashedFilePath(lazerDir, hash1);
        string src2 = LazerDb.GetHashedFilePath(lazerDir, hash2);
        Directory.CreateDirectory(Path.GetDirectoryName(src1)!);
        Directory.CreateDirectory(Path.GetDirectoryName(src2)!);
        File.WriteAllText(src1, "osu file format v14");
        File.WriteAllText(src2, "evil content");

        var set = new LazerBeatmapSetInfo(
            Guid.NewGuid(),
            123456,
            "Artist",
            "Title",
            false,
            new List<string> { "deadbeef" },
            new List<LazerFileEntry>
            {
                new("sub/map.osu", hash1),
                new("../../escape.txt", hash2),
                new("missing.mp3", "cc00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"),
            });

        var (oszName, added, missing) = SyncEngine.ExportLazerSetAsOsz(set, lazerDir, songsDir);

        Assert.Equal("123456 Artist - Title.osz", oszName);
        Assert.Equal(1, added);
        Assert.Equal(1, missing);

        string oszFullPath = Path.Combine(songsDir, oszName);
        Assert.True(File.Exists(oszFullPath));

        using var zip = ZipFile.OpenRead(oszFullPath);
        Assert.Single(zip.Entries);
        Assert.Equal("sub/map.osu", zip.Entries[0].FullName);
    }

    [Fact]
    public void SyncConfig_ExtractsStableExeFromRegistryCommand()
    {
        Assert.Equal(@"E:\osu!\osu!.exe", SyncConfig.ExtractExePathFromCommand("\"E:\\osu!\\osu!.exe\" \"%1\""));
        Assert.Equal(@"C:\Games\osu!\osu!.exe", SyncConfig.ExtractExePathFromCommand(@"C:\Games\osu!\osu!.exe %1"));
        Assert.Null(SyncConfig.ExtractExePathFromCommand(""));
    }

    [Fact]
    public void BeatmapSetDeduplication_MatchesPositiveOnlineIdAndFallsBackToMd5ForUnsubmitted()
    {
        var lazerOnlineIds = new HashSet<int> { 1503327 };
        var lazerMd5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "e0ceea80" };

        // Same OnlineID (1503327) with a different updated .osu MD5 must be treated as already present
        Assert.True(SyncEngine.IsStableFolderPresentInLazer(
            new[] { 1503327 }, new[] { "446137db" }, lazerOnlineIds, lazerMd5s));

        // Unsubmitted beatmap (OnlineID <= 0) must still rely on MD5 matching
        Assert.False(SyncEngine.IsStableFolderPresentInLazer(
            new[] { -1 }, new[] { "446137db" }, lazerOnlineIds, lazerMd5s));
        Assert.True(SyncEngine.IsStableFolderPresentInLazer(
            new[] { -1 }, new[] { "E0CEEA80" }, lazerOnlineIds, lazerMd5s));

        // Reverse direction: Lazer -> Stable also deduplicates by positive OnlineID
        Assert.True(SyncEngine.IsLazerSetPresentInStable(
            1503327, new[] { "446137db" }, new HashSet<int> { 1503327 }, new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
        Assert.False(SyncEngine.IsLazerSetPresentInStable(
            -1, new[] { "446137db" }, new HashSet<int> { 1503327 }, new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
    }

    [Fact]
    public void IsReplayPresentInLazer_MatchesFileSha256ScoreHashSha256AndBeatmapMd5Signature()
    {
        var ts = new DateTimeOffset(2026, 11, 30, 9, 30, 0, TimeSpan.Zero);
        var rep = new StableReplayHeader(
            @"E:\osu!\Data\r\test.osr",
            "aa11223344556677889900aabbccddeeff00112233445566778899aabbccddee",
            0, 20261118,
            "8b27b56e03fb615776d6df5eb43e1690",
            "-White_C-",
            "deadbeef0123456789abcdef01234567",
            5750870, 507, 0, ts.UtcTicks, ts);

        var emptySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emptyMap = new Dictionary<string, List<LazerScoreInfo>>(StringComparer.OrdinalIgnoreCase);

        // 1. Matches by Score.Files SHA-256
        Assert.True(SyncEngine.IsReplayPresentInLazer(
            rep,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rep.Sha256.ToUpperInvariant() },
            emptySet,
            emptyMap));

        // 2. Matches by Score.Hash SHA-256 (even if Files is empty)
        Assert.True(SyncEngine.IsReplayPresentInLazer(
            rep,
            emptySet,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rep.Sha256 },
            emptyMap));

        // 3. Matches by BeatmapInfo.MD5Hash + LegacyTotalScore + MaxCombo + Date signature (±3s)
        var scoresByMap = new Dictionary<string, List<LazerScoreInfo>>(StringComparer.OrdinalIgnoreCase)
        {
            [rep.BeatmapMd5] = new()
            {
                new LazerScoreInfo(rep.BeatmapMd5, "otherhash", ts.AddSeconds(2.5), 843594, 5750870, 507, new List<string>())
            }
        };
        Assert.True(SyncEngine.IsReplayPresentInLazer(rep, emptySet, emptySet, scoresByMap));

        // 4. Does not match when date/combo/score differ
        var mismatchMap = new Dictionary<string, List<LazerScoreInfo>>(StringComparer.OrdinalIgnoreCase)
        {
            [rep.BeatmapMd5] = new()
            {
                new LazerScoreInfo(rep.BeatmapMd5, "otherhash", ts.AddSeconds(10), 843594, 5750870, 507, new List<string>())
            }
        };
        Assert.False(SyncEngine.IsReplayPresentInLazer(rep, emptySet, emptySet, mismatchMap));
    }

    [Fact]
    public void BuildCliBatchesFromGroups_KeepsBeatmapWithDependentReplaysAndOrdersOszFirst()
    {
        var groups = new List<LazerImportGroup>
        {
            new(@"E:\staging\map1.osz", new List<string> { @"E:\r\m1_a.osr", @"E:\r\m1_b.osr" }),
            new(@"E:\staging\map2.osz", new List<string> { @"E:\r\m2_a.osr", @"E:\r\m2_b.osr" }),
            new(null, new List<string> { @"E:\r\indep_1.osr" }),
        };

        // maxCount=4 cannot hold both group1 (3 files) and group2 (3 files) in one batch,
        // so group2 must stay intact in batch 2 instead of splitting its .osz and .osr across batches.
        var (batches, deferred) = SyncEngine.BuildCliBatchesFromGroups(groups, maxCount: 4, maxChars: 16000);

        Assert.Empty(deferred);
        Assert.Equal(2, batches.Count);

        // Batch 1: map1.osz + m1_a.osr + m1_b.osr (osz before osr)
        Assert.Equal(new[] { @"E:\staging\map1.osz", @"E:\r\m1_a.osr", @"E:\r\m1_b.osr" }, batches[0]);

        // Batch 2: map2.osz + m2_a.osr + m2_b.osr + indep_1.osr (osz before osr)
        Assert.Equal(new[] { @"E:\staging\map2.osz", @"E:\r\m2_a.osr", @"E:\r\m2_b.osr", @"E:\r\indep_1.osr" }, batches[1]);
    }

    [Fact]
    public void BuildCliBatchesFromGroups_DefersOverflowReplaysForOversizedSingleBeatmapGroup()
    {
        var groups = new List<LazerImportGroup>
        {
            new(@"E:\staging\huge.osz", new List<string>
            {
                @"E:\r\1.osr", @"E:\r\2.osr", @"E:\r\3.osr", @"E:\r\4.osr", @"E:\r\5.osr"
            })
        };

        var (batches, deferred) = SyncEngine.BuildCliBatchesFromGroups(groups, maxCount: 4, maxChars: 16000);

        Assert.Single(batches);
        Assert.Equal(new[] { @"E:\staging\huge.osz", @"E:\r\1.osr", @"E:\r\2.osr", @"E:\r\3.osr" }, batches[0]);
        Assert.Equal(new[] { @"E:\r\4.osr", @"E:\r\5.osr" }, deferred);
    }

    [Fact]
    public void SyncState_TracksReplaySendAttemptsWithLegacyCompatibilityAndClear()
    {
        string statePath = Path.Combine(_tempDir, "state.json");
        var state = new SyncState();
        state.SentReplaySha256.Add("legacy_only_sha");
        state.ReplaySendAttempts["retried_sha"] = 2;
        state.SentReplaySha256.Add("retried_sha");
        state.Save(statePath);

        var loaded = SyncState.Load(statePath);
        Assert.Equal(1, loaded.GetReplaySendAttempts("legacy_only_sha"));
        Assert.Equal(2, loaded.GetReplaySendAttempts("retried_sha"));
        Assert.Equal(0, loaded.GetReplaySendAttempts("never_sent_sha"));

        int cleared = loaded.ClearSentReplays();
        Assert.Equal(2, cleared);
        Assert.Empty(loaded.SentReplaySha256);
        Assert.Empty(loaded.ReplaySendAttempts);
    }
}
