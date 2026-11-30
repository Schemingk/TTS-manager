using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TtsManager.Models;
using TtsManager.Services;
using TtsManager.ViewModels;

namespace TtsManager.Services
{
    public static class SelfTestRunner
    {
        public static async Task<int> RunAsync(string reportPath)
        {
            var sb = new StringBuilder();
            bool allPassed = true;

            void Record(string name, bool passed, string detail)
            {
                if (!passed) allPassed = false;
                sb.AppendLine($"[{(passed ? "PASS" : "FAIL")}] {name}: {detail}");
            }

            string? sandboxRoot = null;

            try
            {
                // Isolated Temp Sandbox End-to-End Tests
                sandboxRoot = Path.Combine(Path.GetTempPath(), $"TtsManagerSelfTest_{Guid.NewGuid():N}");
                string modsDir = Path.Combine(sandboxRoot, "Mods");
                string savesDir = Path.Combine(sandboxRoot, "Saves");
                Directory.CreateDirectory(Path.Combine(modsDir, "Workshop"));
                Directory.CreateDirectory(Path.Combine(modsDir, "Images"));
                Directory.CreateDirectory(Path.Combine(modsDir, "Models"));
                Directory.CreateDirectory(savesDir);
                Directory.CreateDirectory(Path.Combine(savesDir, "Saved Objects"));

                string sandboxIndexPath = Path.Combine(sandboxRoot, "sandbox-index.json");
                var sandboxIdx = new IndexCacheService(sandboxIndexPath);

                // Seed files
                string urlOld = "http://cloud-3.steamusercontent.com/ugc/111/AAA/";
                string urlNewExpected = "https://steamusercontent-a.akamaihd.net/ugc/111/AAA/";
                string urlAlreadyNew = "https://steamusercontent-a.akamaihd.net/ugc/222/BBB/";
                string urlLegacyFor222 = "http://cloud-2.steamusercontent.com/ugc/222/BBB/";
                string urlShared = "https://steamusercontent-a.akamaihd.net/ugc/333/SHARED/";
                string urlSaveOnly = "https://steamusercontent-a.akamaihd.net/ugc/444/SAVEONLY/";

                byte[] fakePng = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6 };
                string old111Path = Path.Combine(modsDir, "Images", AssetRef.ComputeStem(urlOld) + ".png");
                string old222Path = Path.Combine(modsDir, "Images", AssetRef.ComputeStem(urlLegacyFor222) + ".jpg");
                string sharedPath = Path.Combine(modsDir, "Images", AssetRef.ComputeStem(urlShared) + ".png");
                string saveOnlyPath = Path.Combine(modsDir, "Images", AssetRef.ComputeStem(urlSaveOnly) + ".png");
                string orphanPath = Path.Combine(modsDir, "Images", "httporphanunused999.png");

                await File.WriteAllBytesAsync(old111Path, fakePng);
                await File.WriteAllBytesAsync(old222Path, fakePng);
                await File.WriteAllBytesAsync(sharedPath, fakePng);
                await File.WriteAllBytesAsync(saveOnlyPath, fakePng);
                await File.WriteAllBytesAsync(orphanPath, fakePng);

                string modJsonPath = Path.Combine(modsDir, "Workshop", "1001.json");
                string modCoverPath = Path.Combine(modsDir, "Workshop", "1001.png");
                await File.WriteAllBytesAsync(modCoverPath, fakePng);
                string modJson = $@"{{
  ""SaveName"": ""测试图包A"",
  ""GameMode"": ""CardGame"",
  ""LuaScript"": ""-- keep this intact: {urlOld}"",
  ""ObjectStates"": [
    {{
      ""Nickname"": ""Deck"",
      ""CustomImage"": {{
        ""ImageURL"": ""{urlOld}"",
        ""ImageSecondaryURL"": ""{urlAlreadyNew}""
      }},
      ""CustomMesh"": {{
        ""DiffuseURL"": ""{urlShared}""
      }}
    }}
  ]
}}";
                await File.WriteAllTextAsync(modJsonPath, modJson, new UTF8Encoding(false));

                string saveJsonPath = Path.Combine(savesDir, "TS_Save_1.json");
                string saveJson = $@"{{
  ""SaveName"": ""测试存档1"",
  ""ObjectStates"": [
    {{
      ""CustomImage"": {{
        ""ImageURL"": ""{urlShared}"",
        ""ImageSecondaryURL"": ""{urlSaveOnly}""
      }}
    }}
  ]
}}";
                await File.WriteAllTextAsync(saveJsonPath, saveJson, new UTF8Encoding(false));

                // Test 0: Cold + Warm Incremental Scan Verification in Sandbox
                var scan1 = await sandboxIdx.ScanAllAsync(modsDir, savesDir);
                var scanWarm = await sandboxIdx.ScanAllAsync(modsDir, savesDir);
                bool cacheIdxOk = scan1.ParseErrors == 0 &&
                                  scan1.Packs.Count == 2 &&
                                  scan1.CacheMisses == 2 &&
                                  scanWarm.CacheHits == 2 &&
                                  scanWarm.CacheMisses == 0;
                Record("Sandbox_IncrementalIndex_ColdAndWarm", cacheIdxOk,
                    $"ColdMisses={scan1.CacheMisses}, WarmHits={scanWarm.CacheHits}, WarmMisses={scanWarm.CacheMisses}, WarmElapsed={scanWarm.ElapsedMs}ms");

                // Test A: CDN Fix + Hardlink Local Cache Rescue
                var modPack = scan1.Packs.Single(p => p.JsonPath == modJsonPath);
                var fixRes = await CdnFixerService.FixPackAsync(modPack, modsDir, scan1.CacheIndex);
                string fixedText = await File.ReadAllTextAsync(modJsonPath);

                string expectedNew111 = Path.Combine(modsDir, "Images", AssetRef.ComputeStem(urlNewExpected) + ".png");
                string expectedNew222 = Path.Combine(modsDir, "Images", AssetRef.ComputeStem(urlAlreadyNew) + ".jpg");
                var scanAfterFix = await sandboxIdx.ScanAllAsync(modsDir, savesDir);
                var fixedPack = scanAfterFix.Packs.Single(p => p.JsonPath == modJsonPath);

                bool testA = fixRes.RewrittenUrls == 1 &&
                             fixRes.RescuedCacheFiles == 2 &&
                             fixedText.Contains($"\"ImageURL\": \"{urlNewExpected}\"", StringComparison.Ordinal) &&
                             fixedText.Contains($"\"-- keep this intact: {urlOld}\"", StringComparison.Ordinal) &&
                             File.Exists(fixRes.BackupPath) &&
                             File.Exists(expectedNew111) &&
                             File.Exists(expectedNew222) &&
                             fixedPack.MissingCount == 0 &&
                             fixedPack.OldCdnCount == 0 &&
                             fixedPack.RescuableLegacyCacheCount == 0;
                Record("Sandbox_CdnFix_And_CacheRescue", testA,
                    $"Rewritten={fixRes.RewrittenUrls}, Rescued={fixRes.RescuedCacheFiles}, HardLinks={fixRes.HardLinkedCount}, PostMissing={fixedPack.MissingCount}");

                // Test B: Smart Export + Import + 1-Click Undo
                string exportZip = Path.Combine(sandboxRoot, "export_test.zip");
                var exportRes = await PackageShareService.ExportPackAsync(fixedPack, exportZip, modsDir, savesDir);

                bool storeCheck = false;
                bool manifestCheck = false;
                using (var zf = ZipFile.OpenRead(exportZip))
                {
                    var manifestEntry = zf.GetEntry("tts-tool-manifest.json");
                    var txtEntry = zf.GetEntry("清单.txt");
                    var pngEntry = zf.Entries.FirstOrDefault(e => e.FullName.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
                    var jsonEntry = zf.Entries.FirstOrDefault(e => e.FullName.EndsWith("1001.json", StringComparison.OrdinalIgnoreCase));
                    manifestCheck = manifestEntry != null && txtEntry != null && jsonEntry != null;
                    storeCheck = pngEntry != null && pngEntry.CompressedLength == pngEntry.Length;
                }

                // Delete 1001.json & overwrite sharedPath with dummy bytes, then import & undo
                File.Delete(modJsonPath);
                byte[] origSharedBytes = await File.ReadAllBytesAsync(sharedPath);
                await File.WriteAllBytesAsync(sharedPath, new byte[] { 9, 9, 9 });
                var importRes = await PackageShareService.ImportArchiveAsync(exportZip, modsDir, savesDir);
                bool restoredAfterImport = File.Exists(modJsonPath) && (await File.ReadAllBytesAsync(sharedPath)).SequenceEqual(origSharedBytes);

                var (removedCreated, restoredOverwritten) = await PackageShareService.UndoLastImportAsync(modsDir);
                bool undoOk = !File.Exists(modJsonPath) && (await File.ReadAllBytesAsync(sharedPath)).SequenceEqual(new byte[] { 9, 9, 9 });

                // Re-import so modPack exists again for Test C
                await File.WriteAllBytesAsync(sharedPath, origSharedBytes);
                await PackageShareService.ImportArchiveAsync(exportZip, modsDir, savesDir);

                Record("Sandbox_SmartExport_Import_Undo", storeCheck && manifestCheck && restoredAfterImport && undoOk,
                    $"ExportAssets={exportRes.BundledAssetFiles}, StorePng={storeCheck}, Imported={importRes.WrittenFiles}, UndoRemoved={removedCreated}, UndoRestored={restoredOverwritten}");

                // Test C: Orphan Protection + Cold-Storage Archive + Smart Delete
                var scanC = await sandboxIdx.ScanAllAsync(modsDir, savesDir);
                var orphans = CacheMaintenanceService.ScanOrphans(scanC.Packs, scanC.AllCacheFiles);
                var orphanPaths = orphans.Select(o => o.File.FullPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                bool orphanOk = orphanPaths.Contains(orphanPath, StringComparer.OrdinalIgnoreCase) &&
                                !orphanPaths.Contains(sharedPath, StringComparer.OrdinalIgnoreCase) &&
                                !orphanPaths.Contains(saveOnlyPath, StringComparer.OrdinalIgnoreCase) &&
                                !orphanPaths.Contains(expectedNew111, StringComparer.OrdinalIgnoreCase);

                var packC = scanC.Packs.Single(p => p.JsonPath == modJsonPath);
                int archCount = await CacheMaintenanceService.ArchivePacksAsync(new[] { packC }, modsDir, savesDir);
                var scanArchived = await sandboxIdx.ScanAllAsync(modsDir, savesDir);
                var archivedItem = scanArchived.Packs.Single(p => p.Category == PackCategory.Archived);
                var orphansWhileArchived = CacheMaintenanceService.ScanOrphans(scanArchived.Packs, scanArchived.AllCacheFiles)
                    .Select(o => o.File.FullPath)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                bool archiveProtectsAssets = archCount == 1 &&
                                             !File.Exists(modJsonPath) &&
                                             orphansWhileArchived.SequenceEqual(orphanPaths, StringComparer.OrdinalIgnoreCase);

                int restCount = await CacheMaintenanceService.RestoreArchivedPacksAsync(new[] { archivedItem }, modsDir, savesDir);
                var scanRestored = await sandboxIdx.ScanAllAsync(modsDir, savesDir);
                var restoredMod = scanRestored.Packs.Single(p => p.JsonPath == modJsonPath);
                var delAnalysis = CacheMaintenanceService.AnalyzeDeletePack(restoredMod, scanRestored.Packs);
                string delBackupZip = await CacheMaintenanceService.ExecuteDeletePackAsync(delAnalysis, modsDir, savesDir);

                bool deleteOk = restCount == 1 &&
                                !File.Exists(modJsonPath) &&
                                File.Exists(sharedPath) &&
                                File.Exists(saveOnlyPath) &&
                                File.Exists(delBackupZip) &&
                                delAnalysis.SharedFiles.Any(f => f.FullPath.Equals(sharedPath, StringComparison.OrdinalIgnoreCase)) &&
                                delAnalysis.ExclusiveFiles.Any(f => f.FullPath.Equals(expectedNew111, StringComparison.OrdinalIgnoreCase));

                Record("Sandbox_Archive_Orphan_SmartDelete", orphanOk && archiveProtectsAssets && deleteOk,
                    $"Orphans={orphans.Count}, ArchiveProtected={archiveProtectsAssets}, SharedPreserved={delAnalysis.SharedFiles.Count}, ExclusiveDeleted={delAnalysis.ExclusiveFiles.Count}");

                // Test D: MainViewModel headless smoke test
                var vm = new MainViewModel(autoInitialize: false);
                bool vmOk = vm.RefreshCommand != null && vm.BatchFixCdnCommand != null && vm.Concurrency >= 1;
                Record("MainViewModel_Smoke", vmOk, $"Concurrency={vm.Concurrency}, ProxyMode={vm.ProxyMode}");
            }
            catch (Exception ex)
            {
                Record("SelfTest_Exception", false, ex.ToString());
            }
            finally
            {
                try
                {
                    if (sandboxRoot != null && Directory.Exists(sandboxRoot)) Directory.Delete(sandboxRoot, recursive: true);
                }
                catch { }
            }

            File.WriteAllText(reportPath, sb.ToString(), new UTF8Encoding(false));
            return allPassed ? 0 : 1;
        }
    }
}
