using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace OsuDualSync;

public sealed record StableBeatmapEntry(
    string Artist,
    string Title,
    string DifficultyName,
    string Md5Hash,
    string OsuFileName,
    string FolderName,
    int BeatmapId,
    int BeatmapSetId,
    byte Mode);

public sealed record StableScoreEntry(
    byte Mode,
    int ScoreVersion,
    string BeatmapMd5,
    string PlayerName,
    string ReplayMd5,
    int TotalScore,
    int MaxCombo,
    int Mods,
    long TimestampTicks,
    long OnlineScoreId);

public sealed record StableReplayHeader(
    string FilePath,
    string Sha256,
    byte Mode,
    int GameVersion,
    string BeatmapMd5,
    string PlayerName,
    string ReplayMd5,
    int TotalScore,
    int MaxCombo,
    int Mods,
    long TimestampTicks,
    DateTimeOffset TimestampUtc);

public static class StableDb
{
    private sealed record ReplayCacheEntry(long Length, long LastWriteTicksUtc, StableReplayHeader? Header);

    private static readonly ConcurrentDictionary<string, ReplayCacheEntry> ReplayCache = new(HardlinkHelper.PathComparer);

    public static void ClearReplayCache() => ReplayCache.Clear();

    public static string ReadOsuString(BinaryReader br)
    {
        var indicator = br.ReadByte();
        if (indicator == 0x00) return string.Empty;
        if (indicator != 0x0b)
            throw new InvalidDataException($"Unexpected osu! string indicator: 0x{indicator:X2} at pos {br.BaseStream.Position - 1}");

        int length = ReadUleb128(br);
        if (length == 0) return string.Empty;
        if (br.BaseStream.CanSeek && length > br.BaseStream.Length - br.BaseStream.Position)
            throw new EndOfStreamException($"Unexpected end of stream while reading osu! string of length {length} at pos {br.BaseStream.Position}");

        var bytes = new byte[length];
        br.BaseStream.ReadExactly(bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    public static void WriteOsuString(BinaryWriter bw, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            bw.Write((byte)0x00);
            return;
        }

        bw.Write((byte)0x0b);
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteUleb128(bw, bytes.Length);
        bw.Write(bytes);
    }

    private static int ReadUleb128(BinaryReader br)
    {
        uint result = 0;
        int shift = 0;
        while (true)
        {
            byte b = br.ReadByte();
            if (shift == 28 && (b & 0xF8) != 0)
                throw new InvalidDataException($"ULEB128 integer overflow or exceeded 5 bytes at pos {br.BaseStream.Position - 1}");
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
            if (shift >= 35)
                throw new InvalidDataException($"ULEB128 length exceeded 5 bytes at pos {br.BaseStream.Position}");
        }
        return (int)result;
    }

    private static void WriteUleb128(BinaryWriter bw, int value)
    {
        uint v = (uint)value;
        do
        {
            byte b = (byte)(v & 0x7F);
            v >>= 7;
            if (v != 0) b |= 0x80;
            bw.Write(b);
        } while (v != 0);
    }

    private static void SkipIntFloatOrDoublePairs(BinaryReader br)
    {
        int count = br.ReadInt32();
        if (count < 0)
            throw new InvalidDataException($"Negative star-rating pair count: {count}");
        for (int i = 0; i < count; i++)
        {
            byte t1 = br.ReadByte(); // 0x08 (int)
            if (t1 == 0x08) br.ReadInt32();
            else throw new InvalidDataException($"Unexpected star-rating key type 0x{t1:X2} at pos {br.BaseStream.Position - 1}");

            byte t2 = br.ReadByte(); // 0x0c (float, >=20250107) or 0x0d (double, <20250107)
            if (t2 == 0x0c) br.ReadSingle();
            else if (t2 == 0x0d) br.ReadDouble();
            else throw new InvalidDataException($"Unexpected star-rating val type 0x{t2:X2} at pos {br.BaseStream.Position - 1}");
        }
    }

    public static (int Version, string PlayerName, List<StableBeatmapEntry> Beatmaps) ReadOsuDb(string osuDbPath)
    {
        var list = new List<StableBeatmapEntry>();
        using var fs = new FileStream(osuDbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);

        int version = br.ReadInt32();
        _ = br.ReadInt32(); // folder count
        _ = br.ReadBoolean(); // account unlocked
        _ = br.ReadInt64(); // unlock date
        string playerName = ReadOsuString(br);
        int numBeatmaps = br.ReadInt32();
        if (numBeatmaps < 0)
            throw new InvalidDataException($"Negative beatmap count: {numBeatmaps}");

        Span<byte> skip4 = stackalloc byte[4];
        for (int i = 0; i < numBeatmaps; i++)
        {
            if (version < 20191106)
                _ = br.ReadInt32(); // entry byte size

            string artist = ReadOsuString(br);
            _ = ReadOsuString(br); // artist unicode
            string title = ReadOsuString(br);
            _ = ReadOsuString(br); // title unicode
            _ = ReadOsuString(br); // creator
            string diff = ReadOsuString(br);
            _ = ReadOsuString(br); // audio file
            string md5 = ReadOsuString(br);
            string osuFile = ReadOsuString(br);
            _ = br.ReadByte(); // ranked status
            _ = br.ReadInt16(); // hitcircles
            _ = br.ReadInt16(); // sliders
            _ = br.ReadInt16(); // spinners
            _ = br.ReadInt64(); // last modification time

            if (version < 20140609)
            {
                br.BaseStream.ReadExactly(skip4); // AR, CS, HP, OD as bytes
            }
            else
            {
                br.ReadSingle(); // AR
                br.ReadSingle(); // CS
                br.ReadSingle(); // HP
                br.ReadSingle(); // OD
            }

            _ = br.ReadDouble(); // slider velocity

            if (version >= 20140609)
            {
                SkipIntFloatOrDoublePairs(br); // std
                SkipIntFloatOrDoublePairs(br); // taiko
                SkipIntFloatOrDoublePairs(br); // ctb
                SkipIntFloatOrDoublePairs(br); // mania
            }

            _ = br.ReadInt32(); // drain time
            _ = br.ReadInt32(); // total time
            _ = br.ReadInt32(); // preview time

            int timingPoints = br.ReadInt32();
            if (timingPoints < 0)
                throw new InvalidDataException($"Negative timing point count: {timingPoints}");
            if (timingPoints > 0)
            {
                long skipBytes = timingPoints * 17L;
                if (br.BaseStream.Position + skipBytes > br.BaseStream.Length)
                    throw new EndOfStreamException("Unexpected end of stream while skipping timing points.");
                br.BaseStream.Seek(skipBytes, SeekOrigin.Current); // double(8)+double(8)+bool(1)
            }

            int beatmapId = br.ReadInt32();
            int beatmapSetId = br.ReadInt32();
            _ = br.ReadInt32(); // thread id
            br.BaseStream.ReadExactly(skip4); // grades std/taiko/ctb/mania
            _ = br.ReadInt16(); // local offset
            _ = br.ReadSingle(); // stack leniency
            byte mode = br.ReadByte();
            _ = ReadOsuString(br); // song source
            _ = ReadOsuString(br); // song tags
            _ = br.ReadInt16(); // online offset
            _ = ReadOsuString(br); // font
            _ = br.ReadBoolean(); // unplayed
            _ = br.ReadInt64(); // last played
            _ = br.ReadBoolean(); // is osz2
            string folderName = ReadOsuString(br);
            _ = br.ReadInt64(); // last checked
            _ = br.ReadBoolean(); // ignore sound
            _ = br.ReadBoolean(); // ignore skin
            _ = br.ReadBoolean(); // disable storyboard
            _ = br.ReadBoolean(); // disable video
            _ = br.ReadBoolean(); // visual override
            if (version < 20140609) _ = br.ReadInt16();
            _ = br.ReadInt32(); // last mod time int
            _ = br.ReadByte(); // mania scroll speed

            list.Add(new StableBeatmapEntry(artist, title, diff, md5.ToLowerInvariant(), osuFile, folderName, beatmapId, beatmapSetId, mode));
        }

        return (version, playerName, list);
    }

    public static (int Version, List<StableScoreEntry> Scores) ReadScoresDb(string scoresDbPath)
    {
        var list = new List<StableScoreEntry>();
        if (!File.Exists(scoresDbPath))
            return (0, list);

        using var fs = new FileStream(scoresDbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);

        int version = br.ReadInt32();
        int beatmapCount = br.ReadInt32();
        if (beatmapCount < 0)
            throw new InvalidDataException($"Negative beatmap count in scores.db: {beatmapCount}");

        for (int i = 0; i < beatmapCount; i++)
        {
            string mapMd5 = ReadOsuString(br).Trim().ToLowerInvariant();
            int scoreCount = br.ReadInt32();
            if (scoreCount < 0)
                throw new InvalidDataException($"Negative score count in scores.db: {scoreCount}");

            for (int j = 0; j < scoreCount; j++)
            {
                byte mode = br.ReadByte();
                int scoreVersion = br.ReadInt32();
                string entryMapMd5 = ReadOsuString(br).Trim().ToLowerInvariant();
                string playerName = ReadOsuString(br);
                string replayMd5 = ReadOsuString(br).Trim().ToLowerInvariant();
                _ = br.ReadInt16(); // 300
                _ = br.ReadInt16(); // 100
                _ = br.ReadInt16(); // 50
                _ = br.ReadInt16(); // geki
                _ = br.ReadInt16(); // katu
                _ = br.ReadInt16(); // miss
                int totalScore = br.ReadInt32();
                int maxCombo = br.ReadUInt16();
                _ = br.ReadBoolean(); // perfect
                int mods = br.ReadInt32();
                _ = ReadOsuString(br); // empty
                long ticks = br.ReadInt64();
                _ = br.ReadInt32(); // replay byte length (-1)
                long onlineScoreId = scoreVersion >= 20140721
                    ? br.ReadInt64()
                    : scoreVersion >= 20121008
                        ? br.ReadInt32()
                        : 0L;
                if ((mods & (1 << 23)) != 0)
                    _ = br.ReadDouble(); // Target Practice additional mod info

                list.Add(new StableScoreEntry(
                    mode,
                    scoreVersion,
                    string.IsNullOrEmpty(entryMapMd5) ? mapMd5 : entryMapMd5,
                    playerName,
                    replayMd5,
                    totalScore,
                    maxCombo,
                    mods,
                    ticks,
                    onlineScoreId));
            }
        }

        return (version, list);
    }

    public static (int Version, Dictionary<string, HashSet<string>> Collections) ReadCollectionDb(string collectionDbPath)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (!File.Exists(collectionDbPath))
            return (20250107, result);

        using var fs = new FileStream(collectionDbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);

        int version = br.ReadInt32();
        int count = br.ReadInt32();
        if (count < 0)
            throw new InvalidDataException($"Negative collection count in collection.db: {count}");
        for (int i = 0; i < count; i++)
        {
            string name = ReadOsuString(br);
            int mapCount = br.ReadInt32();
            if (mapCount < 0)
                throw new InvalidDataException($"Negative map count in collection '{name}': {mapCount}");
            if (!result.TryGetValue(name, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                result[name] = set;
            }
            for (int j = 0; j < mapCount; j++)
            {
                string md5 = ReadOsuString(br).Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(md5))
                    set.Add(md5);
            }
        }

        return (version, result);
    }

    public static void WriteCollectionDb(string collectionDbPath, int version, Dictionary<string, HashSet<string>> collections)
    {
        string? dir = Path.GetDirectoryName(collectionDbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempPath = $"{collectionDbPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false))
            {
                bw.Write(version);
                bw.Write(collections.Count);
                foreach (var (name, hashes) in collections.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    var normalizedHashes = hashes
                        .Where(h => !string.IsNullOrWhiteSpace(h))
                        .Select(h => h.Trim().ToLowerInvariant())
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(h => h, StringComparer.Ordinal)
                        .ToList();

                    WriteOsuString(bw, name);
                    bw.Write(normalizedHashes.Count);
                    foreach (var hash in normalizedHashes)
                    {
                        WriteOsuString(bw, hash);
                    }
                }

                bw.Flush();
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, collectionDbPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
            throw;
        }
    }

    public static List<StableReplayHeader> ScanReplays(string dataRDir)
    {
        var results = new List<StableReplayHeader>();
        if (!Directory.Exists(dataRDir)) return results;

        var dirInfo = new DirectoryInfo(dataRDir);
        string fullDirPrefix = dirInfo.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                               + Path.DirectorySeparatorChar;
        var seenPaths = new HashSet<string>(HardlinkHelper.PathComparer);

        var files = OperatingSystem.IsLinux()
            ? dirInfo.EnumerateFiles("*.osr", new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = FileAttributes.ReparsePoint })
            : dirInfo.EnumerateFiles("*.osr", SearchOption.TopDirectoryOnly);
        foreach (var fi in files)
        {
            seenPaths.Add(fi.FullName);
            try
            {
                long length = fi.Length;
                long writeTicks = fi.LastWriteTimeUtc.Ticks;

                if (ReplayCache.TryGetValue(fi.FullName, out var cached)
                    && cached.Length == length
                    && cached.LastWriteTicksUtc == writeTicks)
                {
                    if (cached.Header != null)
                        results.Add(cached.Header);
                    continue;
                }

                var header = ReadOsrHeader(fi.FullName);
                ReplayCache[fi.FullName] = new ReplayCacheEntry(length, writeTicks, header);
                if (header != null)
                    results.Add(header);
            }
            catch
            {
                // Skip unreadable or truncated replay files safely and drop any stale cache entry
                ReplayCache.TryRemove(fi.FullName, out _);
            }
        }

        // Prune cache entries for .osr files deleted from this directory
        foreach (var key in ReplayCache.Keys)
        {
            if (key.StartsWith(fullDirPrefix, HardlinkHelper.PathComparison) && !seenPaths.Contains(key))
            {
                ReplayCache.TryRemove(key, out _);
            }
        }

        return results;
    }

    public static StableReplayHeader? ReadOsrHeader(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length < 30) return null;

        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

        byte mode = br.ReadByte();
        int gameVersion = br.ReadInt32();
        string beatmapMd5 = ReadOsuString(br).Trim().ToLowerInvariant();
        string playerName = ReadOsuString(br);
        string replayMd5 = ReadOsuString(br).Trim().ToLowerInvariant();
        _ = br.ReadInt16(); // 300
        _ = br.ReadInt16(); // 100
        _ = br.ReadInt16(); // 50
        _ = br.ReadInt16(); // geki
        _ = br.ReadInt16(); // katu
        _ = br.ReadInt16(); // miss
        int totalScore = br.ReadInt32();
        int maxCombo = br.ReadUInt16();
        _ = br.ReadBoolean(); // perfect
        int mods = br.ReadInt32();
        _ = ReadOsuString(br); // life bar
        long ticks = br.ReadInt64();

        if (string.IsNullOrEmpty(beatmapMd5)) return null;

        fs.Position = 0;
        string sha256 = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();

        DateTimeOffset timestampUtc;
        try
        {
            timestampUtc = new DateTimeOffset(DateTime.SpecifyKind(new DateTime(ticks), DateTimeKind.Utc));
        }
        catch
        {
            timestampUtc = DateTimeOffset.UnixEpoch;
        }

        return new StableReplayHeader(
            path, sha256, mode, gameVersion, beatmapMd5, playerName, replayMd5, totalScore, maxCombo, mods, ticks, timestampUtc);
    }
}
