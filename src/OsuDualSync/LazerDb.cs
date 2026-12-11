using Realms;
using Realms.Exceptions;
using Realms.Schema;

namespace OsuDualSync;

public sealed record LazerFileEntry(string Filename, string FileHash);

public sealed record LazerBeatmapSetInfo(
    Guid Id,
    int OnlineId,
    string Artist,
    string Title,
    bool Protected,
    List<string> BeatmapMd5Hashes,
    List<LazerFileEntry> Files);

public sealed record LazerScoreInfo(
    string BeatmapMd5,
    string ScoreHash,
    DateTimeOffset DateUtc,
    long TotalScore,
    long? LegacyTotalScore,
    int MaxCombo,
    List<string> FileHashes);

public sealed class LazerSnapshot
{
    public List<LazerBeatmapSetInfo> BeatmapSets { get; } = new();
    public HashSet<string> AllBeatmapMd5 { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<LazerScoreInfo> Scores { get; } = new();
    public Dictionary<string, HashSet<string>> Collections { get; } = new(StringComparer.Ordinal);
}

public static class LazerDb
{
    public static string GetHashedFilePath(string lazerDataDir, string sha256Hash)
    {
        if (string.IsNullOrEmpty(sha256Hash) || sha256Hash.Length < 2)
            throw new ArgumentException("Invalid lazer file hash", nameof(sha256Hash));

        foreach (char c in sha256Hash)
        {
            if (!char.IsAsciiHexDigit(c))
                throw new ArgumentException("Invalid lazer file hash", nameof(sha256Hash));
        }

        string normalized = sha256Hash.ToLowerInvariant();
        return Path.Combine(lazerDataDir, "files", normalized[..1], normalized[..2], normalized);
    }

    private static Realm OpenRealmWithoutSyncContext(RealmConfiguration config)
    {
        var previous = SynchronizationContext.Current;
        if (previous == null)
            return Realm.GetInstance(config);

        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            return Realm.GetInstance(config);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    /// <summary>
    /// Reads the true on-disk Realm schema version in read-only dynamic mode without modifying the file.
    /// </summary>
    public static ulong? ProbeOnDiskSchemaVersion(string realmPath)
    {
        var cfg = new RealmConfiguration(realmPath)
        {
            IsReadOnly = true,
            IsDynamic = true,
        };

        try
        {
            using var realm = OpenRealmWithoutSyncContext(cfg);

            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic;

            object? handle = typeof(Realm).GetField("SharedRealmHandle", flags)?.GetValue(realm)
                             ?? typeof(Realm).GetProperty("SharedRealmHandle", flags)?.GetValue(realm);
            if (handle == null) return null;

            var getVer = handle.GetType().GetMethod("GetSchemaVersion", flags, binder: null, types: Type.EmptyTypes, modifiers: null);
            if (getVer == null) return null;

            return getVer.Invoke(handle, null) is ulong ver && ver != ulong.MaxValue ? ver : null;
        }
        catch (RealmFileAccessErrorException ex)
        {
            throw new InvalidOperationException(
                $"無法開啟 Lazer 資料庫 '{realmPath}'（可能正被 osu!lazer 鎖定），請先關閉 osu!lazer 後重試。",
                ex);
        }
    }

    public static LazerSnapshot ReadSnapshot(string realmPath)
    {
        var snapshot = new LazerSnapshot();

        var config = new RealmConfiguration(realmPath)
        {
            IsReadOnly = true,
            IsDynamic = true,
        };

        try
        {
            using var realm = OpenRealmWithoutSyncContext(config);

            if (!realm.Schema.TryFindObjectSchema("BeatmapSet", out _))
                throw new InvalidOperationException("client.realm 中找不到預期的 BeatmapSet 資料表（資料庫可能損毀或為不相容的 Schema 版本）。");
            if (!realm.Schema.TryFindObjectSchema("Score", out _))
                throw new InvalidOperationException("client.realm 中找不到預期的 Score 資料表（資料庫可能損毀或為不相容的 Schema 版本）。");
            if (!realm.Schema.TryFindObjectSchema("BeatmapCollection", out _))
                throw new InvalidOperationException("client.realm 中找不到預期的 BeatmapCollection 資料表（資料庫可能損毀或為不相容的 Schema 版本）。");

            foreach (dynamic set in realm.DynamicApi.All("BeatmapSet"))
            {
                bool deletePending = set.DeletePending;
                if (deletePending) continue;

                Guid id = set.ID;
                int onlineId = (int)set.OnlineID;
                bool isProtected = set.Protected;

                string artist = "Unknown";
                string title = "Unknown";
                var md5s = new List<string>();

                foreach (dynamic bm in set.Beatmaps)
                {
                    string? md5 = bm.MD5Hash;
                    if (!string.IsNullOrWhiteSpace(md5))
                    {
                        var norm = md5.Trim().ToLowerInvariant();
                        md5s.Add(norm);
                        snapshot.AllBeatmapMd5.Add(norm);
                    }

                    if ((artist == "Unknown" || title == "Unknown") && bm.Metadata != null)
                    {
                        string? a = bm.Metadata.Artist;
                        string? t = bm.Metadata.Title;
                        if (artist == "Unknown" && !string.IsNullOrWhiteSpace(a)) artist = a;
                        if (title == "Unknown" && !string.IsNullOrWhiteSpace(t)) title = t;
                    }
                }

                var files = new List<LazerFileEntry>();
                foreach (dynamic f in set.Files)
                {
                    string? filename = f.Filename;
                    string? hash = f.File?.Hash;
                    if (!string.IsNullOrWhiteSpace(filename) && !string.IsNullOrWhiteSpace(hash))
                    {
                        files.Add(new LazerFileEntry(filename, hash.Trim().ToLowerInvariant()));
                    }
                }

                snapshot.BeatmapSets.Add(new LazerBeatmapSetInfo(id, onlineId, artist, title, isProtected, md5s, files));
            }

            foreach (dynamic sc in realm.DynamicApi.All("Score"))
            {
                bool deletePending = sc.DeletePending;
                if (deletePending) continue;

                string? bmInfoMd5 = sc.BeatmapInfo?.MD5Hash;
                string bmHash = (!string.IsNullOrWhiteSpace(bmInfoMd5)
                    ? bmInfoMd5
                    : (string?)sc.BeatmapHash ?? string.Empty).Trim().ToLowerInvariant();
                string scHash = ((string?)sc.Hash ?? string.Empty).Trim().ToLowerInvariant();
                DateTimeOffset date = sc.Date;
                long totalScore = (long)sc.TotalScore;
                long? legacyScore = sc.LegacyTotalScore != null ? (long?)sc.LegacyTotalScore : null;
                int maxCombo = (int)sc.MaxCombo;

                var fileHashes = new List<string>();
                foreach (dynamic f in sc.Files)
                {
                    string? fh = f.File?.Hash;
                    if (!string.IsNullOrWhiteSpace(fh))
                        fileHashes.Add(fh.Trim().ToLowerInvariant());
                }

                snapshot.Scores.Add(new LazerScoreInfo(bmHash, scHash, date.ToUniversalTime(), totalScore, legacyScore, maxCombo, fileHashes));
            }

            foreach (dynamic col in realm.DynamicApi.All("BeatmapCollection"))
            {
                string? name = col.Name;
                if (string.IsNullOrWhiteSpace(name)) continue;

                if (!snapshot.Collections.TryGetValue(name, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    snapshot.Collections[name] = set;
                }

                foreach (string h in col.BeatmapMD5Hashes)
                {
                    if (!string.IsNullOrWhiteSpace(h))
                        set.Add(h.Trim().ToLowerInvariant());
                }
            }

            return snapshot;
        }
        catch (RealmFileAccessErrorException ex)
        {
            throw new InvalidOperationException(
                $"無法開啟 Lazer 資料庫 '{realmPath}'（可能正被 osu!lazer 鎖定），請先關閉 osu!lazer 後重試。",
                ex);
        }
    }

    /// <summary>
    /// Safely merges collections into client.realm using dynamic write mode (preserves existing schema version).
    /// Always call ONLY after verifying osu!lazer is closed and backing up client.realm.
    /// </summary>
    public static (int AddedCollections, int AddedHashes) MergeCollectionsToRealm(
        string realmPath,
        Dictionary<string, HashSet<string>> mergedCollections)
    {
        if (!File.Exists(realmPath))
            throw new FileNotFoundException("找不到 client.realm。", realmPath);

        int addedCollections = 0;
        int addedHashes = 0;

        var config = new RealmConfiguration(realmPath)
        {
            IsReadOnly = false,
            IsDynamic = true,
        };

        using var realm = OpenRealmWithoutSyncContext(config);

        // Safety pre-check: ensure BeatmapCollection schema matches expected columns, types, and primary key before writing
        if (!realm.Schema.TryFindObjectSchema("BeatmapCollection", out var colSchema))
            throw new InvalidOperationException("client.realm 中找不到 BeatmapCollection 資料表，為保護資料庫已中止收藏夾寫入。");

        if (!colSchema.TryFindProperty("ID", out var idProp)
            || !idProp.IsPrimaryKey
            || (idProp.Type & ~PropertyType.Nullable) != PropertyType.Guid)
            throw new InvalidOperationException("BeatmapCollection 缺少預期欄位 'ID' 或型別／主鍵不符（可能為新版 Schema 變更），為保護資料庫已中止收藏夾寫入。");

        if (!colSchema.TryFindProperty("Name", out var nameProp)
            || (nameProp.Type & ~PropertyType.Nullable) != PropertyType.String)
            throw new InvalidOperationException("BeatmapCollection 缺少預期欄位 'Name' 或型別不符（可能為新版 Schema 變更），為保護資料庫已中止收藏夾寫入。");

        if (!colSchema.TryFindProperty("BeatmapMD5Hashes", out var hashesProp)
            || (hashesProp.Type & ~PropertyType.Nullable) != (PropertyType.String | PropertyType.Array))
            throw new InvalidOperationException("BeatmapCollection 缺少預期欄位 'BeatmapMD5Hashes' 或型別不符（可能為新版 Schema 變更），為保護資料庫已中止收藏夾寫入。");

        if (!colSchema.TryFindProperty("LastModified", out var lastModProp)
            || (lastModProp.Type & ~PropertyType.Nullable) != PropertyType.Date)
            throw new InvalidOperationException("BeatmapCollection 缺少預期欄位 'LastModified' 或型別不符（可能為新版 Schema 變更），為保護資料庫已中止收藏夾寫入。");

        realm.Write(() =>
        {
            var existingByName = new Dictionary<string, IRealmObject>(StringComparer.Ordinal);
            var existingHashesByName = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            foreach (var obj in realm.DynamicApi.All("BeatmapCollection"))
            {
                dynamic dyn = obj;
                string? existingName = dyn.Name;
                if (string.IsNullOrWhiteSpace(existingName))
                    continue;

                existingByName.TryAdd(existingName, obj);
                if (!existingHashesByName.TryGetValue(existingName, out var allHashesForName))
                {
                    allHashesForName = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    existingHashesByName[existingName] = allHashesForName;
                }

                IList<string> existingList = dyn.BeatmapMD5Hashes;
                foreach (string? existingHash in existingList)
                {
                    if (!string.IsNullOrWhiteSpace(existingHash))
                        allHashesForName.Add(existingHash.Trim().ToLowerInvariant());
                }
            }

            foreach (var (name, targetHashes) in mergedCollections.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var normalizedTargetHashes = targetHashes
                    .Where(h => !string.IsNullOrWhiteSpace(h))
                    .Select(h => h.Trim().ToLowerInvariant())
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(h => h, StringComparer.Ordinal)
                    .ToList();

                if (existingByName.TryGetValue(name, out var existingObj))
                {
                    dynamic dyn = existingObj;
                    IList<string> list = dyn.BeatmapMD5Hashes;
                    var existingSet = existingHashesByName[name];
                    bool changed = false;

                    foreach (var h in normalizedTargetHashes)
                    {
                        if (existingSet.Add(h))
                        {
                            list.Add(h);
                            addedHashes++;
                            changed = true;
                        }
                    }

                    if (changed)
                    {
                        dyn.LastModified = DateTimeOffset.UtcNow;
                    }
                }
                else
                {
                    dynamic created = realm.DynamicApi.CreateObject("BeatmapCollection", Guid.NewGuid());
                    created.Name = name;
                    created.LastModified = DateTimeOffset.UtcNow;
                    IList<string> list = created.BeatmapMD5Hashes;
                    foreach (var h in normalizedTargetHashes)
                    {
                        list.Add(h);
                        addedHashes++;
                    }
                    addedCollections++;
                }
            }
        });

        return (addedCollections, addedHashes);
    }
}
