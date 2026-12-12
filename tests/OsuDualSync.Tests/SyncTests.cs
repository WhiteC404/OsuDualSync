using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using OsuDualSync;
using Realms;
using Realms.Schema;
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
        if (OperatingSystem.IsLinux())
        {
            string longName = HardlinkHelper.SanitizeFileName(new string('曲', 120));
            Assert.Equal(new string('曲', 66), longName);
        }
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
                new(@"sub\map.osu", hash1),
                new("../../escape.txt", hash2),
                new(@"..\escape.txt", hash2),
                new("/rooted.osu", hash1),
                new(@"C:\absolute.osu", hash2),
                new("missing.mp3", "cc00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"),
            });

        var (oszName, added, missing) = SyncEngine.ExportLazerSetAsOsz(set, lazerDir, songsDir);

        Assert.Equal("123456 Artist - Title.osz", oszName);
        var expected = OperatingSystem.IsWindows()
            ? new[] { "sub/map.osu", "rooted.osu" }
            : new[] { "sub/map.osu" };
        Assert.Equal(expected.Length, added);
        Assert.Equal(1, missing);

        string oszFullPath = Path.Combine(songsDir, oszName);
        Assert.True(File.Exists(oszFullPath));

        using var zip = ZipFile.OpenRead(oszFullPath);
        Assert.Equal(expected, zip.Entries.Select(entry => entry.FullName));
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

    [Fact]
    public void CliOptions_ParsesFlagsCombinationsAndRejectsInvalidLaunchOrConfig()
    {
        var stable = CliOptions.Parse(new[] { "--launch", "Stable" });
        Assert.Null(stable.ValidationError);
        Assert.Equal("stable", stable.LaunchTarget);
        Assert.False(stable.HasCliAction);

        var resetAndLaunch = CliOptions.Parse(new[] { "--reset-sent-replays", "--launch", "lazer" });
        Assert.Null(resetAndLaunch.ValidationError);
        Assert.True(resetAndLaunch.ResetSentReplays);
        Assert.Equal("lazer", resetAndLaunch.LaunchTarget);
        Assert.False(resetAndLaunch.HasCliAction);

        var resetOnly = CliOptions.Parse(new[] { "--reset-sent-replays" });
        Assert.Null(resetOnly.ValidationError);
        Assert.True(resetOnly.ResetSentReplays);
        Assert.True(resetOnly.HasCliAction);

        var invalidLaunch = CliOptions.Parse(new[] { "--launch", "invalid" });
        Assert.NotNull(invalidLaunch.ValidationError);

        var missingLaunch = CliOptions.Parse(new[] { "--launch" });
        Assert.NotNull(missingLaunch.ValidationError);

        var missingConfig = CliOptions.Parse(new[] { "--config" });
        Assert.NotNull(missingConfig.ValidationError);

        var configFollowedByFlag = CliOptions.Parse(new[] { "--config", "--dry-run" });
        Assert.NotNull(configFollowedByFlag.ValidationError);

        var syncAndLaunch = CliOptions.Parse(new[] { "--sync", "--launch", "lazer" });
        Assert.NotNull(syncAndLaunch.ValidationError);

        var dryRunAndLaunch = CliOptions.Parse(new[] { "--dry-run", "--launch", "lazer" });
        Assert.NotNull(dryRunAndLaunch.ValidationError);

        var syncAndDryRun = CliOptions.Parse(new[] { "--sync", "--dry-run" });
        Assert.NotNull(syncAndDryRun.ValidationError);

        var conflictingLaunches = CliOptions.Parse(new[] { "--launch", "stable", "--launch", "lazer" });
        Assert.NotNull(conflictingLaunches.ValidationError);

        var unknownFlag = CliOptions.Parse(new[] { "--sync", "--dryrun" });
        Assert.NotNull(unknownFlag.ValidationError);
    }

    [Fact]
    public void SyncConfig_NormalizesUnsafeNumericValuesAndClonesIndependently()
    {
        var cfg = new SyncConfig
        {
            MaxBackupsToKeep = 0,
            MaxLazerCliBatchFiles = -5,
            LazerIpcWaitSeconds = -1,
            MaxReplaySendAttempts = 0,
            SyncCollectionsLazerToStable = true,
            SyncCollectionsStableToLazer = false,
        };

        cfg.NormalizeValues();

        Assert.Equal(1, cfg.MaxBackupsToKeep);
        Assert.Equal(2, cfg.MaxLazerCliBatchFiles);
        Assert.Equal(0, cfg.LazerIpcWaitSeconds);
        Assert.Equal(1, cfg.MaxReplaySendAttempts);

        var clone = cfg.Clone();
        cfg.StableDir = @"C:\mutated";
        cfg.SyncCollectionsStableToLazer = true;

        Assert.NotEqual(cfg.StableDir, clone.StableDir);
        Assert.False(clone.SyncCollectionsStableToLazer);
    }

    [Fact]
    public void SyncState_RecoversFromCorruptJsonWithWarningAndBackupAndSavesAtomically()
    {
        string statePath = Path.Combine(_tempDir, "state.json");
        File.WriteAllText(statePath, "{ broken json !!!");

        var warnings = new List<string>();
        var loaded = SyncState.Load(statePath, w => warnings.Add(w));

        Assert.NotEmpty(warnings);
        Assert.Empty(loaded.LazerSetToStableFolder);
        Assert.True(File.Exists(statePath + ".corrupt"));
        Assert.Equal("{ broken json !!!", File.ReadAllText(statePath + ".corrupt"));

        loaded.LazerSetToStableFolder["id1"] = "folder1";
        loaded.Save(statePath);

        Assert.False(File.Exists(statePath + ".tmp"));
        var reloaded = SyncState.Load(statePath, w => warnings.Add(w));
        Assert.Equal("folder1", reloaded.LazerSetToStableFolder["id1"]);
    }

    [Fact]
    public void ExportLazerSetAsOsz_DoesNotWriteEmptyArchiveWhenAllFilesMissing()
    {
        string lazerDir = Path.Combine(_tempDir, "lazer_empty");
        string songsDir = Path.Combine(_tempDir, "Songs_empty");

        var set = new LazerBeatmapSetInfo(
            Guid.NewGuid(),
            999999,
            "MissingArtist",
            "MissingTitle",
            false,
            new List<string> { "deadbeef" },
            new List<LazerFileEntry>
            {
                new("map.osu", "cc00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"),
            });

        var (oszName, added, missing) = SyncEngine.ExportLazerSetAsOsz(set, lazerDir, songsDir);

        Assert.Equal(string.Empty, oszName);
        Assert.Equal(0, added);
        Assert.Equal(1, missing);
        Assert.Empty(Directory.EnumerateFiles(songsDir));
    }

    [Fact]
    public void SanitizeFileName_PrefixesWindowsReservedDeviceNames()
    {
        Assert.Equal("_CON", HardlinkHelper.SanitizeFileName("CON"));
        Assert.Equal("_nul", HardlinkHelper.SanitizeFileName("nul"));
        Assert.Equal("_AUX.txt", HardlinkHelper.SanitizeFileName("AUX.txt"));
        Assert.Equal("_com1.osu", HardlinkHelper.SanitizeFileName("com1.osu"));
        Assert.Equal("_LPT9", HardlinkHelper.SanitizeFileName("LPT9"));
        Assert.Equal("CONSOLE", HardlinkHelper.SanitizeFileName("CONSOLE"));
        Assert.Equal("Song Name", HardlinkHelper.SanitizeFileName("Song Name ."));
        Assert.Equal("_CON", HardlinkHelper.SanitizeFileName("CON ."));
        Assert.Equal("a", HardlinkHelper.SanitizeFileName("a . . "));
        Assert.Equal("untitled", HardlinkHelper.SanitizeFileName(null));
    }

    [Fact]
    public void GetMonitoredOsuProcessNames_IncludesDefaultAndConfiguredExecutableNames()
    {
        var cfg = new SyncConfig
        {
            StableExe = @"E:\Games\osu!\osu!stable.exe",
            LazerExe = @"E:\Games\osulazer\osu!lazer.exe",
        };

        var names = SyncEngine.GetMonitoredOsuProcessNames(cfg);

        Assert.Contains("osu!", names);
        Assert.Contains("osu!stable", names);
        Assert.Contains("osu!lazer", names);
    }

    [Fact]
    public void Windows_PreservesStablePathsAndLazerShellLaunch()
    {
        if (!OperatingSystem.IsWindows()) return;

        string stable = Directory.CreateDirectory(Path.Combine(_tempDir, "Stable")).FullName;
        string lazer = Directory.CreateDirectory(Path.Combine(_tempDir, "Lazer")).FullName;
        File.WriteAllText(Path.Combine(stable, "osu!.db"), "");
        File.WriteAllText(Path.Combine(lazer, "client.realm"), "");
        string exe = Path.Combine(lazer, "osu!.exe");
        File.WriteAllText(exe, "");
        var cfg = new SyncConfig { StableDir = stable, LazerDataDir = lazer, LazerExe = exe };
        cfg.RefreshDetectedPaths();

        Assert.Equal(Path.Combine(stable, "osu!.exe"), cfg.StableExe);
        Assert.Equal(exe, cfg.LazerExe);
        Assert.Equal("osu!", Assert.Single(SyncEngine.GetMonitoredOsuProcessNames(cfg)));
        Assert.True(HardlinkHelper.TrySanitizeRelativePath(@"/sub\file.osu", out var relative));
        Assert.Equal(@"sub\file.osu", relative);
        Assert.Equal(new string('曲', 120), HardlinkHelper.SanitizeFileName(new string('曲', 120)));

        var plan = new SyncPlan();
        plan.PackedFolderOszPaths["Song"] = @"C:\New Map.osz";
        Assert.True(plan.PackedFolderOszPaths.ContainsKey("song"));
        var starts = new List<ProcessStartInfo>();
        var engine = new SyncEngine(cfg, _ => { });
        engine.LaunchLazer([], new SyncState(), new SyncPlan(), starts.Add);
        engine.LaunchLazer([@"C:\New Map.osz"], new SyncState(), plan, starts.Add);
        Assert.All(starts, start => Assert.Equal(exe, start.FileName));
        Assert.True(starts[0].UseShellExecute);
        Assert.Empty(starts[0].ArgumentList);
        Assert.False(starts[1].UseShellExecute);
        Assert.Equal(@"C:\New Map.osz", Assert.Single(starts[1].ArgumentList));
    }

    [Fact]
    public void Linux_DetectsWinelloAndLazerAndPassesImportPathsAsSeparateArguments()
    {
        if (!OperatingSystem.IsLinux()) return;

        string? dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        string? path = Environment.GetEnvironmentVariable("PATH");
        string stable = Directory.CreateDirectory(Path.Combine(_tempDir, "custom Stable!")).FullName;
        string lazer = Directory.CreateDirectory(Path.Combine(_tempDir, "custom Lazer")).FullName;
        string bin = Directory.CreateDirectory(Path.Combine(_tempDir, "test bin")).FullName;
        string config = Path.Combine(_tempDir, "config.json");
        File.WriteAllText(Path.Combine(stable, "osu!.db"), "");
        File.WriteAllText(Path.Combine(lazer, "client.realm"), "");
        foreach (var name in new[] { "osu-wine", "osu-lazer" })
        {
            var script = Path.Combine(bin, name);
            File.WriteAllText(script, """
                #!/bin/sh
                read -r pid name state ppid group session rest < /proc/self/stat
                [ "$session" = "$$" ] || exit 1
                printf '%s\n' "$PWD" "$@" > "$0.tmp" && mv "$0.tmp" "$0.out"
                """);
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        SyncConfig cfg;
        try
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", _tempDir);
            Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + path);
            cfg = SyncConfig.LoadOrCreate(config, onWarning: null, readOnly: true);
            Assert.False(File.Exists(config));
            Assert.Equal(Path.Combine(_tempDir, "osu-wine", "osu!"), cfg.StableDir);
            Assert.Equal(Path.Combine(_tempDir, "osu"), cfg.LazerDataDir);
            Assert.Equal(Path.Combine(_tempDir, "OsuDualSync", "OsuDualSync_state.json"), cfg.StateFile);
            Directory.CreateDirectory(Path.Combine(_tempDir, "osuconfig"));
            Directory.CreateDirectory(Path.Combine(_tempDir, "osu"));
            File.WriteAllText(Path.Combine(_tempDir, "osuconfig", "osupath"), stable + "\n");
            File.WriteAllText(Path.Combine(_tempDir, "osu", "storage.ini"), $"FullPath = \"{lazer}\"\n");
            cfg = SyncConfig.LoadOrCreate(config);
            Assert.Equal(stable, cfg.StableDir);
            Assert.Equal(lazer, cfg.LazerDataDir);
            Assert.Equal(Path.Combine(bin, "osu-wine"), cfg.StableExe);
            Assert.Equal(Path.Combine(bin, "osu-lazer"), cfg.LazerExe);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", dataHome);
            Environment.SetEnvironmentVariable("PATH", path);
        }

        var engine = new SyncEngine(cfg, _ => { });
        var imports = new List<string> { "/tmp/新 曲 (1).osz", "/tmp/$score's.osr" };
        engine.LaunchStable();
        engine.LaunchLazer(imports, new SyncState(), new SyncPlan());
        Assert.True(SpinWait.SpinUntil(() => File.Exists(cfg.StableExe + ".out") && File.Exists(cfg.LazerExe + ".out"), 3000));
        Assert.Equal(new[] { stable }, File.ReadAllLines(cfg.StableExe + ".out"));
        Assert.Equal(new[] { bin, imports[0], imports[1] }, File.ReadAllLines(cfg.LazerExe + ".out"));
    }

    [Fact]
    public void Linux_DataDirectoryAliasesShareOneMutexAndPreserveCase()
    {
        if (!OperatingSystem.IsLinux()) return;

        string data = Directory.CreateDirectory(Path.Combine(_tempDir, "Data")).FullName;
        string alias = Directory.CreateSymbolicLink(Path.Combine(_tempDir, "alias"), data).FullName;
        string stable = Directory.CreateDirectory(Path.Combine(data, "stable")).FullName;
        string lazer = Directory.CreateDirectory(Path.Combine(data, "lazer")).FullName;
        string other = Directory.CreateDirectory(Path.Combine(data, "Stable")).FullName;
        string lazerAlias = Directory.CreateSymbolicLink(Path.Combine(_tempDir, "lazer-link"), lazer).FullName;

        void WithLock(string stableDir, string lazerDir, Action<ProcessStartInfo> onStart)
        {
            var cfg = new SyncConfig { StableDir = stableDir, LazerDataDir = lazerDir, LazerExe = "mock" };
            new SyncEngine(cfg, _ => { }).LaunchLazer(["map.osz"], new SyncState(), new SyncPlan(), onStart);
        }

        WithLock(stable, lazer, _ =>
        {
            // Named mutexes are reentrant on the owning thread.
            Exception? conflict = null, independent = null;
            var contender = new Thread(() =>
            {
                conflict = Record.Exception(() => WithLock(Path.Combine(alias, "stable"), lazerAlias, _ => { }));
                independent = Record.Exception(() => WithLock(other, lazer, _ => { }));
            });
            contender.Start();
            Assert.True(contender.Join(5000));
            Assert.Contains("另一個 OsuDualSync", Assert.IsType<InvalidOperationException>(conflict).Message);
            Assert.Null(independent);
        });
    }

    [Theory]
    [InlineData(LazerToStableBeatmapMode.Hardlink)]
    [InlineData(LazerToStableBeatmapMode.Osz)]
    public void Linux_RejectsLinkedSourcesAndSkipsOverlongSetsBeforeWriting(LazerToStableBeatmapMode mode)
    {
        if (!OperatingSystem.IsLinux()) return;

        var cfg = new SyncConfig
        {
            StableDir = Directory.CreateDirectory(Path.Combine(_tempDir, "stable")).FullName,
            LazerDataDir = Directory.CreateDirectory(Path.Combine(_tempDir, "lazer")).FullName,
            StateFile = Path.Combine(_tempDir, "test_state.json"),
            StagingDir = Path.Combine(_tempDir, "staging"),
            LazerToStableMode = mode,
        };
        string hash = new('a', 64), linkHash = new('b', 64), parentHash = new('c', 64);
        string source = LazerDb.GetHashedFilePath(cfg.LazerDataDir, hash);
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, "beatmap");
        string outside = Directory.CreateDirectory(Path.Combine(_tempDir, "outside")).FullName;
        string external = Path.Combine(outside, parentHash);
        File.WriteAllText(external, "must not be exported");
        string link = LazerDb.GetHashedFilePath(cfg.LazerDataDir, linkHash);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        File.CreateSymbolicLink(link, external);
        string parent = Path.GetDirectoryName(LazerDb.GetHashedFilePath(cfg.LazerDataDir, parentHash))!;
        Directory.CreateDirectory(Path.GetDirectoryName(parent)!);
        Directory.CreateSymbolicLink(parent, outside);
        Assert.Throws<IOException>(() => HardlinkHelper.LinkOrCopy(link, Path.Combine(_tempDir, "direct")));

        string limit = new string('曲', 85);
        Assert.True(HardlinkHelper.TrySanitizeRelativePath(limit, out _));
        Assert.False(HardlinkHelper.TrySanitizeRelativePath(limit + "x", out _));
        Assert.False(HardlinkHelper.TrySanitizeRelativePath("CON." + new string('a', 251), out _));
        var plan = new SyncPlan();
        LazerBeatmapSetInfo AddSet(int id, params LazerFileEntry[] entries)
        {
            var set = new LazerBeatmapSetInfo(Guid.NewGuid(), id, "Artist", "Title", false, ["md5"], [.. entries]);
            plan.LazerSetsToHardlinkToStable.Add(set);
            return set;
        }
        AddSet(1, new LazerFileEntry("map.osu", linkHash));
        AddSet(2, new LazerFileEntry("map.osu", parentHash));
        AddSet(3, new("first.osu", hash), new(limit + "x/sub.osu", hash));
        var valid = AddSet(4, new LazerFileEntry(limit + "/map.osu", hash));
        var log = new List<string>();
        new SyncEngine(cfg, log.Add).Execute(plan, new SyncState(), dryRun: false, stageForLazer: false);

        Assert.Contains(log, line => line.Contains("255"));
        var saved = Assert.Single(SyncState.Load(cfg.StateFile).LazerSetToStableFolder);
        Assert.Equal(valid.Id.ToString(), saved.Key);
        string result = Assert.Single(Directory.EnumerateFileSystemEntries(Path.Combine(cfg.StableDir, "Songs")));
        Assert.Equal(saved.Value, Path.GetFileName(result));
        if (mode == LazerToStableBeatmapMode.Hardlink)
            Assert.Equal("beatmap", File.ReadAllText(Path.Combine(result, limit, "map.osu")));
        else
        {
            using var zip = ZipFile.OpenRead(result);
            Assert.Equal(limit + "/map.osu", Assert.Single(zip.Entries).FullName);
        }
    }

    [Fact]
    public void Linux_WineGameProcessBlocksWritesBeforeCleanup()
    {
        if (!OperatingSystem.IsLinux()) return;

        var names = SyncEngine.GetMonitoredOsuProcessNames();
        Assert.Contains("osu!.exe", names);
        Assert.Contains("osu.AppImage", names);
        string game = Path.Combine(_tempDir, "osu!.exe");
        File.Copy("/bin/sleep", game);
        using var process = Process.Start(game, "10")!;
        try
        {
            string staged = Path.Combine(_tempDir, "keep.osz");
            File.WriteAllText(staged, "keep");
            var cfg = new SyncConfig { StableDir = _tempDir, StagingDir = _tempDir, StateFile = Path.Combine(_tempDir, "state.json") };
            var engine = new SyncEngine(cfg, _ => { });
            var error = Assert.Throws<InvalidOperationException>(() => engine.Execute(new SyncPlan(), new SyncState(), dryRun: false));
            Assert.Contains("osu! 正在執行", error.Message);
            Assert.True(File.Exists(staged));
            Assert.False(File.Exists(cfg.StateFile));
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            process.WaitForExit();
        }
    }

    [Theory]
    [InlineData(20140608)] // Legacy format: entry size + byte AR/CS/HP/OD + no star pairs + extra Int16
    [InlineData(20240101)] // Pre-20250107: float AR/CS/HP/OD + double (0x0d) star pairs
    [InlineData(20250107)] // Modern: float AR/CS/HP/OD + float (0x0c) star pairs
    public void ReadOsuDb_ParsesAllSupportedFormatVersions(int version)
    {
        string dbPath = Path.Combine(_tempDir, $"osu_{version}.db");
        WriteSyntheticOsuDb(dbPath, version, "TestPlayer", new[]
        {
            ("ArtistA", "TitleA", "Insane", "AABBCCDD11223344AABBCCDD11223344", "map.osu", "100 ArtistA - TitleA", 1001, 100, (byte)0),
        });

        var (readVer, player, maps) = StableDb.ReadOsuDb(dbPath);

        Assert.Equal(version, readVer);
        Assert.Equal("TestPlayer", player);
        var m = Assert.Single(maps);
        Assert.Equal("ArtistA", m.Artist);
        Assert.Equal("TitleA", m.Title);
        Assert.Equal("Insane", m.DifficultyName);
        Assert.Equal("aabbccdd11223344aabbccdd11223344", m.Md5Hash);
        Assert.Equal("map.osu", m.OsuFileName);
        Assert.Equal("100 ArtistA - TitleA", m.FolderName);
        Assert.Equal(1001, m.BeatmapId);
        Assert.Equal(100, m.BeatmapSetId);
        Assert.Equal((byte)0, m.Mode);
    }

    [Fact]
    public void ReadOsuString_RejectsTruncatedStreamAndUleb128Overflow()
    {
        // Truncated payload: indicator 0x0b, length 10, only 3 bytes available
        using (var ms = new MemoryStream(new byte[] { 0x0b, 10, (byte)'a', (byte)'b', (byte)'c' }))
        using (var br = new BinaryReader(ms, Encoding.UTF8))
        {
            Assert.Throws<EndOfStreamException>(() => StableDb.ReadOsuString(br));
        }

        // 6-byte ULEB128 (exceeds 5 bytes)
        using (var ms = new MemoryStream(new byte[] { 0x0b, 0x80, 0x80, 0x80, 0x80, 0x80, 0x01 }))
        using (var br = new BinaryReader(ms, Encoding.UTF8))
        {
            Assert.Throws<InvalidDataException>(() => StableDb.ReadOsuString(br));
        }

        // 5-byte ULEB128 overflowing signed Int32 (0x80000000)
        using (var ms = new MemoryStream(new byte[] { 0x0b, 0x80, 0x80, 0x80, 0x80, 0x08 }))
        using (var br = new BinaryReader(ms, Encoding.UTF8))
        {
            Assert.Throws<InvalidDataException>(() => StableDb.ReadOsuString(br));
        }
    }

    [Fact]
    public void ReadScoresDb_ParsesNormalAndTargetPracticeModBranch()
    {
        string scoresPath = Path.Combine(_tempDir, "scores.db");
        using (var fs = File.Create(scoresPath))
        using (var bw = new BinaryWriter(fs, Encoding.UTF8))
        {
            bw.Write(20261118); // version
            bw.Write(1);        // 1 beatmap
            StableDb.WriteOsuString(bw, "11223344556677889900aabbccddeeff");
            bw.Write(2);        // 2 scores

            // Score 1: Target Practice mod (1 << 23) includes trailing double
            WriteSyntheticScoreEntry(bw, 0, 20261118, "11223344556677889900aabbccddeeff", "Player1", "rep_tp_md5", 123456, 200, 1 << 23, 639000000000000000L, 9001L, targetPracticeExtra: 0.985);
            // Score 2: Normal score without Target Practice
            WriteSyntheticScoreEntry(bw, 0, 20261118, "11223344556677889900aabbccddeeff", "Player1", "rep_norm_md5", 654321, 500, 0, 639000000100000000L, 9002L);
        }

        var (version, scores) = StableDb.ReadScoresDb(scoresPath);

        Assert.Equal(20261118, version);
        Assert.Equal(2, scores.Count);
        Assert.Equal("rep_tp_md5", scores[0].ReplayMd5);
        Assert.Equal(123456, scores[0].TotalScore);
        Assert.Equal(1 << 23, scores[0].Mods);
        Assert.Equal("rep_norm_md5", scores[1].ReplayMd5);
        Assert.Equal(654321, scores[1].TotalScore);
        Assert.Equal(9002L, scores[1].OnlineScoreId);
    }

    [Fact]
    public void ScanReplays_ParsesOsrSkipsTruncatedAndInvalidatesCacheOnChange()
    {
        StableDb.ClearReplayCache();
        string dataR = Path.Combine(_tempDir, "Data", "r");
        Directory.CreateDirectory(dataR);

        string validOsr = Path.Combine(dataR, "valid.OSR");
        string badOsr = Path.Combine(dataR, "truncated.osr");
        File.WriteAllBytes(badOsr, new byte[10]);

        var ts = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        WriteSyntheticOsr(validOsr, "aabbccdd11223344aabbccdd11223344", "Tester", "repmd5_1", 100000, 150, ts.UtcTicks);

        var first = StableDb.ScanReplays(dataR);
        var r1 = Assert.Single(first);
        Assert.Equal(100000, r1.TotalScore);
        Assert.Equal(150, r1.MaxCombo);
        Assert.Equal("aabbccdd11223344aabbccdd11223344", r1.BeatmapMd5);
        Assert.Equal(ts, r1.TimestampUtc);

        // Second scan hits cache
        var second = StableDb.ScanReplays(dataR);
        Assert.Equal(r1.Sha256, Assert.Single(second).Sha256);

        // Modify file size and timestamp -> cache must refresh
        WriteSyntheticOsr(validOsr, "aabbccdd11223344aabbccdd11223344", "TesterUpdated", "repmd5_2", 250000, 320, ts.AddMinutes(5).UtcTicks);
        File.SetLastWriteTimeUtc(validOsr, DateTime.UtcNow.AddSeconds(5));

        var third = StableDb.ScanReplays(dataR);
        var r3 = Assert.Single(third);
        Assert.Equal(250000, r3.TotalScore);
        Assert.NotEqual(r1.Sha256, r3.Sha256);

        // Corrupt the previously valid file -> stale cache entry must be dropped, not returned
        File.WriteAllBytes(validOsr, new byte[40]);
        File.SetLastWriteTimeUtc(validOsr, DateTime.UtcNow.AddSeconds(10));
        Assert.Empty(StableDb.ScanReplays(dataR));

        // Delete file -> scan returns empty cleanly
        File.Delete(validOsr);
        Assert.Empty(StableDb.ScanReplays(dataR));
    }

    [Fact]
    public void LazerDb_ReadsDynamicRealmMergesCollectionsAndPreservesSchemaVersion()
    {
        string lazerDir = Path.Combine(_tempDir, "lazer_realm_test");
        string stableDir = Path.Combine(_tempDir, "stable_realm_test");
        Directory.CreateDirectory(lazerDir);
        Directory.CreateDirectory(stableDir);

        string realmPath = Path.Combine(lazerDir, "client.realm");
        Guid activeSetId = Guid.NewGuid();
        Guid deletedSetId = Guid.NewGuid();
        CreateSyntheticLazerRealm(realmPath, schemaVersion: 52, activeSetId, deletedSetId);

        Assert.Equal(52UL, LazerDb.ProbeOnDiskSchemaVersion(realmPath));

        var snap = LazerDb.ReadSnapshot(realmPath);
        var activeSet = Assert.Single(snap.BeatmapSets);
        Assert.Equal(activeSetId, activeSet.Id);
        Assert.Equal(777, activeSet.OnlineId);
        Assert.Equal("LazerArtist", activeSet.Artist);
        Assert.Equal("LazerTitle", activeSet.Title);
        Assert.Contains("11111111111111111111111111111111", snap.AllBeatmapMd5);

        var activeScore = Assert.Single(snap.Scores);
        Assert.Equal("11111111111111111111111111111111", activeScore.BeatmapMd5);
        Assert.Equal(500000L, activeScore.LegacyTotalScore);
        Assert.Equal(250, activeScore.MaxCombo);

        Assert.Single(snap.Collections);
        Assert.Contains("11111111111111111111111111111111", snap.Collections["Fav"]);

        // Merge collections and verify SchemaVersion remains 52
        var merged = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["Fav"] = new(StringComparer.OrdinalIgnoreCase) { "11111111111111111111111111111111", "22222222222222222222222222222222" },
            ["NewCol"] = new(StringComparer.OrdinalIgnoreCase) { "33333333333333333333333333333333" },
        };
        var (addedCols, addedHashes) = LazerDb.MergeCollectionsToRealm(realmPath, merged);

        Assert.Equal(1, addedCols);
        Assert.Equal(2, addedHashes);
        Assert.Equal(52UL, LazerDb.ProbeOnDiskSchemaVersion(realmPath));

        var after = LazerDb.ReadSnapshot(realmPath);
        Assert.Equal(2, after.Collections.Count);
        Assert.Equal(2, after.Collections["Fav"].Count);
        Assert.Single(after.Collections["NewCol"]);

        // Verify shared RunRealmWriteCopyVerification works end-to-end
        StableDb.WriteCollectionDb(
            Path.Combine(stableDir, "collection.db"),
            20250107,
            new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
            {
                ["StableCol"] = new(StringComparer.OrdinalIgnoreCase) { "44444444444444444444444444444444" },
            });

        var verifyLogs = new List<string>();
        SyncEngine.RunRealmWriteCopyVerification(
            new SyncConfig { StableDir = stableDir, LazerDataDir = lazerDir },
            verifyLogs.Add);
        Assert.Contains(verifyLogs, l => l.Contains("[驗證通過]"));
    }

    [Fact]
    public void SyncEngine_EndToEnd_HandlesHardlinkEmptyExportPathGuardStagingCleanupAndBackupSafety()
    {
        string stableDir = Path.Combine(_tempDir, "e2e_stable");
        string lazerDir = Path.Combine(_tempDir, "e2e_lazer");
        string songsDir = Path.Combine(stableDir, "Songs");
        string backupDir = Path.Combine(_tempDir, "e2e_backups");
        string stagingDir = Path.Combine(_tempDir, "e2e_staging");
        string stateFile = Path.Combine(_tempDir, "e2e_state.json");

        Directory.CreateDirectory(songsDir);
        Directory.CreateDirectory(lazerDir);
        Directory.CreateDirectory(stagingDir);

        // Put a real existing backup slot to ensure empty backup doesn't prune it
        string oldBackup = Path.Combine(backupDir, "20260101_000000_000");
        Directory.CreateDirectory(oldBackup);
        File.WriteAllText(Path.Combine(oldBackup, "collection.db"), "old");

        // Put a stale .osz in staging to verify cleanup even when stageForLazer == false
        string staleOsz = Path.Combine(stagingDir, "stale.osz");
        File.WriteAllText(staleOsz, "stale");

        // Create a valid Stable beatmap folder and an evil path-traversal folder outside Songs
        string validFolder = Path.Combine(songsDir, "500 StableArtist - StableTitle");
        Directory.CreateDirectory(validFolder);
        File.WriteAllText(Path.Combine(validFolder, "diff.osu"), "osu file format v14");

        string outsideEscapeDir = Path.Combine(stableDir, "escape_target");
        Directory.CreateDirectory(outsideEscapeDir);
        File.WriteAllText(Path.Combine(outsideEscapeDir, "evil.osu"), "evil");
        if (OperatingSystem.IsLinux())
        {
            Directory.CreateDirectory(Path.Combine(stableDir, "songs", "sibling"));
            Directory.CreateSymbolicLink(Path.Combine(songsDir, "linked"), outsideEscapeDir);
            Directory.CreateDirectory(Path.Combine(songsDir, "nested"));
            File.CreateSymbolicLink(Path.Combine(songsDir, "nested", "link.osu"), Path.Combine(outsideEscapeDir, "evil.osu"));
        }

        WriteSyntheticOsuDb(Path.Combine(stableDir, "osu!.db"), 20250107, "Player", new[]
        {
            ("StableArtist", "StableTitle", "Hard", "aaaa0000000000000000000000000001", "diff.osu", "500 StableArtist - StableTitle", 5001, 500, (byte)0),
            ("EvilArtist", "EvilTitle", "Evil", "aaaa0000000000000000000000000002", "evil.osu", @"..\escape_target", 5002, 501, (byte)0),
            ("DotSlashArtist", "DotSlashTitle", "Dot", "aaaa0000000000000000000000000003", "diff.osu", "./", 5003, 502, (byte)0),
            ("Other", "Sibling", "Hard", "aaaa0000000000000000000000000004", "diff.osu", "../songs/sibling", 5004, 503, (byte)0),
            ("Other", "Link", "Hard", "aaaa0000000000000000000000000005", "evil.osu", "linked", 5005, 504, (byte)0),
            ("Other", "Nested", "Hard", "aaaa0000000000000000000000000006", "link.osu", "nested", 5006, 505, (byte)0),
        });

        // Create Lazer realm with 2 active beatmapsets: 1 with real file on disk, 1 with missing file
        string realmPath = Path.Combine(lazerDir, "client.realm");
        Guid goodSetId = Guid.NewGuid();
        Guid missingFilesSetId = Guid.NewGuid();
        string realHash = "1234567890abcdef1234567890abcdef1234567890abcdef1234567890abcdef";
        string realFilePath = LazerDb.GetHashedFilePath(lazerDir, realHash);
        Directory.CreateDirectory(Path.GetDirectoryName(realFilePath)!);
        File.WriteAllText(realFilePath, "lazer beatmap content");

        CreateSyntheticLazerRealmForE2E(realmPath, goodSetId, realHash, missingFilesSetId);

        var cfg = new SyncConfig
        {
            StableDir = stableDir,
            StableExe = Path.Combine(stableDir, "nonexistent_test_stable.exe"),
            LazerDataDir = lazerDir,
            LazerExe = Path.Combine(lazerDir, "nonexistent_test_lazer.exe"),
            BackupDir = backupDir,
            StagingDir = stagingDir,
            StateFile = stateFile,
            SyncBeatmapsLazerToStable = true,
            LazerToStableMode = LazerToStableBeatmapMode.Hardlink,
            SyncBeatmapsStableToLazer = true,
            SyncScoresStableToLazer = false,
            SyncCollectionsLazerToStable = true,
            SyncCollectionsStableToLazer = false, // Stable has no collection.db yet -> triggers empty backup guard
            MaxBackupsToKeep = 1,
        };
        cfg.NormalizeValues();

        var state = new SyncState();
        // Self-directory state entry ("./") must NOT trick Analyze into skipping goodSetId
        state.LazerSetToStableFolder[goodSetId.ToString()] = "./";
        var engine = new SyncEngine(cfg, _ => { });
        var plan = engine.Analyze(state);

        // Path traversal folder must NOT be queued
        var s2l = Assert.Single(plan.StableFoldersToPackForLazer);
        Assert.Equal("500 StableArtist - StableTitle", s2l.FolderName);
        Assert.Equal(2, plan.LazerSetsToHardlinkToStable.Count);
        Assert.Equal(1, plan.CollectionsAddedToStable);

        // Execute with stageForLazer: false (simulates --launch stable)
        var queue = engine.Execute(plan, state, dryRun: false, stageForLazer: false);
        Assert.Empty(queue);

        // Stale staging file must be cleaned even when stageForLazer == false
        Assert.False(File.Exists(staleOsz));

        // Good Lazer set hardlinked & recorded; all-missing set skipped & NOT recorded
        Assert.True(state.LazerSetToStableFolder.ContainsKey(goodSetId.ToString()));
        Assert.False(state.LazerSetToStableFolder.ContainsKey(missingFilesSetId.ToString()));
        string restoredFile = Path.Combine(songsDir, state.LazerSetToStableFolder[goodSetId.ToString()], "good.osu");
        Assert.True(File.Exists(restoredFile));

        // Stable collection.db created, AND existing oldBackup was NOT pruned because no pre-existing collection.db existed to back up
        Assert.True(File.Exists(Path.Combine(stableDir, "collection.db")));
        Assert.True(Directory.Exists(oldBackup));
    }

    [Fact]
    public void SyncEngine_EndToEnd_OszModeSkipsEmptySetAndPrunesOldBackupsWhenTargetDbExists()
    {
        string stableDir = Path.Combine(_tempDir, "e2e_osz_stable");
        string lazerDir = Path.Combine(_tempDir, "e2e_osz_lazer");
        string songsDir = Path.Combine(stableDir, "Songs");
        string backupDir = Path.Combine(_tempDir, "e2e_osz_backups");
        string stagingDir = Path.Combine(_tempDir, "e2e_osz_staging");
        string stateFile = Path.Combine(_tempDir, "e2e_osz_state.json");

        Directory.CreateDirectory(songsDir);
        Directory.CreateDirectory(lazerDir);

        // Pre-existing collection.db + 2 old backups with MaxBackupsToKeep = 1 -> backup should create a new slot and prune older ones
        StableDb.WriteCollectionDb(
            Path.Combine(stableDir, "collection.db"),
            20250107,
            new Dictionary<string, HashSet<string>>(StringComparer.Ordinal));
        string oldBackup1 = Path.Combine(backupDir, "20250101_000000_000");
        string oldBackup2 = Path.Combine(backupDir, "20250102_000000_000");
        string unrelatedDir = Path.Combine(backupDir, "manual_keep");
        Directory.CreateDirectory(oldBackup1);
        Directory.CreateDirectory(oldBackup2);
        Directory.CreateDirectory(unrelatedDir);

        WriteSyntheticOsuDb(Path.Combine(stableDir, "osu!.db"), 20250107, "Player", Array.Empty<(string, string, string, string, string, string, int, int, byte)>());

        string realmPath = Path.Combine(lazerDir, "client.realm");
        Guid goodSetId = Guid.NewGuid();
        Guid missingSetId = Guid.NewGuid();
        string realHash = "abcdef1234567890abcdef1234567890abcdef1234567890abcdef1234567890";
        string realFilePath = LazerDb.GetHashedFilePath(lazerDir, realHash);
        Directory.CreateDirectory(Path.GetDirectoryName(realFilePath)!);
        File.WriteAllText(realFilePath, "lazer beatmap content");

        CreateSyntheticLazerRealmForE2E(realmPath, goodSetId, realHash, missingSetId);

        var cfg = new SyncConfig
        {
            StableDir = stableDir,
            StableExe = Path.Combine(stableDir, "nonexistent_test_stable.exe"),
            LazerDataDir = lazerDir,
            LazerExe = Path.Combine(lazerDir, "nonexistent_test_lazer.exe"),
            BackupDir = backupDir,
            StagingDir = stagingDir,
            StateFile = stateFile,
            SyncBeatmapsLazerToStable = true,
            LazerToStableMode = LazerToStableBeatmapMode.Osz,
            SyncBeatmapsStableToLazer = false,
            SyncScoresStableToLazer = false,
            SyncCollectionsLazerToStable = true,
            SyncCollectionsStableToLazer = false,
            MaxBackupsToKeep = 1,
        };
        cfg.NormalizeValues();

        var state = new SyncState();
        var engine = new SyncEngine(cfg, _ => { });
        var plan = engine.Analyze(state);
        engine.Execute(plan, state, dryRun: false, stageForLazer: false);

        // Good set exported as .osz & recorded; all-missing set produced no .osz & was NOT recorded
        Assert.True(state.LazerSetToStableFolder.ContainsKey(goodSetId.ToString()));
        Assert.False(state.LazerSetToStableFolder.ContainsKey(missingSetId.ToString()));
        var oszFiles = Directory.GetFiles(songsDir, "*.osz");
        var exportedOsz = Assert.Single(oszFiles);
        Assert.Equal(state.LazerSetToStableFolder[goodSetId.ToString()], Path.GetFileName(exportedOsz));

        // Backup rotation: exactly 1 newest timestamped backup slot kept; old timestamped slots pruned, unrelated dir preserved
        Assert.True(Directory.Exists(unrelatedDir));
        var remainingBackups = Directory.GetDirectories(backupDir)
            .Where(d => !string.Equals(d, unrelatedDir, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var keptBackup = Assert.Single(remainingBackups);
        Assert.NotEqual(oldBackup1, keptBackup);
        Assert.NotEqual(oldBackup2, keptBackup);
        Assert.True(File.Exists(Path.Combine(keptBackup, "collection.db")));
    }

    [Fact]
    public void LaunchLazer_PersistsReplayAttemptsPerBatchAndRecoversCleanlyOnMidBatchFailure()
    {
        string stateFile = Path.Combine(_tempDir, "launch_state.json");
        var cfg = new SyncConfig
        {
            LazerExe = Path.Combine(_tempDir, "fake_lazer.exe"),
            StateFile = stateFile,
            MaxLazerCliBatchFiles = 2,
            LazerIpcWaitSeconds = 0,
        };

        var ts = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var rep1 = new StableReplayHeader(@"E:\r\1.osr", "sha_batch1", 0, 20261118, "md5_1", "P", "rm1", 1000, 10, 0, ts.UtcTicks, ts);
        var rep2 = new StableReplayHeader(@"E:\r\2.osr", "sha_deferred", 0, 20261118, "md5_1", "P", "rm2", 2000, 20, 0, ts.UtcTicks, ts);
        var rep3 = new StableReplayHeader(@"E:\r\3.osr", "sha_batch2", 0, 20261118, "md5_2", "P", "rm3", 3000, 30, 0, ts.UtcTicks, ts);

        var plan = new SyncPlan();
        plan.StableReplaysToImportToLazer.AddRange(new[] { rep1, rep2, rep3 });
        plan.PackedFolderOszPaths["map1"] = @"E:\staging\map1.osz";
        plan.ReplaysByQueuedFolder["map1"] = new List<StableReplayHeader> { rep1, rep2 };

        var importFiles = new List<string> { @"E:\staging\map1.osz", rep1.FilePath, rep2.FilePath, rep3.FilePath };
        var state = new SyncState();
        var engine = new SyncEngine(cfg, _ => { });

        var dispatchedBatches = new List<List<string>>();
        int callCount = 0;

        // Batch 1 succeeds ([map1.osz, 1.osr], with 2.osr deferred due to maxBatchFiles=2); Batch 2 ([3.osr]) throws
        Assert.Throws<InvalidOperationException>(() =>
            engine.LaunchLazer(importFiles, state, plan, psi =>
            {
                callCount++;
                dispatchedBatches.Add(psi.ArgumentList.ToList());
                if (callCount == 2)
                    throw new InvalidOperationException("Simulated IPC failure on batch 2");
            }));

        Assert.Equal(2, dispatchedBatches.Count);
        Assert.Equal(new[] { @"E:\staging\map1.osz", @"E:\r\1.osr" }, dispatchedBatches[0]);
        Assert.Equal(new[] { @"E:\r\3.osr" }, dispatchedBatches[1]);

        // Reload state from disk: batch 1's replay MUST already be persisted; deferred & failed batch 2 replays MUST NOT
        var persisted = SyncState.Load(stateFile);
        Assert.Equal(1, persisted.GetReplaySendAttempts("sha_batch1"));
        Assert.Equal(0, persisted.GetReplaySendAttempts("sha_deferred"));
        Assert.Equal(0, persisted.GetReplaySendAttempts("sha_batch2"));
    }

    [Fact]
    public void SyncConfig_PreservesValidExplicitLazerDirAndRecoversFromCorruptConfig()
    {
        string customLazerDir = Path.Combine(_tempDir, "custom_lazer");
        Directory.CreateDirectory(customLazerDir);
        File.WriteAllBytes(Path.Combine(customLazerDir, "client.realm"), Array.Empty<byte>());

        var cfg = new SyncConfig { LazerDataDir = customLazerDir };
        cfg.RefreshDetectedPaths();
        Assert.Equal(customLazerDir, cfg.LazerDataDir);

        string corruptCfgPath = Path.Combine(_tempDir, "corrupt_config.json");
        File.WriteAllText(corruptCfgPath, "{ invalid config json");
        var warnings = new List<string>();

        var recovered = SyncConfig.LoadOrCreate(corruptCfgPath, warnings.Add);

        Assert.NotEmpty(warnings);
        Assert.True(File.Exists(corruptCfgPath + ".corrupt"));
        Assert.Equal("{ invalid config json", File.ReadAllText(corruptCfgPath + ".corrupt"));
        Assert.Equal(LazerToStableBeatmapMode.Hardlink, recovered.LazerToStableMode);
        Assert.True(recovered.MaxBackupsToKeep >= 1);
    }

    [Fact]
    public void BlankCollectionNames_AreSkippedForLazerMergeAndRealmWrite()
    {
        var stable = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            [""] = new(StringComparer.OrdinalIgnoreCase) { "aaaa" },
            ["   "] = new(StringComparer.OrdinalIgnoreCase) { "bbbb" },
            ["ValidCol"] = new(StringComparer.OrdinalIgnoreCase) { "cccc" },
        };
        var lazer = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        var merged = SyncEngine.MergeCollections(stable, lazer, syncLazerToStable: true, syncStableToLazer: true);
        Assert.Equal(1, merged.AddedToLazer);
        Assert.Equal(1, merged.HashesAddedToLazer);

        string realmPath = Path.Combine(_tempDir, "blank_col.realm");
        CreateSyntheticLazerRealm(realmPath, schemaVersion: 52, Guid.NewGuid(), Guid.NewGuid());

        var (addedCols, addedHashes) = LazerDb.MergeCollectionsToRealm(realmPath, merged.Merged);
        Assert.Equal(1, addedCols);
        Assert.Equal(1, addedHashes);

        // Running again must not create duplicate blank rows
        var (addedCols2, addedHashes2) = LazerDb.MergeCollectionsToRealm(realmPath, merged.Merged);
        Assert.Equal(0, addedCols2);
        Assert.Equal(0, addedHashes2);
    }

    [Fact]
    public void RunRealmWriteCopyVerification_ExecutesSyntheticProbeWhenAlreadySynced()
    {
        string lazerDir = Path.Combine(_tempDir, "probe_lazer");
        string stableDir = Path.Combine(_tempDir, "probe_stable");
        Directory.CreateDirectory(lazerDir);
        Directory.CreateDirectory(stableDir);

        string realmPath = Path.Combine(lazerDir, "client.realm");
        CreateSyntheticLazerRealm(realmPath, schemaVersion: 52, Guid.NewGuid(), Guid.NewGuid());

        // Stable collections match Lazer identically -> triggers synthetic probe write
        StableDb.WriteCollectionDb(
            Path.Combine(stableDir, "collection.db"),
            20250107,
            new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
            {
                ["Fav"] = new(StringComparer.OrdinalIgnoreCase) { "11111111111111111111111111111111" },
            });

        var logs = new List<string>();
        SyncEngine.RunRealmWriteCopyVerification(
            new SyncConfig { StableDir = stableDir, LazerDataDir = lazerDir },
            logs.Add);

        Assert.Contains(logs, l => l.Contains("合成探針寫入"));
        Assert.Contains(logs, l => l.Contains("[驗證通過]"));
        Assert.Equal(52UL, LazerDb.ProbeOnDiskSchemaVersion(realmPath));
        // Original client.realm must remain completely untouched
        Assert.Single(LazerDb.ReadSnapshot(realmPath).Collections);
    }

    [Fact]
    public void LazerDb_GetHashedFilePath_ValidatesHexAndRejectsTraversal()
    {
        string lazerDir = Path.Combine(_tempDir, "lazer_hash");
        string valid = LazerDb.GetHashedFilePath(lazerDir, "AB12cd34ef");
        Assert.Equal(Path.Combine(lazerDir, "files", "a", "ab", "ab12cd34ef"), valid);

        Assert.Throws<ArgumentException>(() => LazerDb.GetHashedFilePath(lazerDir, ""));
        Assert.Throws<ArgumentException>(() => LazerDb.GetHashedFilePath(lazerDir, "a"));
        Assert.Throws<ArgumentException>(() => LazerDb.GetHashedFilePath(lazerDir, "../evil"));
        Assert.Throws<ArgumentException>(() => LazerDb.GetHashedFilePath(lazerDir, "zz123456"));
        Assert.Throws<ArgumentException>(() => LazerDb.GetHashedFilePath(lazerDir, @"aa\..\..\secret"));
    }

    [Fact]
    public void ReadScoresDb_ParsesLegacyOnlineScoreIdAcrossVersions()
    {
        string scoresPath = Path.Combine(_tempDir, "legacy_scores.db");
        using (var fs = File.Create(scoresPath))
        using (var bw = new BinaryWriter(fs, Encoding.UTF8))
        {
            bw.Write(20261118);
            bw.Write(1);
            StableDb.WriteOsuString(bw, "11223344556677889900aabbccddeeff");
            bw.Write(3);

            // Pre-20121008: no onlineScoreId field
            WriteSyntheticScoreEntry(bw, 0, 20121007, "11223344556677889900aabbccddeeff", "Old1", "rep_old1", 10000, 100, 0, 635000000000000000L, 0L);
            // 20121008..20140720: Int32 onlineScoreId
            WriteSyntheticScoreEntry(bw, 0, 20140101, "11223344556677889900aabbccddeeff", "Old2", "rep_old2", 20000, 200, 0, 635100000000000000L, 12345678L);
            // >= 20140721: Int64 onlineScoreId
            WriteSyntheticScoreEntry(bw, 0, 20261118, "11223344556677889900aabbccddeeff", "New1", "rep_new1", 30000, 300, 0, 639000000000000000L, 5_000_000_000L);
        }

        var (_, scores) = StableDb.ReadScoresDb(scoresPath);
        Assert.Equal(3, scores.Count);
        Assert.Equal(0L, scores[0].OnlineScoreId);
        Assert.Equal(12345678L, scores[1].OnlineScoreId);
        Assert.Equal(5_000_000_000L, scores[2].OnlineScoreId);
    }

    [Fact]
    public void MaxComboAbove32767_ParsesAsUnsignedUshortInScoresDbAndOsr()
    {
        const int highCombo = 40000;
        string scoresPath = Path.Combine(_tempDir, "high_combo_scores.db");
        using (var fs = File.Create(scoresPath))
        using (var bw = new BinaryWriter(fs, Encoding.UTF8))
        {
            bw.Write(20261118);
            bw.Write(1);
            StableDb.WriteOsuString(bw, "aabbccdd11223344aabbccdd11223344");
            bw.Write(1);
            WriteSyntheticScoreEntry(bw, 0, 20261118, "aabbccdd11223344aabbccdd11223344", "Marathon", "rep_hi", 9999999, highCombo, 0, 639000000000000000L, 42L);
        }

        var (_, scores) = StableDb.ReadScoresDb(scoresPath);
        Assert.Equal(highCombo, Assert.Single(scores).MaxCombo);

        string osrPath = Path.Combine(_tempDir, "high_combo.osr");
        WriteSyntheticOsr(osrPath, "aabbccdd11223344aabbccdd11223344", "Marathon", "rep_hi", 9999999, highCombo, 639000000000000000L);
        var header = StableDb.ReadOsrHeader(osrPath);
        Assert.NotNull(header);
        Assert.Equal(highCombo, header!.MaxCombo);
    }

    [Fact]
    public void TrySanitizeRelativePath_RejectsTraversalAndRootedPathsAndSanitizesSegments()
    {
        Assert.False(HardlinkHelper.TrySanitizeRelativePath("../escape.osu", out _));
        Assert.False(HardlinkHelper.TrySanitizeRelativePath("sub/../../escape.osu", out _));
        Assert.False(HardlinkHelper.TrySanitizeRelativePath(@"C:\Windows\evil.osu", out _));
        Assert.False(HardlinkHelper.TrySanitizeRelativePath("C:evil.osu", out _));
        Assert.False(HardlinkHelper.TrySanitizeRelativePath("   ", out _));

        Assert.True(HardlinkHelper.TrySanitizeRelativePath("sub/a:b?.osu", out var s1));
        Assert.Equal(Path.Combine("sub", "a_b_.osu"), s1);

        Assert.True(HardlinkHelper.TrySanitizeRelativePath("CON/NUL.txt", out var s2));
        Assert.Equal(Path.Combine("_CON", "_NUL.txt"), s2);

        Assert.True(HardlinkHelper.TrySanitizeRelativePath("./dir./file.osu .", out var s3));
        Assert.Equal(Path.Combine("dir", "file.osu"), s3);
    }

    [Fact]
    public void LazerDb_MergeCollectionsToRealm_EnforcesSafetyPreflightDuplicateNamesAndOrdering()
    {
        // M5: missing realm file must throw FileNotFoundException instead of creating an empty realm
        string missingRealm = Path.Combine(_tempDir, "does_not_exist.realm");
        Assert.Throws<FileNotFoundException>(() =>
            LazerDb.MergeCollectionsToRealm(missingRealm, new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)));
        Assert.False(File.Exists(missingRealm));

        // M5: wrong property type on BeatmapCollection must be rejected by preflight
        string badSchemaRealm = Path.Combine(_tempDir, "bad_schema.realm");
        var badCollection = new ObjectSchema.Builder("BeatmapCollection", ObjectSchema.ObjectType.RealmObject)
        {
            Property.Primitive("ID", RealmValueType.Guid, isPrimaryKey: true, isNullable: false),
            Property.Primitive("Name", RealmValueType.String, isNullable: true),
            Property.Primitive("BeatmapMD5Hashes", RealmValueType.String, isNullable: true), // Not a list!
            Property.Primitive("LastModified", RealmValueType.Date, isNullable: false),
        }.Build();
        using (var r = OpenTestRealmWithoutSyncContext(new RealmConfiguration(badSchemaRealm)
        {
            Schema = new RealmSchema.Builder { badCollection }.Build(),
            SchemaVersion = 52,
            IsDynamic = true,
        })) { }

        Assert.Throws<InvalidOperationException>(() =>
            LazerDb.MergeCollectionsToRealm(badSchemaRealm, new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)));

        // M6 + M7: duplicate BeatmapCollection rows with same Name aggregate hashes without cross-copying,
        // and new hashes are deduplicated and sorted after lowercasing
        string dupRealm = Path.Combine(_tempDir, "dup_cols.realm");
        using (var r = OpenTestRealmWithoutSyncContext(new RealmConfiguration(dupRealm)
        {
            Schema = BuildSyntheticLazerSchema(),
            SchemaVersion = 52,
            IsDynamic = true,
        }))
        {
            r.Write(() =>
            {
                dynamic c1 = r.DynamicApi.CreateObject("BeatmapCollection", Guid.NewGuid());
                c1.Name = "Dup";
                c1.LastModified = DateTimeOffset.UtcNow;
                c1.BeatmapMD5Hashes.Add("aaaa");

                dynamic c2 = r.DynamicApi.CreateObject("BeatmapCollection", Guid.NewGuid());
                c2.Name = "Dup";
                c2.LastModified = DateTimeOffset.UtcNow;
                c2.BeatmapMD5Hashes.Add("bbbb");
            });
        }

        var merged = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["Dup"] = new(StringComparer.OrdinalIgnoreCase) { "AAAA", "BBBB", "cccc" },
            ["Ordered"] = new(StringComparer.Ordinal) { "ZZZ1", "aaa2", "bbb1", "AAA2" },
        };

        var (addedCols, addedHashes) = LazerDb.MergeCollectionsToRealm(dupRealm, merged);
        Assert.Equal(1, addedCols);
        // Dup only adds "cccc" (not cross-copying "bbbb" into row 1); Ordered adds 3 unique hashes
        Assert.Equal(4, addedHashes);

        // Verify exact post-lowercase deterministic ordering in Realm
        using (var r = OpenTestRealmWithoutSyncContext(new RealmConfiguration(dupRealm) { IsReadOnly = true, IsDynamic = true }))
        {
            var orderedObj = r.DynamicApi.All("BeatmapCollection").ToArray()
                .Single(o => ((dynamic)o).Name == "Ordered");
            IList<string> stored = ((dynamic)orderedObj).BeatmapMD5Hashes;
            Assert.Equal(new[] { "aaa2", "bbb1", "zzz1" }, stored.ToArray());
        }
    }

    private static void WriteSyntheticOsuDb(
        string path,
        int version,
        string playerName,
        IEnumerable<(string Artist, string Title, string Diff, string Md5, string OsuFile, string Folder, int BeatmapId, int SetId, byte Mode)> entries)
    {
        var list = entries.ToList();
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.UTF8);

        bw.Write(version);
        bw.Write(list.Count); // folder count
        bw.Write(true);       // account unlocked
        bw.Write(0L);         // unlock date
        StableDb.WriteOsuString(bw, playerName);
        bw.Write(list.Count);

        foreach (var e in list)
        {
            if (version < 20191106)
                bw.Write(0); // entry byte size placeholder

            StableDb.WriteOsuString(bw, e.Artist);
            StableDb.WriteOsuString(bw, e.Artist);
            StableDb.WriteOsuString(bw, e.Title);
            StableDb.WriteOsuString(bw, e.Title);
            StableDb.WriteOsuString(bw, "Creator");
            StableDb.WriteOsuString(bw, e.Diff);
            StableDb.WriteOsuString(bw, "audio.mp3");
            StableDb.WriteOsuString(bw, e.Md5);
            StableDb.WriteOsuString(bw, e.OsuFile);
            bw.Write((byte)4);  // ranked status
            bw.Write((short)100);
            bw.Write((short)50);
            bw.Write((short)1);
            bw.Write(0L); // last mod time

            if (version < 20140609)
            {
                bw.Write(new byte[] { 9, 4, 5, 8 });
            }
            else
            {
                bw.Write(9.0f);
                bw.Write(4.0f);
                bw.Write(5.0f);
                bw.Write(8.0f);
            }

            bw.Write(1.4); // slider velocity

            if (version >= 20140609)
            {
                for (int modeIdx = 0; modeIdx < 4; modeIdx++)
                {
                    bw.Write(1); // 1 star pair
                    bw.Write((byte)0x08);
                    bw.Write(0); // nomod
                    if (version >= 20250107)
                    {
                        bw.Write((byte)0x0c);
                        bw.Write(5.25f);
                    }
                    else
                    {
                        bw.Write((byte)0x0d);
                        bw.Write(5.25);
                    }
                }
            }

            bw.Write(120);   // drain time
            bw.Write(130000); // total time
            bw.Write(30000);  // preview time

            bw.Write(2); // 2 timing points (17 bytes each)
            for (int t = 0; t < 2; t++)
            {
                bw.Write(500.0);
                bw.Write(1000.0 * t);
                bw.Write(true);
            }

            bw.Write(e.BeatmapId);
            bw.Write(e.SetId);
            bw.Write(0); // thread id
            bw.Write(new byte[] { 9, 9, 9, 9 }); // grades
            bw.Write((short)0);  // local offset
            bw.Write(0.7f);      // stack leniency
            bw.Write(e.Mode);
            StableDb.WriteOsuString(bw, ""); // source
            StableDb.WriteOsuString(bw, ""); // tags
            bw.Write((short)0); // online offset
            StableDb.WriteOsuString(bw, ""); // font
            bw.Write(false); // unplayed
            bw.Write(0L);    // last played
            bw.Write(false); // is osz2
            StableDb.WriteOsuString(bw, e.Folder);
            bw.Write(0L);    // last checked
            bw.Write(false); // ignore sound
            bw.Write(false); // ignore skin
            bw.Write(false); // disable storyboard
            bw.Write(false); // disable video
            bw.Write(false); // visual override
            if (version < 20140609)
                bw.Write((short)0);
            bw.Write(0);       // last mod time int
            bw.Write((byte)0); // mania scroll speed
        }
    }

    private static void WriteSyntheticScoreEntry(
        BinaryWriter bw,
        byte mode,
        int scoreVersion,
        string mapMd5,
        string player,
        string replayMd5,
        int totalScore,
        int maxCombo,
        int mods,
        long ticks,
        long onlineScoreId,
        double? targetPracticeExtra = null)
    {
        bw.Write(mode);
        bw.Write(scoreVersion);
        StableDb.WriteOsuString(bw, mapMd5);
        StableDb.WriteOsuString(bw, player);
        StableDb.WriteOsuString(bw, replayMd5);
        bw.Write((short)100);
        bw.Write((short)5);
        bw.Write((short)0);
        bw.Write((short)20);
        bw.Write((short)2);
        bw.Write((short)0);
        bw.Write(totalScore);
        bw.Write((ushort)maxCombo);
        bw.Write(true);
        bw.Write(mods);
        StableDb.WriteOsuString(bw, "");
        bw.Write(ticks);
        bw.Write(-1);
        if (scoreVersion >= 20140721)
            bw.Write(onlineScoreId);
        else if (scoreVersion >= 20121008)
            bw.Write((int)onlineScoreId);
        if ((mods & (1 << 23)) != 0)
            bw.Write(targetPracticeExtra ?? 0.0);
    }

    private static void WriteSyntheticOsr(
        string path,
        string beatmapMd5,
        string playerName,
        string replayMd5,
        int totalScore,
        int maxCombo,
        long ticks)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.UTF8);
        bw.Write((byte)0);
        bw.Write(20261118);
        StableDb.WriteOsuString(bw, beatmapMd5);
        StableDb.WriteOsuString(bw, playerName);
        StableDb.WriteOsuString(bw, replayMd5);
        bw.Write((short)100);
        bw.Write((short)5);
        bw.Write((short)0);
        bw.Write((short)20);
        bw.Write((short)2);
        bw.Write((short)0);
        bw.Write(totalScore);
        bw.Write((ushort)maxCombo);
        bw.Write(true);
        bw.Write(0); // mods
        StableDb.WriteOsuString(bw, ""); // life bar
        bw.Write(ticks);
        bw.Write(4); // replay data len
        bw.Write(new byte[] { 1, 2, 3, 4 });
    }

    private static RealmSchema BuildSyntheticLazerSchema()
    {
        var realmFile = new ObjectSchema.Builder("RealmFile", ObjectSchema.ObjectType.RealmObject)
        {
            Property.Primitive("Hash", RealmValueType.String, isPrimaryKey: true, isNullable: false),
        }.Build();

        var namedFile = new ObjectSchema.Builder("RealmNamedFileUsage", ObjectSchema.ObjectType.RealmObject)
        {
            Property.Object("File", "RealmFile"),
            Property.Primitive("Filename", RealmValueType.String, isNullable: true),
        }.Build();

        var metadata = new ObjectSchema.Builder("BeatmapMetadata", ObjectSchema.ObjectType.RealmObject)
        {
            Property.Primitive("Artist", RealmValueType.String, isNullable: true),
            Property.Primitive("Title", RealmValueType.String, isNullable: true),
        }.Build();

        var beatmap = new ObjectSchema.Builder("Beatmap", ObjectSchema.ObjectType.RealmObject)
        {
            Property.Primitive("ID", RealmValueType.Guid, isPrimaryKey: true, isNullable: false),
            Property.Primitive("MD5Hash", RealmValueType.String, isNullable: true),
            Property.Object("Metadata", "BeatmapMetadata"),
        }.Build();

        var beatmapSet = new ObjectSchema.Builder("BeatmapSet", ObjectSchema.ObjectType.RealmObject)
        {
            Property.Primitive("ID", RealmValueType.Guid, isPrimaryKey: true, isNullable: false),
            Property.Primitive("OnlineID", RealmValueType.Int, isNullable: false),
            Property.Primitive("DeletePending", RealmValueType.Bool, isNullable: false),
            Property.Primitive("Protected", RealmValueType.Bool, isNullable: false),
            Property.ObjectList("Beatmaps", "Beatmap"),
            Property.ObjectList("Files", "RealmNamedFileUsage"),
        }.Build();

        var score = new ObjectSchema.Builder("Score", ObjectSchema.ObjectType.RealmObject)
        {
            Property.Primitive("ID", RealmValueType.Guid, isPrimaryKey: true, isNullable: false),
            Property.Primitive("Hash", RealmValueType.String, isNullable: true),
            Property.Primitive("BeatmapHash", RealmValueType.String, isNullable: true),
            Property.Object("BeatmapInfo", "Beatmap"),
            Property.Primitive("Date", RealmValueType.Date, isNullable: false),
            Property.Primitive("TotalScore", RealmValueType.Int, isNullable: false),
            Property.Primitive("LegacyTotalScore", RealmValueType.Int, isNullable: true),
            Property.Primitive("MaxCombo", RealmValueType.Int, isNullable: false),
            Property.Primitive("DeletePending", RealmValueType.Bool, isNullable: false),
            Property.ObjectList("Files", "RealmNamedFileUsage"),
        }.Build();

        var collection = new ObjectSchema.Builder("BeatmapCollection", ObjectSchema.ObjectType.RealmObject)
        {
            Property.Primitive("ID", RealmValueType.Guid, isPrimaryKey: true, isNullable: false),
            Property.Primitive("Name", RealmValueType.String, isNullable: true),
            Property.PrimitiveList("BeatmapMD5Hashes", RealmValueType.String, areElementsNullable: false),
            Property.Primitive("LastModified", RealmValueType.Date, isNullable: false),
        }.Build();

        return new RealmSchema.Builder { realmFile, namedFile, metadata, beatmap, beatmapSet, score, collection }.Build();
    }

    private static Realm OpenTestRealmWithoutSyncContext(RealmConfiguration cfg)
    {
        var prev = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            return Realm.GetInstance(cfg);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prev);
        }
    }

    private static void CreateSyntheticLazerRealm(string realmPath, ulong schemaVersion, Guid activeSetId, Guid deletedSetId)
    {
        var cfg = new RealmConfiguration(realmPath)
        {
            Schema = BuildSyntheticLazerSchema(),
            SchemaVersion = schemaVersion,
            IsDynamic = true,
        };
        using var realm = OpenTestRealmWithoutSyncContext(cfg);
        realm.Write(() =>
        {
            dynamic rf = realm.DynamicApi.CreateObject("RealmFile", "aa11223344556677889900aabbccddeeff00112233445566778899aabbccddee");
            dynamic md = realm.DynamicApi.CreateObject("BeatmapMetadata");
            md.Artist = "LazerArtist";
            md.Title = "LazerTitle";

            dynamic bm = realm.DynamicApi.CreateObject("Beatmap", Guid.NewGuid());
            bm.MD5Hash = "11111111111111111111111111111111";
            bm.Metadata = md;

            dynamic set = realm.DynamicApi.CreateObject("BeatmapSet", activeSetId);
            set.OnlineID = 777;
            set.DeletePending = false;
            set.Protected = false;
            set.Beatmaps.Add(bm);
            dynamic usage = realm.DynamicApi.CreateObject("RealmNamedFileUsage");
            usage.File = rf;
            usage.Filename = "map.osu";
            set.Files.Add(usage);

            dynamic delSet = realm.DynamicApi.CreateObject("BeatmapSet", deletedSetId);
            delSet.OnlineID = 888;
            delSet.DeletePending = true;
            delSet.Protected = false;

            dynamic sc = realm.DynamicApi.CreateObject("Score", Guid.NewGuid());
            sc.Hash = "scorehash1";
            sc.BeatmapHash = "sha256_placeholder";
            sc.BeatmapInfo = bm;
            sc.Date = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
            sc.TotalScore = 850000L;
            sc.LegacyTotalScore = 500000L;
            sc.MaxCombo = 250;
            sc.DeletePending = false;

            dynamic col = realm.DynamicApi.CreateObject("BeatmapCollection", Guid.NewGuid());
            col.Name = "Fav";
            col.LastModified = DateTimeOffset.UtcNow;
            col.BeatmapMD5Hashes.Add("11111111111111111111111111111111");
        });
    }

    private static void CreateSyntheticLazerRealmForE2E(string realmPath, Guid goodSetId, string realHash, Guid missingSetId)
    {
        var cfg = new RealmConfiguration(realmPath)
        {
            Schema = BuildSyntheticLazerSchema(),
            SchemaVersion = 52,
            IsDynamic = true,
        };
        using var realm = OpenTestRealmWithoutSyncContext(cfg);
        realm.Write(() =>
        {
            dynamic rfGood = realm.DynamicApi.CreateObject("RealmFile", realHash);
            dynamic rfMissing = realm.DynamicApi.CreateObject("RealmFile", "ff00112233445566778899aabbccddeeff00112233445566778899aabbccddee");

            dynamic md1 = realm.DynamicApi.CreateObject("BeatmapMetadata");
            md1.Artist = "GoodArtist";
            md1.Title = "GoodTitle";
            dynamic bm1 = realm.DynamicApi.CreateObject("Beatmap", Guid.NewGuid());
            bm1.MD5Hash = "bbbb0000000000000000000000000001";
            bm1.Metadata = md1;

            dynamic set1 = realm.DynamicApi.CreateObject("BeatmapSet", goodSetId);
            set1.OnlineID = 901;
            set1.DeletePending = false;
            set1.Protected = false;
            set1.Beatmaps.Add(bm1);
            dynamic u1 = realm.DynamicApi.CreateObject("RealmNamedFileUsage");
            u1.File = rfGood;
            u1.Filename = "good.osu";
            set1.Files.Add(u1);

            dynamic md2 = realm.DynamicApi.CreateObject("BeatmapMetadata");
            md2.Artist = "MissingArtist";
            md2.Title = "MissingTitle";
            dynamic bm2 = realm.DynamicApi.CreateObject("Beatmap", Guid.NewGuid());
            bm2.MD5Hash = "bbbb0000000000000000000000000002";
            bm2.Metadata = md2;

            dynamic set2 = realm.DynamicApi.CreateObject("BeatmapSet", missingSetId);
            set2.OnlineID = 902;
            set2.DeletePending = false;
            set2.Protected = false;
            set2.Beatmaps.Add(bm2);
            dynamic u2 = realm.DynamicApi.CreateObject("RealmNamedFileUsage");
            u2.File = rfMissing;
            u2.Filename = "missing.osu";
            set2.Files.Add(u2);

            dynamic col = realm.DynamicApi.CreateObject("BeatmapCollection", Guid.NewGuid());
            col.Name = "FromLazer";
            col.LastModified = DateTimeOffset.UtcNow;
            col.BeatmapMD5Hashes.Add("bbbb0000000000000000000000000001");
        });
    }
}
