using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TtsManager.Models;

namespace TtsManager.Services
{
    public sealed class IndexCacheService
    {
        private sealed class CachedPackRecord
        {
            public long SizeBytes { get; set; }
            public long LastWriteUtcTicks { get; set; }
            public string DisplayName { get; set; } = string.Empty;
            public string GameMode { get; set; } = string.Empty;
            public List<string> RawUrls { get; set; } = new List<string>();
        }

        private sealed class IndexStore
        {
            public int Version { get; set; } = 1;
            public Dictionary<string, CachedPackRecord> Entries { get; set; } = new Dictionary<string, CachedPackRecord>(StringComparer.OrdinalIgnoreCase);
        }

        private static readonly string[] CoverExtensions = { ".png", ".jpg", ".jpeg", ".webp" };

        private readonly string _indexFilePath;

        public IndexCacheService(string? customIndexFilePath = null)
        {
            _indexFilePath = customIndexFilePath ?? DirectoryDetector.GetIndexFilePath();
        }

        public async Task<ScanResult> ScanAllAsync(
            string modsDirectory,
            string? savesDirectory,
            IProgress<TaskProgressInfo>? progress = null,
            CancellationToken ct = default)
        {
            return await Task.Run(() => ScanAllSync(modsDirectory, savesDirectory, progress, ct), ct);
        }

        private ScanResult ScanAllSync(
            string modsDirectory,
            string? savesDirectory,
            IProgress<TaskProgressInfo>? progress,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var result = new ScanResult();

            if (!DirectoryDetector.IsValidModsDirectory(modsDirectory))
            {
                return result;
            }

            progress?.Report(new TaskProgressInfo { Title = "正在扫描缓存目录", Current = 0, Total = 100, Detail = modsDirectory });

            // 1. Scan standard Mods cache subfolders in parallel
            var cacheBag = new ConcurrentBag<CachedFileEntry>();
            Parallel.ForEach(
                DirectoryDetector.StandardCacheSubfolders,
                new ParallelOptions { CancellationToken = ct },
                subfolder =>
                {
                    string subPath = Path.Combine(modsDirectory, subfolder);
                    if (!Directory.Exists(subPath)) return;

                    var dirInfo = new DirectoryInfo(subPath);
                    int prefixLen = modsDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length + 1;
                    foreach (FileInfo fi in dirInfo.EnumerateFiles("*", SearchOption.AllDirectories))
                    {
                        ct.ThrowIfCancellationRequested();
                        string full = fi.FullName;
                        string rel = full.Length > prefixLen ? full.Substring(prefixLen).Replace('\\', '/') : fi.Name;
                        string stemKey = Path.GetFileNameWithoutExtension(fi.Name).ToLowerInvariant();
                        cacheBag.Add(new CachedFileEntry
                        {
                            FullPath = full,
                            RelativeModsPath = rel,
                            Subfolder = subfolder,
                            FileName = fi.Name,
                            StemKey = stemKey,
                            SizeBytes = fi.Length
                        });
                    }
                });

            var cacheIndex = new Dictionary<string, List<CachedFileEntry>>(cacheBag.Count, StringComparer.OrdinalIgnoreCase);
            var allCache = new List<CachedFileEntry>(cacheBag.Count);
            foreach (var entry in cacheBag)
            {
                allCache.Add(entry);
                if (!cacheIndex.TryGetValue(entry.StemKey, out var list))
                {
                    list = new List<CachedFileEntry>(1);
                    cacheIndex[entry.StemKey] = list;
                }
                list.Add(entry);
            }
            result.CacheIndex = cacheIndex;
            result.AllCacheFiles = allCache;

            // 2. Collect all pack JSON targets across 4 categories
            var targets = CollectPackTargets(modsDirectory, savesDirectory);
            progress?.Report(new TaskProgressInfo { Title = "正在解析图包索引", Current = 20, Total = 100, Detail = $"共发现 {targets.Count} 个项目" });

            // 3. Load persistent incremental index
            IndexStore store = LoadIndexStore();
            var updatedEntries = new ConcurrentDictionary<string, CachedPackRecord>(StringComparer.OrdinalIgnoreCase);
            var packBag = new ConcurrentBag<PackItem>();
            int cacheHits = 0;
            int cacheMisses = 0;
            int parseErrors = 0;
            int processed = 0;
            int totalTargets = Math.Max(1, targets.Count);

            Parallel.ForEach(
                targets,
                new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Environment.ProcessorCount },
                target =>
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var fi = new FileInfo(target.JsonPath);
                        long size = fi.Length;
                        long ticks = fi.LastWriteTimeUtc.Ticks;

                        ParsedPackInfo parsed;
                        if (store.Entries.TryGetValue(target.JsonPath, out var cachedRec) &&
                            cachedRec.SizeBytes == size &&
                            cachedRec.LastWriteUtcTicks == ticks)
                        {
                            Interlocked.Increment(ref cacheHits);
                            parsed = new ParsedPackInfo
                            {
                                DisplayName = cachedRec.DisplayName,
                                GameMode = cachedRec.GameMode,
                                RawUrls = cachedRec.RawUrls
                            };
                        }
                        else
                        {
                            Interlocked.Increment(ref cacheMisses);
                            parsed = LenientJsonScanner.ScanFile(target.JsonPath, collectUrlSpans: false);
                        }

                        updatedEntries[target.JsonPath] = new CachedPackRecord
                        {
                            SizeBytes = size,
                            LastWriteUtcTicks = ticks,
                            DisplayName = parsed.DisplayName,
                            GameMode = parsed.GameMode,
                            RawUrls = parsed.RawUrls
                        };

                        var pack = BuildPackItem(target, fi, parsed, cacheIndex);
                        packBag.Add(pack);
                    }
                    catch
                    {
                        Interlocked.Increment(ref parseErrors);
                    }

                    int done = Interlocked.Increment(ref processed);
                    if (done % 5 == 0 || done == totalTargets)
                    {
                        progress?.Report(new TaskProgressInfo
                        {
                            Title = "正在解析图包索引",
                            Current = 20 + (int)(done * 75.0 / totalTargets),
                            Total = 100,
                            Detail = $"{done}/{totalTargets}"
                        });
                    }
                });

            // 4. Save updated incremental index if anything changed or entries were removed
            if (cacheMisses > 0 || updatedEntries.Count != store.Entries.Count)
            {
                var nextStore = new IndexStore
                {
                    Version = 1,
                    Entries = new Dictionary<string, CachedPackRecord>(updatedEntries, StringComparer.OrdinalIgnoreCase)
                };
                SaveIndexStore(nextStore);
            }

            result.Packs = packBag
                .OrderBy(p => p.Category)
                .ThenByDescending(p => p.LastWriteUtc)
                .ThenBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            result.CacheHits = cacheHits;
            result.CacheMisses = cacheMisses;
            result.ParseErrors = parseErrors;

            sw.Stop();
            result.ElapsedMs = sw.ElapsedMilliseconds;
            progress?.Report(new TaskProgressInfo
            {
                Title = "扫描完成",
                Current = 100,
                Total = 100,
                Detail = $"{result.Packs.Count} 个项目 · {result.AllCacheFiles.Count} 个缓存文件 · {result.ElapsedMs} ms"
            });
            return result;
        }

        private sealed record PackTarget(string JsonPath, PackCategory Category, PackCategory OriginCategory);

        private static List<PackTarget> CollectPackTargets(string modsDirectory, string? savesDirectory)
        {
            var targets = new List<PackTarget>();

            bool IsPackJson(string path, string ignoreName)
            {
                string name = Path.GetFileName(path);
                if (name.Equals(ignoreName, StringComparison.OrdinalIgnoreCase)) return false;
                if (name.Contains(".tts-tool-bak-", StringComparison.OrdinalIgnoreCase)) return false;
                if (name.EndsWith(".bak.json", StringComparison.OrdinalIgnoreCase)) return false;
                return name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
            }

            string workshopDir = Path.Combine(modsDirectory, "Workshop");
            if (Directory.Exists(workshopDir))
            {
                foreach (string f in Directory.EnumerateFiles(workshopDir, "*.json", SearchOption.TopDirectoryOnly))
                {
                    if (IsPackJson(f, "WorkshopFileInfos.json"))
                    {
                        targets.Add(new PackTarget(f, PackCategory.Workshop, PackCategory.Workshop));
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(savesDirectory) && Directory.Exists(savesDirectory))
            {
                foreach (string f in Directory.EnumerateFiles(savesDirectory, "*.json", SearchOption.TopDirectoryOnly))
                {
                    if (IsPackJson(f, "SaveFileInfos.json"))
                    {
                        targets.Add(new PackTarget(f, PackCategory.Saves, PackCategory.Saves));
                    }
                }

                string savedObjectsDir = Path.Combine(savesDirectory, "Saved Objects");
                if (Directory.Exists(savedObjectsDir))
                {
                    foreach (string f in Directory.EnumerateFiles(savedObjectsDir, "*.json", SearchOption.AllDirectories))
                    {
                        if (IsPackJson(f, "SaveFileInfos.json"))
                        {
                            targets.Add(new PackTarget(f, PackCategory.SavedObjects, PackCategory.SavedObjects));
                        }
                    }
                }
            }

            string archiveRoot = Path.Combine(DirectoryDetector.GetBackupRoot(modsDirectory), "暂存归档");
            if (Directory.Exists(archiveRoot))
            {
                void CollectArchived(string sub, PackCategory origin)
                {
                    string dir = Path.Combine(archiveRoot, sub);
                    if (!Directory.Exists(dir)) return;
                    foreach (string f in Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories))
                    {
                        if (IsPackJson(f, "WorkshopFileInfos.json"))
                        {
                            targets.Add(new PackTarget(f, PackCategory.Archived, origin));
                        }
                    }
                }
                CollectArchived("Workshop", PackCategory.Workshop);
                CollectArchived("Saves", PackCategory.Saves);
                CollectArchived("SavedObjects", PackCategory.SavedObjects);
            }

            return targets;
        }

        private static PackItem BuildPackItem(
            PackTarget target,
            FileInfo fi,
            ParsedPackInfo parsed,
            Dictionary<string, List<CachedFileEntry>> cacheIndex)
        {
            string? cover = FindCoverPath(target.JsonPath);
            var assets = new List<AssetRef>(parsed.RawUrls.Count);
            int cachedCount = 0;
            int missingCount = 0;
            int oldCdnCount = 0;
            int rescuableLegacyCount = 0;
            int thirdPartyCount = 0;
            long totalCachedBytes = 0;

            foreach (string raw in parsed.RawUrls)
            {
                var asset = AssetRef.FromRawUrl(raw);
                if (asset.IsOldSteamCdn) oldCdnCount++;
                if (asset.IsThirdPartyDomain) thirdPartyCount++;

                if (cacheIndex.TryGetValue(asset.StemKey, out var hits) && hits.Count > 0)
                {
                    asset.IsCached = true;
                    asset.MatchedFiles = hits;
                    cachedCount++;
                    foreach (var h in hits)
                    {
                        totalCachedBytes += h.SizeBytes;
                    }
                }
                else if (asset.IsLocalFile)
                {
                    // Local file:/// reference
                    string localPath = Uri.TryCreate(asset.CleanUrl, UriKind.Absolute, out var u) ? u.LocalPath : string.Empty;
                    if (!string.IsNullOrEmpty(localPath) && File.Exists(localPath))
                    {
                        asset.IsCached = true;
                        cachedCount++;
                    }
                    else
                    {
                        missingCount++;
                    }
                }
                else
                {
                    missingCount++;
                    // Check if a legacy http(s)://cloud-N.steamusercontent.com cache exists locally
                    if (!asset.IsOldSteamCdn)
                    {
                        foreach (string legacyStem in AssetRef.GetLegacyCandidateStemKeys(asset.CleanUrl))
                        {
                            if (cacheIndex.ContainsKey(legacyStem))
                            {
                                asset.HasLegacyCacheMatch = true;
                                rescuableLegacyCount++;
                                break;
                            }
                        }
                    }
                }

                assets.Add(asset);
            }

            return new PackItem
            {
                JsonPath = target.JsonPath,
                CoverPath = cover,
                Category = target.Category,
                OriginCategory = target.OriginCategory,
                DisplayName = parsed.DisplayName,
                GameMode = parsed.GameMode,
                JsonSizeBytes = fi.Length,
                LastWriteUtc = fi.LastWriteTimeUtc,
                Assets = assets,
                CachedCount = cachedCount,
                MissingCount = missingCount,
                OldCdnCount = oldCdnCount,
                RescuableLegacyCacheCount = rescuableLegacyCount,
                ThirdPartyCount = thirdPartyCount,
                TotalCachedBytes = totalCachedBytes
            };
        }

        public static string? FindCoverPath(string jsonPath)
        {
            string? dir = Path.GetDirectoryName(jsonPath);
            if (string.IsNullOrEmpty(dir)) return null;
            string stem = Path.GetFileNameWithoutExtension(jsonPath);
            foreach (string ext in CoverExtensions)
            {
                string candidate = Path.Combine(dir, stem + ext);
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }

        private IndexStore LoadIndexStore()
        {
            try
            {
                if (File.Exists(_indexFilePath))
                {
                    string json = File.ReadAllText(_indexFilePath);
                    var store = JsonSerializer.Deserialize<IndexStore>(json);
                    if (store != null && store.Version == 1 && store.Entries != null)
                    {
                        return new IndexStore
                        {
                            Version = 1,
                            Entries = new Dictionary<string, CachedPackRecord>(store.Entries, StringComparer.OrdinalIgnoreCase)
                        };
                    }
                }
            }
            catch
            {
                // Rebuild clean index on corruption
            }
            return new IndexStore();
        }

        private void SaveIndexStore(IndexStore store)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_indexFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = _indexFilePath + ".tmp";
                string json = JsonSerializer.Serialize(store);
                File.WriteAllText(tmp, json);
                File.Move(tmp, _indexFilePath, overwrite: true);
            }
            catch
            {
                // Non-fatal if cache persist fails
            }
        }
    }
}
