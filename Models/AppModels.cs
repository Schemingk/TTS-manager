using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace TtsManager.Models
{
    public enum PackCategory
    {
        Workshop,
        Saves,
        SavedObjects,
        Archived
    }

    public enum AssetKind
    {
        Image,
        Model,
        AssetBundle,
        Audio,
        Pdf,
        Other
    }

    public enum ProxyMode
    {
        Auto,
        Manual,
        Direct
    }

    public enum ShareTarget
    {
        QQ,
        WeChat,
        Kook,
        CopyOnly
    }

    public sealed class AssetRef
    {
        private static readonly Regex StripModPrefixRegex = new Regex(@"^\{[^}]+\}", RegexOptions.Compiled);
        private static readonly Regex NonAlphaNumRegex = new Regex(@"[^A-Za-z0-9]", RegexOptions.Compiled);
        private static readonly Regex OldCloudCdnRegex = new Regex(
            @"^https?://cloud-\d*\.steamusercontent\.com/(.*)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex HttpAkamaiRegex = new Regex(
            @"^http://steamusercontent-a\.akamaihd\.net/(.*)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex NewAkamaiUgcRegex = new Regex(
            @"^https?://steamusercontent-a\.akamaihd\.net/(ugc/.*)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public string RawUrl { get; set; } = string.Empty;
        public string CleanUrl { get; set; } = string.Empty;
        public string NormalizedStem { get; set; } = string.Empty;
        public string StemKey { get; set; } = string.Empty;
        public bool IsOldSteamCdn { get; set; }
        public string? RewrittenSteamCdnUrl { get; set; }
        public bool IsThirdPartyDomain { get; set; }
        public bool IsLocalFile { get; set; }
        public bool IsCached { get; set; }
        public bool HasLegacyCacheMatch { get; set; }
        public List<CachedFileEntry> MatchedFiles { get; set; } = new List<CachedFileEntry>();

        public static string NormalizeCleanUrl(string raw)
        {
            string trimmed = raw.Trim();
            if (trimmed.Length > 0 && trimmed[0] == '{')
            {
                return StripModPrefixRegex.Replace(trimmed, string.Empty).Trim();
            }
            return trimmed;
        }

        public static string ComputeStem(string cleanUrl)
        {
            if (string.IsNullOrEmpty(cleanUrl)) return string.Empty;
            char[] buf = new char[cleanUrl.Length];
            int idx = 0;
            for (int i = 0; i < cleanUrl.Length; i++)
            {
                char c = cleanUrl[i];
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                {
                    buf[idx++] = c;
                }
            }
            return new string(buf, 0, idx);
        }

        public static AssetRef FromRawUrl(string rawUrl)
        {
            string clean = NormalizeCleanUrl(rawUrl);
            string stem = ComputeStem(clean);
            bool isLocal = clean.StartsWith("file://", StringComparison.OrdinalIgnoreCase);

            string? rewritten = TryRewriteOldSteamCdn(clean);
            bool isOld = rewritten != null;

            bool isThirdParty = false;
            if (!isLocal && Uri.TryCreate(clean, UriKind.Absolute, out Uri? uri))
            {
                string host = uri.Host;
                bool isSteam = host.Contains("steamusercontent", StringComparison.OrdinalIgnoreCase) ||
                               host.Contains("steamuserimages", StringComparison.OrdinalIgnoreCase) ||
                               host.Contains("steamstatic", StringComparison.OrdinalIgnoreCase) ||
                               host.Contains("akamaihd.net", StringComparison.OrdinalIgnoreCase) ||
                               host.Contains("steampowered.com", StringComparison.OrdinalIgnoreCase);
                isThirdParty = !isSteam;
            }

            return new AssetRef
            {
                RawUrl = rawUrl,
                CleanUrl = clean,
                NormalizedStem = stem,
                StemKey = stem.ToLowerInvariant(),
                IsOldSteamCdn = isOld,
                RewrittenSteamCdnUrl = rewritten,
                IsThirdPartyDomain = isThirdParty,
                IsLocalFile = isLocal
            };
        }

        public static string? TryRewriteOldSteamCdn(string cleanUrl)
        {
            if (cleanUrl.Contains("cloud-", StringComparison.OrdinalIgnoreCase))
            {
                Match m1 = OldCloudCdnRegex.Match(cleanUrl);
                if (m1.Success)
                {
                    return "https://steamusercontent-a.akamaihd.net/" + m1.Groups[1].Value;
                }
            }
            if (cleanUrl.StartsWith("http://steamusercontent-a.akamaihd.net/", StringComparison.OrdinalIgnoreCase))
            {
                Match m2 = HttpAkamaiRegex.Match(cleanUrl);
                if (m2.Success)
                {
                    return "https://steamusercontent-a.akamaihd.net/" + m2.Groups[1].Value;
                }
            }
            return null;
        }

        public static IEnumerable<string> GetLegacyCandidateStemKeys(string cleanUrl)
        {
            if (!cleanUrl.Contains("steamusercontent-a.akamaihd.net/ugc/", StringComparison.OrdinalIgnoreCase))
            {
                yield break;
            }
            Match m = NewAkamaiUgcRegex.Match(cleanUrl);
            if (!m.Success)
            {
                yield break;
            }
            string tail = m.Groups[1].Value;
            for (int n = 1; n <= 9; n++)
            {
                yield return ComputeStem($"http://cloud-{n}.steamusercontent.com/{tail}").ToLowerInvariant();
                yield return ComputeStem($"https://cloud-{n}.steamusercontent.com/{tail}").ToLowerInvariant();
            }
            yield return ComputeStem($"http://cloud-.steamusercontent.com/{tail}").ToLowerInvariant();
            yield return ComputeStem($"http://steamusercontent-a.akamaihd.net/{tail}").ToLowerInvariant();
        }
    }

    public sealed class CachedFileEntry
    {
        public string FullPath { get; set; } = string.Empty;
        public string RelativeModsPath { get; set; } = string.Empty;
        public string Subfolder { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string StemKey { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
    }

    public sealed class PackItem : INotifyPropertyChanged
    {
        private bool _isSelected;

        public string JsonPath { get; set; } = string.Empty;
        public string? CoverPath { get; set; }
        public PackCategory Category { get; set; }
        public PackCategory OriginCategory { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public string GameMode { get; set; } = string.Empty;
        public long JsonSizeBytes { get; set; }
        public DateTime LastWriteUtc { get; set; }
        public List<AssetRef> Assets { get; set; } = new List<AssetRef>();
        public int CachedCount { get; set; }
        public int MissingCount { get; set; }
        public int OldCdnCount { get; set; }
        public int RescuableLegacyCacheCount { get; set; }
        public int ThirdPartyCount { get; set; }
        public long TotalCachedBytes { get; set; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    OnPropertyChanged();
                }
            }
        }

        public int TotalAssetCount => Assets.Count;
        public bool IsComplete => MissingCount == 0 && OldCdnCount == 0 && RescuableLegacyCacheCount == 0;
        public bool HasMissing => MissingCount > 0;
        public bool NeedsLinkOrRescue => OldCdnCount > 0 || RescuableLegacyCacheCount > 0;

        public string FileName => System.IO.Path.GetFileName(JsonPath);
        public string JsonSizeLabel => FormatBytes(JsonSizeBytes);
        public string CategoryLabel => Category switch
        {
            PackCategory.Workshop => "工坊图包",
            PackCategory.Saves => "本地存档",
            PackCategory.SavedObjects => "保存物品",
            PackCategory.Archived => $"暂存({OriginCategory switch { PackCategory.Saves => "存档", PackCategory.SavedObjects => "物品", _ => "工坊" }})",
            _ => "未知"
        };

        public string StatusBadgeText
        {
            get
            {
                var parts = new List<string>();
                if (MissingCount == 0)
                    parts.Add($"完整({CachedCount})");
                else
                    parts.Add($"缺{MissingCount}");

                if (OldCdnCount > 0)
                    parts.Add($"旧链接{OldCdnCount}");
                if (RescuableLegacyCacheCount > 0)
                    parts.Add($"可复用缓存{RescuableLegacyCacheCount}");
                return string.Join(" · ", parts);
            }
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return $"{kb:F1} KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return $"{mb:F1} MB";
            return $"{mb / 1024.0:F2} GB";
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class AppSettings
    {
        public string ModsDirectory { get; set; } = string.Empty;
        public string SavesDirectory { get; set; } = string.Empty;
        public ProxyMode ProxyMode { get; set; } = ProxyMode.Auto;
        public string ManualProxy { get; set; } = "127.0.0.1:7890";
        public int Concurrency { get; set; } = 16;
        public int ConnectTimeoutSeconds { get; set; } = 8;
    }

    public sealed class CandidateModsDir
    {
        public string Path { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public int PackCount { get; set; }
        public int CacheFileCount { get; set; }
        public DateTime? LastUsedUtc { get; set; }
        public bool IsRecommended { get; set; }
    }

    public sealed class ScanResult
    {
        public List<PackItem> Packs { get; set; } = new List<PackItem>();
        public Dictionary<string, List<CachedFileEntry>> CacheIndex { get; set; } = new Dictionary<string, List<CachedFileEntry>>(StringComparer.OrdinalIgnoreCase);
        public List<CachedFileEntry> AllCacheFiles { get; set; } = new List<CachedFileEntry>();
        public int ParseErrors { get; set; }
        public int CacheHits { get; set; }
        public int CacheMisses { get; set; }
        public long ElapsedMs { get; set; }
    }

    public sealed class TaskProgressInfo
    {
        public string Title { get; set; } = string.Empty;
        public int Current { get; set; }
        public int Total { get; set; }
        public string Detail { get; set; } = string.Empty;
    }

    public sealed class OrphanEntry
    {
        public CachedFileEntry File { get; set; } = new CachedFileEntry();
        public bool IsSelected { get; set; } = true;
    }

    public sealed class DeleteAnalysis
    {
        public PackItem Pack { get; set; } = new PackItem();
        public List<CachedFileEntry> ExclusiveFiles { get; set; } = new List<CachedFileEntry>();
        public List<CachedFileEntry> SharedFiles { get; set; } = new List<CachedFileEntry>();
        public long ExclusiveBytes { get; set; }
    }
}
