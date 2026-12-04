using Realms;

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
        if (sha256Hash.Length < 2)
            throw new ArgumentException("Invalid lazer file hash", nameof(sha256Hash));
        return Path.Combine(lazerDataDir, "files", sha256Hash[..1], sha256Hash[..2], sha256Hash);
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
        using var realm = OpenRealmWithoutSyncContext(cfg);

        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic;

        object? handle = typeof(Realm).GetField("SharedRealmHandle", flags)?.GetValue(realm)
                         ?? typeof(Realm).GetProperty("SharedRealmHandle", flags)?.GetValue(realm);
        if (handle == null) return null;

        var getVer = handle.GetType().GetMethod("GetSchemaVersion", flags);
        if (getVer == null) return null;

        return getVer.Invoke(handle, null) is ulong ver ? ver : null;
    }

    public static LazerSnapshot ReadSnapshot(string realmPath)
    {
        var snapshot = new LazerSnapshot();

        var config = new RealmConfiguration(realmPath)
        {
            IsReadOnly = true,
            IsDynamic = true,
        };

        using var realm = OpenRealmWithoutSyncContext(config);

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

                if (artist == "Unknown" && bm.Metadata != null)
                {
                    string? a = bm.Metadata.Artist;
                    string? t = bm.Metadata.Title;
                    if (!string.IsNullOrWhiteSpace(a)) artist = a;
                    if (!string.IsNullOrWhiteSpace(t)) title = t;
                }
            }

            var files = new List<LazerFileEntry>();
            foreach (dynamic f in set.Files)
            {
                string? filename = f.Filename;
                string? hash = f.File?.Hash;
                if (!string.IsNullOrWhiteSpace(filename) && !string.IsNullOrWhiteSpace(hash))
                {
                    files.Add(new LazerFileEntry(filename, hash));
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

    /// <summary>
    /// Safely merges collections into client.realm using dynamic write mode (preserves existing schema version).
    /// Always call ONLY after verifying osu!lazer is closed and backing up client.realm.
    /// </summary>
    public static (int AddedCollections, int AddedHashes) MergeCollectionsToRealm(
        string realmPath,
        Dictionary<string, HashSet<string>> mergedCollections)
    {
        int addedCollections = 0;
        int addedHashes = 0;

        var config = new RealmConfiguration(realmPath)
        {
            IsReadOnly = false,
            IsDynamic = true,
        };

        using var realm = OpenRealmWithoutSyncContext(config);

        // Safety pre-check: ensure BeatmapCollection schema matches expectations before writing
        if (!realm.Schema.TryFindObjectSchema("BeatmapCollection", out var colSchema))
            throw new InvalidOperationException("client.realm 中找不到 BeatmapCollection 資料表，為保護資料庫已中止收藏夾寫入。");

        string[] requiredProps = { "ID", "Name", "BeatmapMD5Hashes", "LastModified" };
        foreach (var propName in requiredProps)
        {
            if (!colSchema.TryFindProperty(propName, out _))
                throw new InvalidOperationException($"BeatmapCollection 缺少預期欄位 '{propName}'（可能為新版 Schema 變更），為保護資料庫已中止收藏夾寫入。");
        }

        realm.Write(() =>
        {
            var existingByName = new Dictionary<string, IRealmObject>(StringComparer.Ordinal);
            foreach (var obj in realm.DynamicApi.All("BeatmapCollection"))
            {
                dynamic dyn = obj;
                string? name = dyn.Name;
                if (!string.IsNullOrWhiteSpace(name) && !existingByName.ContainsKey(name))
                {
                    existingByName[name] = obj;
                }
            }

            foreach (var (name, targetHashes) in mergedCollections)
            {
                if (existingByName.TryGetValue(name, out var existingObj))
                {
                    dynamic dyn = existingObj;
                    IList<string> list = dyn.BeatmapMD5Hashes;
                    var existingSet = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
                    bool changed = false;

                    foreach (var h in targetHashes)
                    {
                        if (existingSet.Add(h))
                        {
                            list.Add(h.ToLowerInvariant());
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
                    foreach (var h in targetHashes.OrderBy(x => x, StringComparer.Ordinal))
                    {
                        list.Add(h.ToLowerInvariant());
                        addedHashes++;
                    }
                    addedCollections++;
                }
            }
        });

        return (addedCollections, addedHashes);
    }
}
