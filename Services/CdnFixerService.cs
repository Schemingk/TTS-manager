using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TtsManager.Models;

namespace TtsManager.Services
{
    public sealed class CdnFixResult
    {
        public int RewrittenUrls { get; set; }
        public int RescuedCacheFiles { get; set; }
        public int HardLinkedCount { get; set; }
        public int CopiedCount { get; set; }
        public string? BackupPath { get; set; }
        public bool JsonModified { get; set; }
    }

    public static class CdnFixerService
    {
        private static readonly Regex RawOldCloudRegex = new Regex(
            @"https?:(\\/|/)(\\/|/)cloud-\d*\.steamusercontent\.com",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RawHttpAkamaiRegex = new Regex(
            @"http:(\\/|/)(\\/|/)steamusercontent-a\.akamaihd\.net",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static async Task<CdnFixResult> FixPackAsync(
            PackItem pack,
            string modsDirectory,
            Dictionary<string, List<CachedFileEntry>> cacheIndex,
            CancellationToken ct = default)
        {
            return await Task.Run(() => FixPackSync(pack, modsDirectory, cacheIndex, ct), ct);
        }

        private static CdnFixResult FixPackSync(
            PackItem pack,
            string modsDirectory,
            Dictionary<string, List<CachedFileEntry>> cacheIndex,
            CancellationToken ct)
        {
            var result = new CdnFixResult();
            string backupRoot = DirectoryDetector.GetBackupRoot(modsDirectory);
            string linkBackupDir = Path.Combine(backupRoot, "链接修复备份");

            byte[] originalBytes = File.ReadAllBytes(pack.JsonPath);
            ParsedPackInfo parsed = LenientJsonScanner.ScanBytes(
                originalBytes,
                Path.GetFileNameWithoutExtension(pack.JsonPath),
                collectUrlSpans: true);

            var replacements = new List<(int start, int end, byte[] newBytes)>();
            if (parsed.UrlSpans != null)
            {
                foreach (var span in parsed.UrlSpans)
                {
                    ct.ThrowIfCancellationRequested();
                    string updated = RawOldCloudRegex.Replace(
                        span.RawEscapedContent,
                        m => $"https:{m.Groups[1].Value}{m.Groups[2].Value}steamusercontent-a.akamaihd.net");
                    updated = RawHttpAkamaiRegex.Replace(
                        updated,
                        m => $"https:{m.Groups[1].Value}{m.Groups[2].Value}steamusercontent-a.akamaihd.net");

                    if (!string.Equals(updated, span.RawEscapedContent, StringComparison.Ordinal))
                    {
                        replacements.Add((span.ContentStart, span.ContentEnd, Encoding.UTF8.GetBytes(updated)));
                        result.RewrittenUrls++;
                    }
                }
            }

            if (replacements.Count > 0)
            {
                Directory.CreateDirectory(linkBackupDir);
                string timestamp = DateTime.Now.ToString("yyyyMMddHHmmss");
                string backupName = $"{pack.Category}_{Path.GetFileName(pack.JsonPath)}.{timestamp}.bak.json";
                string backupPath = Path.Combine(linkBackupDir, backupName);
                File.Copy(pack.JsonPath, backupPath, overwrite: true);
                result.BackupPath = backupPath;

                using var ms = new MemoryStream(originalBytes.Length + 4096);
                int cursor = 0;
                foreach (var rep in replacements)
                {
                    if (rep.start > cursor)
                    {
                        ms.Write(originalBytes, cursor, rep.start - cursor);
                    }
                    ms.Write(rep.newBytes, 0, rep.newBytes.Length);
                    cursor = rep.end;
                }
                if (cursor < originalBytes.Length)
                {
                    ms.Write(originalBytes, cursor, originalBytes.Length - cursor);
                }

                byte[] finalBytes = ms.ToArray();
                // Re-scan in memory to collect updated URLs for cache rescue
                parsed = LenientJsonScanner.ScanBytes(finalBytes, pack.DisplayName, collectUrlSpans: false);

                string tmpPath = pack.JsonPath + ".tmp";
                File.WriteAllBytes(tmpPath, finalBytes);
                File.Move(tmpPath, pack.JsonPath, overwrite: true);
                result.JsonModified = true;
            }

            // Local cache auto-mapping (rescue httpcloud1..9... files to httpssteamusercontentaakamaihdnet...)
            var rescuedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawUrl in parsed.RawUrls)
            {
                ct.ThrowIfCancellationRequested();
                string clean = AssetRef.NormalizeCleanUrl(rawUrl);
                string newStem = AssetRef.ComputeStem(clean);
                string newStemKey = newStem.ToLowerInvariant();

                if (cacheIndex.ContainsKey(newStemKey))
                {
                    continue;
                }

                foreach (string legacyStemKey in AssetRef.GetLegacyCandidateStemKeys(clean))
                {
                    if (!cacheIndex.TryGetValue(legacyStemKey, out var legacyEntries))
                    {
                        continue;
                    }

                    foreach (var entry in legacyEntries)
                    {
                        if (!File.Exists(entry.FullPath)) continue;
                        string ext = Path.GetExtension(entry.FileName);
                        string targetFileName = newStem + ext;
                        string targetPath = Path.Combine(modsDirectory, entry.Subfolder, targetFileName);
                        if (!rescuedTargets.Add(targetPath)) continue;

                        if (!File.Exists(targetPath))
                        {
                            ShellInterop.TryHardLinkOrCopy(entry.FullPath, targetPath, out bool hardLinked);
                            result.RescuedCacheFiles++;
                            if (hardLinked) result.HardLinkedCount++;
                            else result.CopiedCount++;
                        }
                    }
                }
            }

            return result;
        }

        public static int TidyStrayBackups(string modsDirectory)
        {
            string workshop = Path.Combine(modsDirectory, "Workshop");
            if (!Directory.Exists(workshop)) return 0;

            string destDir = Path.Combine(DirectoryDetector.GetBackupRoot(modsDirectory), "链接修复备份");
            int moved = 0;

            foreach (string file in Directory.EnumerateFiles(workshop, "*.tts-tool-bak-*", SearchOption.TopDirectoryOnly))
            {
                Directory.CreateDirectory(destDir);
                string destPath = Path.Combine(destDir, Path.GetFileName(file));
                if (!File.Exists(destPath))
                {
                    File.Move(file, destPath);
                    moved++;
                }
            }
            return moved;
        }
    }
}
