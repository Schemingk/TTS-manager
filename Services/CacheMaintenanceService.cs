using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TtsManager.Models;

namespace TtsManager.Services
{
    public sealed class RefreshCachePlan
    {
        public List<CachedFileEntry> RefreshableFiles { get; set; } = new List<CachedFileEntry>();
        public int PreservedDeadOrLocalCount { get; set; }
    }

    public static class CacheMaintenanceService
    {
        public static Dictionary<string, HashSet<string>> BuildUniversalReferenceMap(IReadOnlyList<PackItem> allPacks)
        {
            var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var pack in allPacks)
            {
                foreach (var asset in pack.Assets)
                {
                    if (string.IsNullOrEmpty(asset.StemKey)) continue;
                    if (!map.TryGetValue(asset.StemKey, out var refs))
                    {
                        refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        map[asset.StemKey] = refs;
                    }
                    refs.Add(pack.JsonPath);
                }
            }
            return map;
        }

        public static DeleteAnalysis AnalyzeDeletePack(
            PackItem pack,
            IReadOnlyList<PackItem> allPacks)
        {
            var refMap = BuildUniversalReferenceMap(allPacks);
            var analysis = new DeleteAnalysis { Pack = pack };
            var seenExclusive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenShared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var asset in pack.Assets)
            {
                if (!asset.IsCached || asset.MatchedFiles.Count == 0) continue;

                bool isShared = refMap.TryGetValue(asset.StemKey, out var holders) &&
                                holders.Any(h => !h.Equals(pack.JsonPath, StringComparison.OrdinalIgnoreCase));

                foreach (var file in asset.MatchedFiles)
                {
                    if (!File.Exists(file.FullPath)) continue;
                    if (isShared)
                    {
                        if (seenShared.Add(file.FullPath))
                        {
                            analysis.SharedFiles.Add(file);
                        }
                    }
                    else
                    {
                        if (seenExclusive.Add(file.FullPath))
                        {
                            analysis.ExclusiveFiles.Add(file);
                            analysis.ExclusiveBytes += file.SizeBytes;
                        }
                    }
                }
            }

            return analysis;
        }

        public static async Task<string> ExecuteDeletePackAsync(
            DeleteAnalysis analysis,
            string modsDirectory,
            string? savesDirectory,
            IProgress<TaskProgressInfo>? progress = null,
            CancellationToken ct = default)
        {
            return await Task.Run(() =>
            {
                string backupDir = Path.Combine(DirectoryDetector.GetBackupRoot(modsDirectory), "删除备份");
                Directory.CreateDirectory(backupDir);
                string safeName = PackageShareService.SanitizeFileName(analysis.Pack.DisplayName);
                string zipName = $"删除备份-{safeName}-{DateTime.Now:yyyyMMddHHmmss}.zip";
                string zipPath = Path.Combine(backupDir, zipName);
                string tmpZip = zipPath + ".part";

                byte[] buf = new byte[512 * 1024];
                int total = 1 + analysis.ExclusiveFiles.Count;
                int done = 0;

                using (var fs = new FileStream(tmpZip, FileMode.Create, FileAccess.Write, FileShare.None, 512 * 1024))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    string jsonRel = GetRelativeBackupEntryPath(analysis.Pack, modsDirectory, savesDirectory);
                    AddFileToZip(zip, analysis.Pack.JsonPath, jsonRel, CompressionLevel.Fastest, buf);
                    done++;

                    if (!string.IsNullOrEmpty(analysis.Pack.CoverPath) && File.Exists(analysis.Pack.CoverPath))
                    {
                        string? dir = Path.GetDirectoryName(jsonRel)?.Replace('\\', '/');
                        string covRel = string.IsNullOrEmpty(dir)
                            ? Path.GetFileName(analysis.Pack.CoverPath)
                            : $"{dir}/{Path.GetFileName(analysis.Pack.CoverPath)}";
                        AddFileToZip(zip, analysis.Pack.CoverPath, covRel, CompressionLevel.NoCompression, buf);
                    }

                    foreach (var f in analysis.ExclusiveFiles)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (File.Exists(f.FullPath))
                        {
                            AddFileToZip(zip, f.FullPath, "Mods/" + f.RelativeModsPath.TrimStart('/'), PackageShareService.GetSmartCompressionLevel(f.FullPath), buf);
                        }
                        done++;
                        if (done % 25 == 0 || done == total)
                        {
                            progress?.Report(new TaskProgressInfo
                            {
                                Title = $"正在备份并安全删除 {analysis.Pack.DisplayName}",
                                Current = done,
                                Total = total,
                                Detail = $"{done}/{total}"
                            });
                        }
                    }

                    string readme = $"这是「{analysis.Pack.DisplayName}」被删除前的自动备份。\r\n" +
                                    $"已保留与其他图包/存档共用的素材 {analysis.SharedFiles.Count} 个，仅备份并移除独占文件 {analysis.ExclusiveFiles.Count} 个。\r\n" +
                                    "恢复方法：把本压缩包内的 Mods / Saves 文件夹解压回对应的 Tabletop Simulator 目录即可。\r\n";
                    var readmeEntry = zip.CreateEntry("恢复方法.txt", CompressionLevel.Fastest);
                    using var sw = new StreamWriter(readmeEntry.Open(), new UTF8Encoding(false));
                    sw.Write(readme);
                }

                File.Move(tmpZip, zipPath, overwrite: true);

                // Delete pack JSON, cover, and exclusive files after backup zip succeeded
                if (File.Exists(analysis.Pack.JsonPath)) File.Delete(analysis.Pack.JsonPath);
                if (!string.IsNullOrEmpty(analysis.Pack.CoverPath) && File.Exists(analysis.Pack.CoverPath)) File.Delete(analysis.Pack.CoverPath);
                foreach (var f in analysis.ExclusiveFiles)
                {
                    if (File.Exists(f.FullPath)) File.Delete(f.FullPath);
                }

                return zipPath;
            }, ct);
        }

        public static List<OrphanEntry> ScanOrphans(
            IReadOnlyList<PackItem> allPacks,
            IReadOnlyList<CachedFileEntry> allCacheFiles)
        {
            var refMap = BuildUniversalReferenceMap(allPacks);
            var orphans = new List<OrphanEntry>();
            foreach (var f in allCacheFiles)
            {
                if (!refMap.ContainsKey(f.StemKey))
                {
                    orphans.Add(new OrphanEntry { File = f, IsSelected = true });
                }
            }
            return orphans.OrderByDescending(o => o.File.SizeBytes).ToList();
        }

        public static string ExportOrphanReport(
            string outputPath,
            int totalCacheCount,
            IReadOnlyList<OrphanEntry> orphans)
        {
            long totalBytes = orphans.Sum(o => o.File.SizeBytes);
            var sb = new StringBuilder();
            sb.AppendLine("TTS 孤儿资源扫描报告");
            sb.AppendLine($"生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"扫描缓存文件：{totalCacheCount} 个");
            sb.AppendLine($"被引用：{totalCacheCount - orphans.Count} 个");
            sb.AppendLine($"孤儿（未被任何工坊图包/本地存档/保存物品/暂存归档引用）：{orphans.Count} 个 ({PackItem.FormatBytes(totalBytes)})");
            sb.AppendLine();
            sb.AppendLine("== 孤儿文件列表 ==");
            foreach (var o in orphans)
            {
                sb.AppendLine($"{o.File.RelativeModsPath}  ({PackItem.FormatBytes(o.File.SizeBytes)})");
            }
            File.WriteAllText(outputPath, sb.ToString(), new UTF8Encoding(false));
            return outputPath;
        }

        public static async Task<RefreshCachePlan> AnalyzeRefreshableOldCacheAsync(
            PackItem pack,
            AppSettings settings,
            IProgress<TaskProgressInfo>? progress = null,
            CancellationToken ct = default)
        {
            var plan = new RefreshCachePlan();
            var candidates = pack.Assets
                .Where(a => a.IsCached && a.MatchedFiles.Count > 0)
                .ToList();

            if (candidates.Count == 0) return plan;

            using HttpClient client = DownloadService.CreateHttpClient(settings);
            int concurrency = Math.Clamp(settings.Concurrency, 1, 24);
            using var sem = new SemaphoreSlim(concurrency, concurrency);
            int done = 0;
            object lockObj = new object();

            var tasks = candidates.Select(async asset =>
            {
                if (asset.IsLocalFile || (!asset.CleanUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                                          !asset.CleanUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                {
                    lock (lockObj) plan.PreservedDeadOrLocalCount += asset.MatchedFiles.Count;
                    return;
                }

                await sem.WaitAsync(ct);
                try
                {
                    var status = await DownloadService.ProbeUrlStatusAsync(client, asset.CleanUrl, ct);
                    lock (lockObj)
                    {
                        done++;
                        if (status == ProbeStatus.Alive)
                        {
                            plan.RefreshableFiles.AddRange(asset.MatchedFiles.Where(f => File.Exists(f.FullPath)));
                        }
                        else
                        {
                            plan.PreservedDeadOrLocalCount += asset.MatchedFiles.Count;
                        }

                        if (done % 10 == 0 || done == candidates.Count)
                        {
                            progress?.Report(new TaskProgressInfo
                            {
                                Title = $"正在安全检测可刷新缓存 ({pack.DisplayName})",
                                Current = done,
                                Total = candidates.Count,
                                Detail = $"{done}/{candidates.Count} · 可安全刷新 {plan.RefreshableFiles.Count} · 保护保留 {plan.PreservedDeadOrLocalCount}"
                            });
                        }
                    }
                }
                finally
                {
                    sem.Release();
                }
            });

            await Task.WhenAll(tasks);
            plan.RefreshableFiles = plan.RefreshableFiles
                .GroupBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
            return plan;
        }

        public static async Task<int> ArchivePacksAsync(
            IReadOnlyList<PackItem> packs,
            string modsDirectory,
            string? savesDirectory,
            CancellationToken ct = default)
        {
            return await Task.Run(() =>
            {
                string archiveRoot = Path.Combine(DirectoryDetector.GetBackupRoot(modsDirectory), "暂存归档");
                int moved = 0;

                foreach (var p in packs)
                {
                    ct.ThrowIfCancellationRequested();
                    if (p.Category == PackCategory.Archived) continue;

                    string subFolder = p.Category switch
                    {
                        PackCategory.Workshop => "Workshop",
                        PackCategory.Saves => "Saves",
                        PackCategory.SavedObjects => "SavedObjects",
                        _ => "Workshop"
                    };

                    string targetDir;
                    if (p.Category == PackCategory.SavedObjects && !string.IsNullOrEmpty(savesDirectory))
                    {
                        string savedObjRoot = Path.Combine(savesDirectory, "Saved Objects");
                        string relDir = Path.GetDirectoryName(Path.GetRelativePath(savedObjRoot, p.JsonPath)) ?? string.Empty;
                        targetDir = Path.Combine(archiveRoot, subFolder, relDir);
                    }
                    else
                    {
                        targetDir = Path.Combine(archiveRoot, subFolder);
                    }

                    Directory.CreateDirectory(targetDir);
                    string destJson = Path.Combine(targetDir, Path.GetFileName(p.JsonPath));
                    if (File.Exists(p.JsonPath))
                    {
                        File.Move(p.JsonPath, destJson, overwrite: true);
                        moved++;
                    }
                    if (!string.IsNullOrEmpty(p.CoverPath) && File.Exists(p.CoverPath))
                    {
                        string destCover = Path.Combine(targetDir, Path.GetFileName(p.CoverPath));
                        File.Move(p.CoverPath, destCover, overwrite: true);
                    }
                }
                return moved;
            }, ct);
        }

        public static async Task<int> RestoreArchivedPacksAsync(
            IReadOnlyList<PackItem> packs,
            string modsDirectory,
            string? savesDirectory,
            CancellationToken ct = default)
        {
            return await Task.Run(() =>
            {
                string archiveRoot = Path.Combine(DirectoryDetector.GetBackupRoot(modsDirectory), "暂存归档");
                int restored = 0;

                foreach (var p in packs)
                {
                    ct.ThrowIfCancellationRequested();
                    if (p.Category != PackCategory.Archived) continue;

                    string destDir;
                    if (p.OriginCategory == PackCategory.Workshop)
                    {
                        destDir = Path.Combine(modsDirectory, "Workshop");
                    }
                    else if (p.OriginCategory == PackCategory.Saves && !string.IsNullOrEmpty(savesDirectory))
                    {
                        destDir = savesDirectory;
                    }
                    else if (p.OriginCategory == PackCategory.SavedObjects && !string.IsNullOrEmpty(savesDirectory))
                    {
                        string archivedSavedObjRoot = Path.Combine(archiveRoot, "SavedObjects");
                        string relDir = Path.GetDirectoryName(Path.GetRelativePath(archivedSavedObjRoot, p.JsonPath)) ?? string.Empty;
                        destDir = Path.Combine(savesDirectory, "Saved Objects", relDir);
                    }
                    else
                    {
                        destDir = Path.Combine(modsDirectory, "Workshop");
                    }

                    Directory.CreateDirectory(destDir);
                    string destJson = Path.Combine(destDir, Path.GetFileName(p.JsonPath));
                    if (File.Exists(p.JsonPath))
                    {
                        File.Move(p.JsonPath, destJson, overwrite: true);
                        restored++;
                    }
                    if (!string.IsNullOrEmpty(p.CoverPath) && File.Exists(p.CoverPath))
                    {
                        string destCover = Path.Combine(destDir, Path.GetFileName(p.CoverPath));
                        File.Move(p.CoverPath, destCover, overwrite: true);
                    }
                }
                return restored;
            }, ct);
        }

        private static string GetRelativeBackupEntryPath(PackItem pack, string modsDirectory, string? savesDirectory)
        {
            PackCategory effective = pack.Category == PackCategory.Archived ? pack.OriginCategory : pack.Category;
            return effective switch
            {
                PackCategory.Workshop => $"Mods/Workshop/{Path.GetFileName(pack.JsonPath)}",
                PackCategory.Saves => $"Saves/{Path.GetFileName(pack.JsonPath)}",
                _ => $"Saves/Saved Objects/{Path.GetFileName(pack.JsonPath)}"
            };
        }

        private static void AddFileToZip(ZipArchive zip, string sourcePath, string entryName, CompressionLevel level, byte[] buffer)
        {
            var entry = zip.CreateEntry(entryName.Replace('\\', '/'), level);
            entry.LastWriteTime = File.GetLastWriteTime(sourcePath);
            using var inS = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, buffer.Length);
            using var outS = entry.Open();
            int r;
            while ((r = inS.Read(buffer, 0, buffer.Length)) > 0)
            {
                outS.Write(buffer, 0, r);
            }
        }
    }
}
