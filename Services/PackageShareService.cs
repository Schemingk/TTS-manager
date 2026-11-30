using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SharpCompress.Archives;
using SharpCompress.Common;
using TtsManager.Models;

namespace TtsManager.Services
{
    public sealed class ExportResult
    {
        public string OutputPath { get; set; } = string.Empty;
        public int BundledAssetFiles { get; set; }
        public int UncachedRemoteCount { get; set; }
        public long OutputSizeBytes { get; set; }
    }

    public sealed class ImportResult
    {
        public int WrittenFiles { get; set; }
        public int OverwrittenFiles { get; set; }
        public bool CanUndo { get; set; }
    }

    public sealed class ShareResult
    {
        public string ArchivePath { get; set; } = string.Empty;
        public long ArchiveSizeBytes { get; set; }
        public bool ClipboardCopied { get; set; }
        public bool ClientLaunched { get; set; }
        public string StatusMessage { get; set; } = string.Empty;
    }

    public sealed class ImportTransaction
    {
        public string Timestamp { get; set; } = string.Empty;
        public string SourceArchive { get; set; } = string.Empty;
        public List<string> CreatedFiles { get; set; } = new List<string>();
        public List<string> OverwrittenFiles { get; set; } = new List<string>();
        public string OverwriteBackupZip { get; set; } = string.Empty;
    }

    public static class PackageShareService
    {
        private static readonly HashSet<string> IncompressibleExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp",
            ".mp3", ".ogg", ".wav",
            ".unity3d", ".assetbundle", ".bundle",
            ".pdf", ".mp4", ".webm",
            ".rawt", ".rawm"
        };

        public static CompressionLevel GetSmartCompressionLevel(string filePath)
        {
            string ext = Path.GetExtension(filePath);
            return IncompressibleExtensions.Contains(ext)
                ? CompressionLevel.NoCompression
                : CompressionLevel.Fastest;
        }

        public static string SanitizeFileName(string name)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
            {
                sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            }
            string cleaned = sb.ToString().Trim();
            return string.IsNullOrEmpty(cleaned) ? "未命名图包" : cleaned;
        }

        public static async Task<ExportResult> ExportPackAsync(
            PackItem pack,
            string outputZipPath,
            string modsDirectory,
            string? savesDirectory,
            IProgress<TaskProgressInfo>? progress = null,
            CancellationToken ct = default)
        {
            return await Task.Run(() => ExportPackSync(pack, outputZipPath, modsDirectory, savesDirectory, progress, ct), ct);
        }

        private static ExportResult ExportPackSync(
            PackItem pack,
            string outputZipPath,
            string modsDirectory,
            string? savesDirectory,
            IProgress<TaskProgressInfo>? progress,
            CancellationToken ct)
        {
            string? outDir = Path.GetDirectoryName(outputZipPath);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

            // Deduplicate cached files to pack
            var uniqueFiles = new Dictionary<string, CachedFileEntry>(StringComparer.OrdinalIgnoreCase);
            var uncachedUrls = new List<string>();
            foreach (var asset in pack.Assets)
            {
                if (asset.IsCached && asset.MatchedFiles.Count > 0)
                {
                    foreach (var f in asset.MatchedFiles)
                    {
                        if (File.Exists(f.FullPath))
                        {
                            uniqueFiles.TryAdd(f.RelativeModsPath, f);
                        }
                    }
                }
                else if (!asset.IsCached && !asset.IsLocalFile)
                {
                    uncachedUrls.Add(asset.CleanUrl);
                }
            }

            string jsonEntryPath = GetArchivePackRelativePath(pack, modsDirectory, savesDirectory);
            string? coverEntryPath = null;
            if (!string.IsNullOrEmpty(pack.CoverPath) && File.Exists(pack.CoverPath))
            {
                string? dirPart = Path.GetDirectoryName(jsonEntryPath)?.Replace('\\', '/');
                string coverName = Path.GetFileName(pack.CoverPath);
                coverEntryPath = string.IsNullOrEmpty(dirPart) ? coverName : $"{dirPart}/{coverName}";
            }

            int totalItems = 2 + (coverEntryPath != null ? 1 : 0) + uniqueFiles.Count;
            int done = 0;

            string tmpZip = outputZipPath + ".part";
            if (File.Exists(tmpZip)) File.Delete(tmpZip);

            byte[] buffer = new byte[1024 * 1024];
            long totalAssetBytes = 0;

            using (var fs = new FileStream(tmpZip, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                // 1. Pack JSON
                ct.ThrowIfCancellationRequested();
                WriteFileToZip(archive, pack.JsonPath, jsonEntryPath, CompressionLevel.Fastest, buffer);
                done++;

                // 2. Cover image
                if (coverEntryPath != null && pack.CoverPath != null)
                {
                    ct.ThrowIfCancellationRequested();
                    WriteFileToZip(archive, pack.CoverPath, coverEntryPath, CompressionLevel.NoCompression, buffer);
                    done++;
                }

                // 3. Cached assets
                var manifestResources = new List<object>(uniqueFiles.Count);
                foreach (var kv in uniqueFiles.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = kv.Value;
                    string entryZipPath = "Mods/" + entry.RelativeModsPath.TrimStart('/');
                    WriteFileToZip(archive, entry.FullPath, entryZipPath, GetSmartCompressionLevel(entry.FullPath), buffer);
                    totalAssetBytes += entry.SizeBytes;
                    manifestResources.Add(new
                    {
                        relative = entry.RelativeModsPath,
                        size = entry.SizeBytes
                    });

                    done++;
                    if (done % 25 == 0 || done == totalItems)
                    {
                        progress?.Report(new TaskProgressInfo
                        {
                            Title = $"正在极速打包 {pack.DisplayName}",
                            Current = done,
                            Total = totalItems,
                            Detail = $"{done}/{totalItems} ({PackItem.FormatBytes(totalAssetBytes)})"
                        });
                    }
                }

                // 4. 清单.txt
                var txt = new StringBuilder();
                txt.AppendLine("TTS 图包导出清单");
                txt.AppendLine();
                txt.AppendLine($"图包：{pack.DisplayName}");
                txt.AppendLine($"类别：{pack.CategoryLabel}");
                txt.AppendLine($"文件数：{uniqueFiles.Count} 个");
                txt.AppendLine($"总大小：{totalAssetBytes / (1024.0 * 1024.0):F2} MB");
                txt.AppendLine();
                txt.AppendLine("== 文件列表 ==");
                foreach (var kv in uniqueFiles.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                {
                    txt.AppendLine($"{kv.Key}  ({kv.Value.SizeBytes / 1024.0:F1} KB)");
                }
                if (uncachedUrls.Count > 0)
                {
                    txt.AppendLine();
                    txt.AppendLine($"== 未缓存网络链接 ({uncachedUrls.Count} 项) ==");
                    foreach (string u in uncachedUrls)
                    {
                        txt.AppendLine(u);
                    }
                }
                WriteTextToZip(archive, "清单.txt", txt.ToString(), CompressionLevel.Fastest);

                // 5. tts-tool-manifest.json
                var manifestObj = new
                {
                    format_version = 1,
                    generated_at = DateTime.UtcNow.ToString("O"),
                    pack = new
                    {
                        name = pack.DisplayName,
                        file = jsonEntryPath,
                        category = pack.Category.ToString()
                    },
                    resources = manifestResources,
                    remote_uncached = uncachedUrls
                };
                string manifestJson = JsonSerializer.Serialize(manifestObj, new JsonSerializerOptions { WriteIndented = true });
                WriteTextToZip(archive, "tts-tool-manifest.json", manifestJson, CompressionLevel.Fastest);
            }

            File.Move(tmpZip, outputZipPath, overwrite: true);
            var outInfo = new FileInfo(outputZipPath);

            return new ExportResult
            {
                OutputPath = outputZipPath,
                BundledAssetFiles = uniqueFiles.Count,
                UncachedRemoteCount = uncachedUrls.Count,
                OutputSizeBytes = outInfo.Length
            };
        }

        public static async Task<ExportResult> ExportFolderCopyAsync(
            PackItem pack,
            string destFolder,
            string modsDirectory,
            string? savesDirectory,
            IProgress<TaskProgressInfo>? progress = null,
            CancellationToken ct = default)
        {
            return await Task.Run(() =>
            {
                Directory.CreateDirectory(destFolder);
                string jsonRel = GetArchivePackRelativePath(pack, modsDirectory, savesDirectory);
                string jsonDest = Path.Combine(destFolder, jsonRel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(jsonDest)!);
                File.Copy(pack.JsonPath, jsonDest, overwrite: true);

                if (!string.IsNullOrEmpty(pack.CoverPath) && File.Exists(pack.CoverPath))
                {
                    string coverDest = Path.Combine(Path.GetDirectoryName(jsonDest)!, Path.GetFileName(pack.CoverPath));
                    File.Copy(pack.CoverPath, coverDest, overwrite: true);
                }

                var uniqueFiles = new Dictionary<string, CachedFileEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var a in pack.Assets)
                {
                    if (a.IsCached)
                    {
                        foreach (var f in a.MatchedFiles)
                        {
                            if (File.Exists(f.FullPath)) uniqueFiles.TryAdd(f.RelativeModsPath, f);
                        }
                    }
                }

                int total = uniqueFiles.Count;
                int done = 0;
                long totalBytes = 0;
                foreach (var kv in uniqueFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    string dst = Path.Combine(destFolder, "Mods", kv.Value.RelativeModsPath.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    File.Copy(kv.Value.FullPath, dst, overwrite: true);
                    totalBytes += kv.Value.SizeBytes;
                    done++;
                    if (done % 25 == 0 || done == total)
                    {
                        progress?.Report(new TaskProgressInfo
                        {
                            Title = $"正在复制导出 {pack.DisplayName}",
                            Current = done,
                            Total = Math.Max(1, total),
                            Detail = $"{done}/{total}"
                        });
                    }
                }

                return new ExportResult
                {
                    OutputPath = destFolder,
                    BundledAssetFiles = uniqueFiles.Count,
                    UncachedRemoteCount = pack.MissingCount,
                    OutputSizeBytes = totalBytes
                };
            }, ct);
        }

        public static async Task<ShareResult> SharePackAsync(
            PackItem pack,
            ShareTarget target,
            string modsDirectory,
            string? savesDirectory,
            IProgress<TaskProgressInfo>? progress = null,
            CancellationToken ct = default)
        {
            string shareDir = Path.Combine(DirectoryDetector.GetBackupRoot(modsDirectory), "分享临时包");
            Directory.CreateDirectory(shareDir);
            string zipPath = Path.Combine(shareDir, SanitizeFileName(pack.DisplayName) + ".zip");

            bool needRebuild = !File.Exists(zipPath) ||
                               new FileInfo(zipPath).Length == 0 ||
                               File.GetLastWriteTimeUtc(zipPath) < pack.LastWriteUtc;

            if (needRebuild)
            {
                await ExportPackAsync(pack, zipPath, modsDirectory, savesDirectory, progress, ct);
            }

            long sizeBytes = new FileInfo(zipPath).Length;
            bool copied = ShellInterop.TrySetClipboardFileDrop(zipPath, out string? clipErr);

            bool launched = false;
            if (target != ShareTarget.CopyOnly)
            {
                launched = TryLaunchChatClient(target);
            }

            string targetLabel = target switch
            {
                ShareTarget.QQ => "QQ",
                ShareTarget.WeChat => "微信",
                ShareTarget.Kook => "KOOK",
                _ => "剪贴板"
            };

            string msg;
            if (target == ShareTarget.CopyOnly)
            {
                msg = copied
                    ? $"已打包并复制到剪贴板（{PackItem.FormatBytes(sizeBytes)}），可直接在聊天窗口 Ctrl+V 发送。"
                    : $"已打包到 {zipPath}，但复制到剪贴板失败：{clipErr}";
            }
            else if (copied && launched)
            {
                msg = $"已复制文件到剪贴板并拉起 {targetLabel}，在聊天窗口 Ctrl+V 即可发送。";
            }
            else if (copied)
            {
                msg = $"已复制文件到剪贴板，请手动切换到 {targetLabel} 后 Ctrl+V 发送。";
            }
            else
            {
                ShellInterop.OpenInExplorerSelect(zipPath);
                msg = $"已打包到 {zipPath}，复制到剪贴板失败（{clipErr}），请直接拖入 {targetLabel} 发送。";
            }

            if (target == ShareTarget.Kook && sizeBytes > 300L * 1024 * 1024)
            {
                msg += " 提示：该压缩包超过 300 MB，KOOK 单文件上限为 300 MB，建议改用 QQ 群文件发送。";
            }

            return new ShareResult
            {
                ArchivePath = zipPath,
                ArchiveSizeBytes = sizeBytes,
                ClipboardCopied = copied,
                ClientLaunched = launched,
                StatusMessage = msg
            };
        }

        public static string BuildGroupShareCaption(PackItem pack, string archiveFileName)
        {
            return $"【桌游图包】{pack.DisplayName}\n" +
                   $"下载：群文件里找「{archiveFileName}」\n" +
                   $"用法：把压缩包拖进「TTS 图包管家」即可自动安装；没有工具就解压到 Tabletop Simulator 目录（Mods 的上一级）。\n" +
                   $"包里带「清单.txt」，可以核对文件是否齐全。";
        }

        public static async Task<ImportResult> ImportArchiveAsync(
            string archivePath,
            string modsDirectory,
            string? savesDirectory,
            IProgress<TaskProgressInfo>? progress = null,
            CancellationToken ct = default)
        {
            return await Task.Run(() => ImportArchiveSync(archivePath, modsDirectory, savesDirectory, progress, ct), ct);
        }

        private static ImportResult ImportArchiveSync(
            string archivePath,
            string modsDirectory,
            string? savesDirectory,
            IProgress<TaskProgressInfo>? progress,
            CancellationToken ct)
        {
            string ext = Path.GetExtension(archivePath).ToLowerInvariant();
            if (ext is not (".zip" or ".rar" or ".ttsmod"))
            {
                throw new NotSupportedException($"暂不支持该压缩包格式: {ext}");
            }

            string undoDir = Path.Combine(DirectoryDetector.GetBackupRoot(modsDirectory), "导入撤销备份");
            Directory.CreateDirectory(undoDir);
            string txPath = Path.Combine(undoDir, "last-import-transaction.json");
            string overwriteZipPath = Path.Combine(undoDir, "last-overwrite-backup.zip");

            var tx = new ImportTransaction
            {
                Timestamp = DateTime.UtcNow.ToString("O"),
                SourceArchive = archivePath,
                OverwriteBackupZip = overwriteZipPath
            };

            var fileTargets = new List<(IArchiveEntry entry, string destPath)>();

            using IArchive archive = ArchiveFactory.Open(archivePath);
            var entries = archive.Entries.Where(e => !e.IsDirectory).ToList();

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                string rawKey = (entry.Key ?? string.Empty).Replace('\\', '/').TrimStart('/');
                if (string.IsNullOrEmpty(rawKey)) continue;
                if (rawKey.Contains("../", StringComparison.Ordinal) || rawKey.Contains("..\\", StringComparison.Ordinal) || Path.IsPathRooted(rawKey))
                {
                    throw new InvalidDataException($"压缩包内含不安全路径: {rawKey}");
                }

                string fileName = Path.GetFileName(rawKey);
                if (fileName.Equals("清单.txt", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("tts-tool-manifest.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? mappedDest = MapArchiveEntryToDestination(rawKey, modsDirectory, savesDirectory);
                if (mappedDest != null)
                {
                    fileTargets.Add((entry, mappedDest));
                }
            }

            if (fileTargets.Count == 0)
            {
                throw new InvalidDataException("未在压缩包内找到标准的 TTS 目录结构（例如 Workshop、Images、Models 或 Saves）。");
            }

            // Back up existing files that will be overwritten
            var toOverwrite = fileTargets.Where(t => File.Exists(t.destPath)).Select(t => t.destPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (toOverwrite.Count > 0)
            {
                if (File.Exists(overwriteZipPath)) File.Delete(overwriteZipPath);
                byte[] buf = new byte[256 * 1024];
                using var bfs = new FileStream(overwriteZipPath, FileMode.Create, FileAccess.Write, FileShare.None);
                using var bzip = new ZipArchive(bfs, ZipArchiveMode.Create);
                for (int idx = 0; idx < toOverwrite.Count; idx++)
                {
                    ct.ThrowIfCancellationRequested();
                    string orig = toOverwrite[idx];
                    // Store under entry name "bak/<idx>" and keep exact path in tx.OverwrittenFiles
                    WriteFileToZip(bzip, orig, $"bak/{idx}", CompressionLevel.NoCompression, buf);
                    tx.OverwrittenFiles.Add(orig);
                }
            }
            else if (File.Exists(overwriteZipPath))
            {
                File.Delete(overwriteZipPath);
            }

            var overwrittenSet = new HashSet<string>(tx.OverwrittenFiles, StringComparer.OrdinalIgnoreCase);
            int total = fileTargets.Count;
            int done = 0;

            foreach (var (entry, destPath) in fileTargets)
            {
                ct.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                bool existed = File.Exists(destPath);
                string tmp = destPath + ".part";
                using (var inStream = entry.OpenEntryStream())
                using (var outStream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024))
                {
                    inStream.CopyTo(outStream);
                }
                File.Move(tmp, destPath, overwrite: true);

                if (!existed && !overwrittenSet.Contains(destPath))
                {
                    tx.CreatedFiles.Add(destPath);
                }

                done++;
                if (done % 25 == 0 || done == total)
                {
                    progress?.Report(new TaskProgressInfo
                    {
                        Title = "正在安全导入图包",
                        Current = done,
                        Total = total,
                        Detail = $"{done}/{total}"
                    });
                }
            }

            File.WriteAllText(txPath, JsonSerializer.Serialize(tx, new JsonSerializerOptions { WriteIndented = true }));

            return new ImportResult
            {
                WrittenFiles = fileTargets.Count,
                OverwrittenFiles = tx.OverwrittenFiles.Count,
                CanUndo = true
            };
        }

        public static bool HasPendingUndo(string modsDirectory)
        {
            if (!DirectoryDetector.IsValidModsDirectory(modsDirectory)) return false;
            string txPath = Path.Combine(DirectoryDetector.GetBackupRoot(modsDirectory), "导入撤销备份", "last-import-transaction.json");
            return File.Exists(txPath);
        }

        public static async Task<(int removedCreated, int restoredOverwritten)> UndoLastImportAsync(
            string modsDirectory,
            CancellationToken ct = default)
        {
            return await Task.Run(() =>
            {
                string undoDir = Path.Combine(DirectoryDetector.GetBackupRoot(modsDirectory), "导入撤销备份");
                string txPath = Path.Combine(undoDir, "last-import-transaction.json");
                if (!File.Exists(txPath))
                {
                    throw new InvalidOperationException("没有可撤销的最近一次导入记录。");
                }

                var tx = JsonSerializer.Deserialize<ImportTransaction>(File.ReadAllText(txPath))
                         ?? throw new InvalidDataException("导入记录已损坏。");

                int removed = 0;
                foreach (string created in tx.CreatedFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    if (File.Exists(created))
                    {
                        File.Delete(created);
                        removed++;
                    }
                }

                int restored = 0;
                if (tx.OverwrittenFiles.Count > 0 && File.Exists(tx.OverwriteBackupZip))
                {
                    using var fs = new FileStream(tx.OverwriteBackupZip, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
                    for (int idx = 0; idx < tx.OverwrittenFiles.Count; idx++)
                    {
                        ct.ThrowIfCancellationRequested();
                        string dest = tx.OverwrittenFiles[idx];
                        var entry = zip.GetEntry($"bak/{idx}");
                        if (entry != null)
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                            string tmp = dest + ".part";
                            using (var inS = entry.Open())
                            using (var outS = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                            {
                                inS.CopyTo(outS);
                            }
                            File.Move(tmp, dest, overwrite: true);
                            restored++;
                        }
                    }
                }

                File.Delete(txPath);
                if (File.Exists(tx.OverwriteBackupZip)) File.Delete(tx.OverwriteBackupZip);
                return (removed, restored);
            }, ct);
        }

        private static string? MapArchiveEntryToDestination(string normPath, string modsDirectory, string? savesDirectory)
        {
            string[] parts = normPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return null;

            for (int i = 0; i < parts.Length; i++)
            {
                string seg = parts[i];
                if (seg.Equals("Mods", StringComparison.OrdinalIgnoreCase) && i + 1 < parts.Length)
                {
                    string sub = string.Join(Path.DirectorySeparatorChar, parts.Skip(i + 1));
                    return Path.Combine(modsDirectory, sub);
                }
                if (seg.Equals("Saves", StringComparison.OrdinalIgnoreCase) && i + 1 < parts.Length && !string.IsNullOrEmpty(savesDirectory))
                {
                    string sub = string.Join(Path.DirectorySeparatorChar, parts.Skip(i + 1));
                    return Path.Combine(savesDirectory, sub);
                }
                if (seg.Equals("Workshop", StringComparison.OrdinalIgnoreCase) ||
                    DirectoryDetector.StandardCacheSubfolders.Any(s => s.Equals(seg, StringComparison.OrdinalIgnoreCase)))
                {
                    string sub = string.Join(Path.DirectorySeparatorChar, parts.Skip(i));
                    return Path.Combine(modsDirectory, sub);
                }
            }

            // Fallback: if top-level .json or cover image directly inside archive root
            if (parts.Length == 1)
            {
                string ext = Path.GetExtension(parts[0]).ToLowerInvariant();
                if (ext is ".json" or ".png" or ".jpg" or ".jpeg")
                {
                    return Path.Combine(modsDirectory, "Workshop", parts[0]);
                }
            }
            return null;
        }

        private static string GetArchivePackRelativePath(PackItem pack, string modsDirectory, string? savesDirectory)
        {
            if (pack.Category == PackCategory.Workshop ||
                (pack.Category == PackCategory.Archived && pack.OriginCategory == PackCategory.Workshop))
            {
                return $"Mods/Workshop/{Path.GetFileName(pack.JsonPath)}";
            }

            if (pack.Category == PackCategory.Saves ||
                (pack.Category == PackCategory.Archived && pack.OriginCategory == PackCategory.Saves))
            {
                return $"Saves/{Path.GetFileName(pack.JsonPath)}";
            }

            if (!string.IsNullOrEmpty(savesDirectory))
            {
                string savedObjDir = Path.Combine(savesDirectory, "Saved Objects");
                if (pack.JsonPath.StartsWith(savedObjDir, StringComparison.OrdinalIgnoreCase))
                {
                    string rel = Path.GetRelativePath(savedObjDir, pack.JsonPath).Replace('\\', '/');
                    return $"Saves/Saved Objects/{rel}";
                }
            }
            return $"Saves/Saved Objects/{Path.GetFileName(pack.JsonPath)}";
        }

        private static void WriteFileToZip(
            ZipArchive archive,
            string sourcePath,
            string entryName,
            CompressionLevel level,
            byte[] buffer)
        {
            var entry = archive.CreateEntry(entryName.Replace('\\', '/'), level);
            entry.LastWriteTime = File.GetLastWriteTime(sourcePath);
            using var inStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, buffer.Length);
            using var outStream = entry.Open();
            int read;
            while ((read = inStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                outStream.Write(buffer, 0, read);
            }
        }

        private static void WriteTextToZip(ZipArchive archive, string entryName, string text, CompressionLevel level)
        {
            var entry = archive.CreateEntry(entryName, level);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(text);
        }

        private static bool TryLaunchChatClient(ShareTarget target)
        {
            try
            {
                string? exe = null;
                if (target == ShareTarget.QQ)
                {
                    exe = FindExistingExecutable(
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tencent", "QQNT", "QQ.exe"),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Tencent", "QQ", "Bin", "QQScLauncher.exe"),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Tencent", "QQ", "Bin", "QQ.exe"));
                    if (exe == null)
                    {
                        ShellInterop.OpenUri("tencent://");
                        return true;
                    }
                }
                else if (target == ShareTarget.WeChat)
                {
                    exe = FindExistingExecutable(
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tencent", "WeChat", "WeChat.exe"),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Tencent", "WeChat", "WeChat.exe"),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tencent", "Weixin", "Weixin.exe"));
                    if (exe == null)
                    {
                        ShellInterop.OpenUri("weixin://");
                        return true;
                    }
                }
                else if (target == ShareTarget.Kook)
                {
                    string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    exe = FindExistingExecutable(
                        Path.Combine(local, "KOOK", "KOOK.exe"),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "KOOK", "KOOK.exe"));
                    if (exe == null)
                    {
                        ShellInterop.OpenUri("kook://");
                        return true;
                    }
                }

                if (exe != null)
                {
                    Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
                    return true;
                }
            }
            catch
            {
                // Ignore launch failure; clipboard already has file
            }
            return false;
        }

        private static string? FindExistingExecutable(params string[] candidates)
        {
            foreach (string c in candidates)
            {
                if (File.Exists(c)) return c;
            }
            return null;
        }
    }
}
