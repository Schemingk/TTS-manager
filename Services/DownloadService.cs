using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TtsManager.Models;

namespace TtsManager.Services
{
    public enum ProbeStatus
    {
        Alive,
        NotFound,
        Forbidden,
        RateLimited,
        ServerError,
        Unreachable
    }

    public sealed class ConnectivityCheckItem
    {
        public string Name { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public bool Reachable { get; set; }
        public int StatusCode { get; set; }
        public long LatencyMs { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class DownloadSummary
    {
        public int Total { get; set; }
        public int Succeeded { get; set; }
        public int RescuedFromLegacyCache { get; set; }
        public int Failed { get; set; }
        public int SkippedInvalid { get; set; }
        public List<string> FailureMessages { get; set; } = new List<string>();
    }

    public static class DownloadService
    {
        private const string BrowserUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

        public static HttpClient CreateHttpClient(AppSettings settings)
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                ConnectTimeout = TimeSpan.FromSeconds(Math.Clamp(settings.ConnectTimeoutSeconds, 2, 60)),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                MaxConnectionsPerServer = Math.Max(8, settings.Concurrency),
                AllowAutoRedirect = true
            };

            switch (settings.ProxyMode)
            {
                case ProxyMode.Direct:
                    handler.UseProxy = false;
                    break;
                case ProxyMode.Manual:
                    string raw = settings.ManualProxy.Trim();
                    if (!string.IsNullOrEmpty(raw))
                    {
                        if (!raw.Contains("://", StringComparison.Ordinal))
                        {
                            raw = "http://" + raw;
                        }
                        handler.UseProxy = true;
                        handler.Proxy = new WebProxy(raw);
                    }
                    else
                    {
                        handler.UseProxy = true;
                    }
                    break;
                case ProxyMode.Auto:
                default:
                    handler.UseProxy = true;
                    break;
            }

            var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(45)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
            return client;
        }

        public static async Task<List<ConnectivityCheckItem>> TestConnectivityAsync(
            AppSettings settings,
            CancellationToken ct = default)
        {
            var targets = new (string Name, string Url)[]
            {
                ("百度（基准）", "https://www.baidu.com/"),
                ("Steam CDN", "https://steamusercontent-a.akamaihd.net/"),
                ("Imgur", "https://i.imgur.com/")
            };

            using HttpClient client = CreateHttpClient(settings);
            var tasks = targets.Select(async t =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(6));
                    using var req = new HttpRequestMessage(HttpMethod.Head, t.Url);
                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    sw.Stop();
                    int code = (int)resp.StatusCode;
                    bool ok = code < 500;
                    return new ConnectivityCheckItem
                    {
                        Name = t.Name,
                        Url = t.Url,
                        Reachable = ok,
                        StatusCode = code,
                        LatencyMs = sw.ElapsedMilliseconds,
                        Message = code is >= 200 and < 400
                            ? $"正常 HTTP {code} ({sw.ElapsedMilliseconds}ms)"
                            : $"可达 HTTP {code} ({sw.ElapsedMilliseconds}ms)"
                    };
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    return new ConnectivityCheckItem
                    {
                        Name = t.Name,
                        Url = t.Url,
                        Reachable = false,
                        LatencyMs = sw.ElapsedMilliseconds,
                        Message = $"不可达: {ShortenError(ex)}"
                    };
                }
            });

            return (await Task.WhenAll(tasks)).ToList();
        }

        public static async Task<ProbeStatus> ProbeUrlStatusAsync(
            HttpClient client,
            string url,
            CancellationToken ct)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));

                using var headReq = new HttpRequestMessage(HttpMethod.Head, url);
                using var headResp = await client.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                int code = (int)headResp.StatusCode;

                if (code == 405 || code == 501 || code == 403)
                {
                    using var getReq = new HttpRequestMessage(HttpMethod.Get, url);
                    getReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                    using var getResp = await client.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    code = (int)getResp.StatusCode;
                }

                return code switch
                {
                    >= 200 and < 300 => ProbeStatus.Alive,
                    404 or 410 => ProbeStatus.NotFound,
                    401 or 403 => ProbeStatus.Forbidden,
                    429 => ProbeStatus.RateLimited,
                    >= 500 => ProbeStatus.ServerError,
                    _ => ProbeStatus.Unreachable
                };
            }
            catch
            {
                return ProbeStatus.Unreachable;
            }
        }

        public static async Task<DownloadSummary> DownloadMissingAsync(
            IReadOnlyList<PackItem> packs,
            string modsDirectory,
            Dictionary<string, List<CachedFileEntry>> cacheIndex,
            AppSettings settings,
            IProgress<TaskProgressInfo>? progress = null,
            CancellationToken ct = default)
        {
            var summary = new DownloadSummary();
            var urlQueue = new Dictionary<string, AssetRef>(StringComparer.OrdinalIgnoreCase);

            foreach (var pack in packs)
            {
                foreach (var asset in pack.Assets)
                {
                    if (asset.IsCached || asset.IsLocalFile) continue;
                    if (!asset.CleanUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                        !asset.CleanUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    urlQueue.TryAdd(asset.StemKey, asset);
                }
            }

            summary.Total = urlQueue.Count;
            if (urlQueue.Count == 0)
            {
                return summary;
            }

            // Step 1: Rescue any locally cached legacy cloud-N files before hitting network
            var networkItems = new List<AssetRef>();
            foreach (var asset in urlQueue.Values)
            {
                ct.ThrowIfCancellationRequested();
                bool rescued = false;
                foreach (string legacyKey in AssetRef.GetLegacyCandidateStemKeys(asset.CleanUrl))
                {
                    if (cacheIndex.TryGetValue(legacyKey, out var entries))
                    {
                        foreach (var e in entries)
                        {
                            if (!File.Exists(e.FullPath)) continue;
                            string target = Path.Combine(modsDirectory, e.Subfolder, asset.NormalizedStem + Path.GetExtension(e.FileName));
                            ShellInterop.TryHardLinkOrCopy(e.FullPath, target, out _);
                            rescued = true;
                        }
                    }
                }
                if (rescued)
                {
                    summary.RescuedFromLegacyCache++;
                    summary.Succeeded++;
                }
                else
                {
                    networkItems.Add(asset);
                }
            }

            if (networkItems.Count == 0)
            {
                return summary;
            }

            using HttpClient client = CreateHttpClient(settings);
            int concurrency = Math.Clamp(settings.Concurrency, 1, 32);
            using var sem = new SemaphoreSlim(concurrency, concurrency);

            int completed = summary.RescuedFromLegacyCache;
            long lastReportMs = 0;
            var sw = Stopwatch.StartNew();
            object lockObj = new object();

            var tasks = networkItems.Select(async asset =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    string? err = await DownloadSingleAsync(client, asset, modsDirectory, ct);
                    lock (lockObj)
                    {
                        completed++;
                        if (err == null)
                        {
                            summary.Succeeded++;
                        }
                        else if (err.StartsWith("INVALID:", StringComparison.Ordinal))
                        {
                            summary.SkippedInvalid++;
                            if (summary.FailureMessages.Count < 40)
                                summary.FailureMessages.Add($"{asset.CleanUrl} -> {err.Substring(8)}");
                        }
                        else
                        {
                            summary.Failed++;
                            if (summary.FailureMessages.Count < 40)
                                summary.FailureMessages.Add($"{asset.CleanUrl} -> {err}");
                        }

                        long nowMs = sw.ElapsedMilliseconds;
                        if (nowMs - lastReportMs >= 100 || completed == summary.Total)
                        {
                            lastReportMs = nowMs;
                            progress?.Report(new TaskProgressInfo
                            {
                                Title = "正在并发下载缺失资源",
                                Current = completed,
                                Total = summary.Total,
                                Detail = $"成功 {summary.Succeeded} · 失败 {summary.Failed + summary.SkippedInvalid} / {summary.Total}"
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
            return summary;
        }

        private static async Task<string?> DownloadSingleAsync(
            HttpClient client,
            AssetRef asset,
            string modsDirectory,
            CancellationToken ct)
        {
            try
            {
                using var resp = await client.GetAsync(asset.CleanUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    int code = (int)resp.StatusCode;
                    return code switch
                    {
                        404 or 410 => $"HTTP {code} 网上已找不到",
                        401 or 403 => $"HTTP {code} 被网站拒绝",
                        429 => "HTTP 429 请求太快",
                        >= 500 => $"HTTP {code} 网站出错",
                        _ => $"HTTP {code}"
                    };
                }

                string? contentType = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                if (bytes.Length == 0)
                {
                    return "INVALID:服务器返回空内容";
                }

                (string subfolder, string ext) = InferSubfolderAndExtension(asset.CleanUrl, contentType, bytes);

                if (ext != ".txt" && LooksLikeHtmlOrErrorPage(contentType, bytes))
                {
                    return "INVALID:响应内容疑似错误页面，已拒绝写入";
                }

                string destDir = Path.Combine(modsDirectory, subfolder);
                Directory.CreateDirectory(destDir);
                string destPath = Path.Combine(destDir, asset.NormalizedStem + ext);
                string tmpPath = destPath + ".part";

                await File.WriteAllBytesAsync(tmpPath, bytes, ct);
                File.Move(tmpPath, destPath, overwrite: true);
                return null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ShortenError(ex);
            }
        }

        private static bool LooksLikeHtmlOrErrorPage(string? contentType, byte[] data)
        {
            if (contentType != null && contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            int sampleLen = Math.Min(256, data.Length);
            string head = Encoding.UTF8.GetString(data, 0, sampleLen).TrimStart().ToLowerInvariant();
            return head.StartsWith("<!doctype") ||
                   head.StartsWith("<html") ||
                   head.StartsWith("access denied");
        }

        private static (string subfolder, string ext) InferSubfolderAndExtension(
            string url,
            string? contentType,
            byte[] data)
        {
            // 1. Inspect magic bytes first
            if (data.Length >= 8 &&
                data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
                return ("Images", ".png");
            if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
                return ("Images", ".jpg");
            if (data.Length >= 6 && Encoding.ASCII.GetString(data, 0, 6).StartsWith("GIF8"))
                return ("Images", ".gif");
            if (data.Length >= 12 &&
                Encoding.ASCII.GetString(data, 0, 4) == "RIFF" &&
                Encoding.ASCII.GetString(data, 8, 4) == "WEBP")
                return ("Images", ".webp");
            if (data.Length >= 4 && Encoding.ASCII.GetString(data, 0, 4) == "%PDF")
                return ("PDF", ".PDF");
            if (data.Length >= 7 && Encoding.ASCII.GetString(data, 0, 7) is "UnityFS" or "UnityWe")
                return ("Assetbundles", ".unity3d");
            if (data.Length >= 4 && Encoding.ASCII.GetString(data, 0, 4) == "OggS")
                return ("Audio", ".ogg");
            if (data.Length >= 12 &&
                Encoding.ASCII.GetString(data, 0, 4) == "RIFF" &&
                Encoding.ASCII.GetString(data, 8, 4) == "WAVE")
                return ("Audio", ".wav");
            if (data.Length >= 3 && (Encoding.ASCII.GetString(data, 0, 3) == "ID3" || (data[0] == 0xFF && (data[1] & 0xE0) == 0xE0)))
                return ("Audio", ".mp3");

            // 2. Content-Type mapping
            if (!string.IsNullOrEmpty(contentType))
            {
                if (contentType is "image/png") return ("Images", ".png");
                if (contentType is "image/jpeg" or "image/jpg" or "image/pjpeg") return ("Images", ".jpg");
                if (contentType is "image/webp") return ("Images", ".webp");
                if (contentType is "image/gif") return ("Images", ".gif");
                if (contentType is "image/bmp") return ("Images", ".bmp");
                if (contentType is "application/pdf") return ("PDF", ".PDF");
                if (contentType is "audio/ogg") return ("Audio", ".ogg");
                if (contentType is "audio/mpeg") return ("Audio", ".mp3");
                if (contentType is "audio/wav" or "audio/x-wav" or "audio/vnd.wave") return ("Audio", ".wav");
                if (contentType is "video/mp4") return ("Video", ".mp4");
                if (contentType is "video/webm") return ("Video", ".webm");
            }

            // 3. URL path extension fallback
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                string ext = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
                if (ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp")
                    return ("Images", ext == ".jpeg" ? ".jpg" : ext);
                if (ext is ".obj" or ".fbx" or ".dae" or ".glb" or ".gltf")
                    return ("Models", ext);
                if (ext is ".unity3d" or ".bundle" or ".assetbundle")
                    return ("Assetbundles", ext);
                if (ext is ".mp3" or ".ogg" or ".wav")
                    return ("Audio", ext);
                if (ext == ".pdf")
                    return ("PDF", ".PDF");
                if (ext is ".txt" or ".lua" or ".xml" or ".md")
                    return ("Text", ext);
                if (ext is ".mp4" or ".webm")
                    return ("Video", ext);
            }

            // 4. Heuristic for plain text Wavefront .obj models
            string textHead = Encoding.UTF8.GetString(data, 0, Math.Min(512, data.Length));
            if (textHead.Contains("\nv ", StringComparison.Ordinal) ||
                textHead.StartsWith("v ", StringComparison.Ordinal) ||
                textHead.Contains("\nvt ", StringComparison.Ordinal) ||
                textHead.Contains("\nf ", StringComparison.Ordinal))
            {
                return ("Models", ".obj");
            }

            return ("Images", ".bin");
        }

        private static string ShortenError(Exception ex)
        {
            string msg = ex.InnerException?.Message ?? ex.Message;
            if (msg.Contains("timed out", StringComparison.OrdinalIgnoreCase)) return "连接超时";
            if (msg.Contains("SSL", StringComparison.OrdinalIgnoreCase) || msg.Contains("TLS", StringComparison.OrdinalIgnoreCase))
                return "安全连接被拦截(可能需要代理)";
            if (msg.Contains("No such host", StringComparison.OrdinalIgnoreCase) || msg.Contains("NameResolution", StringComparison.OrdinalIgnoreCase))
                return "网址解析失败";
            return msg.Length > 80 ? msg.Substring(0, 80) + "…" : msg;
        }
    }
}
