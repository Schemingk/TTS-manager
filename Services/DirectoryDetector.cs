using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using TtsManager.Models;

namespace TtsManager.Services
{
    public static class DirectoryDetector
    {
        public static readonly string[] StandardCacheSubfolders =
        {
            "Images", "Images Raw", "Models", "Models Raw", "Assetbundles", "Audio", "PDF", "Text", "Video"
        };

        public static string GetSettingsDirectory()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "TTS图包管家");
        }

        public static string GetSettingsFilePath() => Path.Combine(GetSettingsDirectory(), "settings.json");
        public static string GetIndexFilePath() => Path.Combine(GetSettingsDirectory(), "pack-index-v1.json");
        public static string GetBackupRoot(string modsDir)
        {
            string parent = Directory.GetParent(modsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName ?? modsDir;
            return Path.Combine(parent, "TTS图包管家-备份");
        }

        public static AppSettings LoadOrInitializeSettings()
        {
            string path = GetSettingsFilePath();
            if (File.Exists(path))
            {
                try
                {
                    string json = File.ReadAllText(path);
                    var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                    if (loaded != null)
                    {
                        if (string.IsNullOrWhiteSpace(loaded.SavesDirectory) || !Directory.Exists(loaded.SavesDirectory))
                        {
                            loaded.SavesDirectory = DetectDefaultSavesDirectory() ?? string.Empty;
                        }
                        if (loaded.Concurrency < 1) loaded.Concurrency = 16;
                        if (loaded.ConnectTimeoutSeconds < 2) loaded.ConnectTimeoutSeconds = 8;
                        return loaded;
                    }
                }
                catch
                {
                    // Fall through to re-initialize
                }
            }

            var settings = new AppSettings();
            // Seed from legacy TTS小工具 settings if present
            string legacySettingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TTS小工具",
                "settings.json");

            if (File.Exists(legacySettingsPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(legacySettingsPath));
                    if (doc.RootElement.TryGetProperty("destination", out var destProp))
                    {
                        string? dest = destProp.GetString();
                        if (!string.IsNullOrWhiteSpace(dest) && IsValidModsDirectory(dest))
                        {
                            settings.ModsDirectory = dest;
                        }
                    }
                }
                catch
                {
                    // Ignore legacy settings errors
                }
            }

            if (string.IsNullOrWhiteSpace(settings.ModsDirectory))
            {
                var candidates = DetectCandidateModsDirectories();
                var rec = candidates.FirstOrDefault(c => c.IsRecommended) ?? candidates.FirstOrDefault();
                if (rec != null)
                {
                    settings.ModsDirectory = rec.Path;
                }
            }

            settings.SavesDirectory = DetectDefaultSavesDirectory() ?? string.Empty;
            SaveSettings(settings);
            return settings;
        }

        public static void SaveSettings(AppSettings settings)
        {
            string dir = GetSettingsDirectory();
            Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(GetSettingsFilePath(), json);
        }

        public static bool IsValidModsDirectory(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return false;
            return Directory.Exists(Path.Combine(path, "Workshop")) ||
                   Directory.Exists(Path.Combine(path, "Images")) ||
                   Directory.Exists(Path.Combine(path, "Models"));
        }

        public static string? DetectDefaultSavesDirectory()
        {
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string saves = Path.Combine(docs, "My Games", "Tabletop Simulator", "Saves");
            return Directory.Exists(saves) ? saves : null;
        }

        public static List<CandidateModsDir> DetectCandidateModsDirectories()
        {
            var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            void AddCandidate(string path, string source)
            {
                if (IsValidModsDirectory(path) && !found.ContainsKey(path))
                {
                    found[path] = source;
                }
            }

            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            AddCandidate(Path.Combine(docs, "My Games", "Tabletop Simulator", "Mods"), "我的文档默认目录");

            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                string? steamPath = key?.GetValue("SteamPath") as string;
                if (!string.IsNullOrWhiteSpace(steamPath))
                {
                    var libs = new List<string> { steamPath.Replace('/', Path.DirectorySeparatorChar) };
                    string vdfPath = Path.Combine(libs[0], "steamapps", "libraryfolders.vdf");
                    if (File.Exists(vdfPath))
                    {
                        string vdf = File.ReadAllText(vdfPath);
                        foreach (Match m in Regex.Matches(vdf, @"""path""\s+""([^""]+)"""))
                        {
                            libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
                        }
                    }

                    foreach (string lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        string ttsDataMods = Path.Combine(lib, "steamapps", "common", "Tabletop Simulator", "Tabletop Simulator_Data", "Mods");
                        AddCandidate(ttsDataMods, "Steam 游戏工作目录");
                    }
                }
            }
            catch
            {
                // Ignore registry issues
            }

            var results = new List<CandidateModsDir>();
            foreach (var kv in found)
            {
                string dir = kv.Key;
                int packCount = 0;
                DateTime? latest = null;
                string workshop = Path.Combine(dir, "Workshop");
                if (Directory.Exists(workshop))
                {
                    foreach (string jf in Directory.EnumerateFiles(workshop, "*.json"))
                    {
                        string name = Path.GetFileName(jf);
                        if (name.Equals("WorkshopFileInfos.json", StringComparison.OrdinalIgnoreCase)) continue;
                        packCount++;
                        DateTime wt = File.GetLastWriteTimeUtc(jf);
                        if (latest == null || wt > latest) latest = wt;
                    }
                }

                int cacheCount = 0;
                foreach (string sub in StandardCacheSubfolders)
                {
                    string subPath = Path.Combine(dir, sub);
                    if (Directory.Exists(subPath))
                    {
                        try
                        {
                            cacheCount += Directory.EnumerateFiles(subPath, "*", SearchOption.AllDirectories).Count();
                        }
                        catch { }
                    }
                }

                results.Add(new CandidateModsDir
                {
                    Path = dir,
                    Source = kv.Value,
                    PackCount = packCount,
                    CacheFileCount = cacheCount,
                    LastUsedUtc = latest
                });
            }

            var best = results
                .OrderByDescending(r => r.PackCount)
                .ThenByDescending(r => r.CacheFileCount)
                .ThenByDescending(r => r.LastUsedUtc ?? DateTime.MinValue)
                .FirstOrDefault();

            if (best != null) best.IsRecommended = true;
            return results;
        }
    }
}
