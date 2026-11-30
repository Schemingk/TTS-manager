using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using TtsManager.Models;

namespace TtsManager.Services
{
    public sealed class JsonStringSpan
    {
        public int ContentStart { get; init; }
        public int ContentEnd { get; init; }
        public string RawEscapedContent { get; init; } = string.Empty;
        public string UnescapedValue { get; init; } = string.Empty;
    }

    public sealed class ParsedPackInfo
    {
        public string DisplayName { get; set; } = string.Empty;
        public string GameMode { get; set; } = string.Empty;
        public List<string> RawUrls { get; set; } = new List<string>();
        public List<JsonStringSpan>? UrlSpans { get; set; }
    }

    public static class LenientJsonScanner
    {
        private static readonly HashSet<string> SkippedKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "LuaScript",
            "LuaScriptState",
            "XmlUI",
            "Description",
            "GMNotes",
            "Rules",
            "Note"
        };

        private static readonly byte[] ProtocolNeedle = Encoding.ASCII.GetBytes("://");

        private struct StackFrame
        {
            public bool IsObject;
            public bool ExpectingKey;
            public string? CurrentKey;
        }

        public static ParsedPackInfo ScanFile(string filePath, bool collectUrlSpans = false)
        {
            byte[] data = File.ReadAllBytes(filePath);
            string fallbackName = Path.GetFileNameWithoutExtension(filePath);
            return ScanBytes(data, fallbackName, collectUrlSpans);
        }

        public static ParsedPackInfo ScanBytes(byte[] data, string fallbackName, bool collectUrlSpans = false)
        {
            var result = new ParsedPackInfo();
            if (collectUrlSpans)
            {
                result.UrlSpans = new List<JsonStringSpan>();
            }

            int len = data.Length;
            int i = 0;
            if (len >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            {
                i = 3;
            }

            var stack = new Stack<StackFrame>(16);
            string? saveName = null;
            string? gameMode = null;
            string? firstNickname = null;
            var urlSet = new HashSet<string>(StringComparer.Ordinal);
            var rawUrls = new List<string>();

            while (i < len)
            {
                byte b = data[i];
                if (b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r' || b == (byte)'\n')
                {
                    i++;
                    continue;
                }

                if (b == (byte)'{')
                {
                    stack.Push(new StackFrame { IsObject = true, ExpectingKey = true, CurrentKey = null });
                    i++;
                    continue;
                }

                if (b == (byte)'}')
                {
                    if (stack.Count > 0) stack.Pop();
                    i++;
                    continue;
                }

                if (b == (byte)'[')
                {
                    stack.Push(new StackFrame { IsObject = false, ExpectingKey = false, CurrentKey = null });
                    i++;
                    continue;
                }

                if (b == (byte)']')
                {
                    if (stack.Count > 0) stack.Pop();
                    i++;
                    continue;
                }

                if (b == (byte)',')
                {
                    if (stack.Count > 0)
                    {
                        var top = stack.Pop();
                        if (top.IsObject)
                        {
                            top.ExpectingKey = true;
                            top.CurrentKey = null;
                        }
                        stack.Push(top);
                    }
                    i++;
                    continue;
                }

                if (b == (byte)':')
                {
                    if (stack.Count > 0)
                    {
                        var top = stack.Pop();
                        top.ExpectingKey = false;
                        stack.Push(top);
                    }
                    i++;
                    continue;
                }

                if (b == (byte)'"')
                {
                    int contentStart = i + 1;
                    int p = contentStart;
                    bool hasEscape = false;

                    while (p < len)
                    {
                        byte c = data[p];
                        if (c == (byte)'\\')
                        {
                            hasEscape = true;
                            p += 2;
                            continue;
                        }
                        if (c == (byte)'"')
                        {
                            break;
                        }
                        p++;
                    }

                    int contentEnd = p < len ? p : len;
                    i = p < len ? p + 1 : len;

                    if (stack.Count > 0)
                    {
                        var top = stack.Peek();
                        if (top.IsObject && top.ExpectingKey)
                        {
                            string key = DecodeJsonString(data, contentStart, contentEnd, hasEscape);
                            top = stack.Pop();
                            top.CurrentKey = key;
                            top.ExpectingKey = false;
                            stack.Push(top);
                        }
                        else
                        {
                            string? key = top.IsObject ? top.CurrentKey : null;
                            int spanLen = contentEnd - contentStart;

                            if (key != null && stack.Count == 1 && key == "SaveName")
                            {
                                string v = DecodeJsonString(data, contentStart, contentEnd, hasEscape).Trim();
                                if (!string.IsNullOrEmpty(v)) saveName = v;
                            }
                            else if (key != null && stack.Count == 1 && key == "GameMode")
                            {
                                string v = DecodeJsonString(data, contentStart, contentEnd, hasEscape).Trim();
                                if (!string.IsNullOrEmpty(v)) gameMode = v;
                            }
                            else if (key != null && stack.Count >= 2 && key == "Nickname" && string.IsNullOrEmpty(firstNickname))
                            {
                                string v = DecodeJsonString(data, contentStart, contentEnd, hasEscape).Trim();
                                if (!string.IsNullOrEmpty(v)) firstNickname = v;
                            }

                            if ((key == null || !SkippedKeys.Contains(key)) && spanLen >= 7 && spanLen <= 4096)
                            {
                                ReadOnlySpan<byte> slice = data.AsSpan(contentStart, spanLen);
                                if (slice.IndexOf(ProtocolNeedle) >= 0)
                                {
                                    string decoded = DecodeJsonString(data, contentStart, contentEnd, hasEscape);
                                    string clean = AssetRef.NormalizeCleanUrl(decoded);
                                    if (clean.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                        clean.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                                        clean.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (urlSet.Add(decoded.Trim()))
                                        {
                                            rawUrls.Add(decoded.Trim());
                                        }
                                        if (collectUrlSpans && result.UrlSpans != null)
                                        {
                                            result.UrlSpans.Add(new JsonStringSpan
                                            {
                                                ContentStart = contentStart,
                                                ContentEnd = contentEnd,
                                                RawEscapedContent = Encoding.UTF8.GetString(data, contentStart, spanLen),
                                                UnescapedValue = decoded
                                            });
                                        }
                                    }
                                }
                            }
                        }
                    }
                    continue;
                }

                i++;
            }

            result.DisplayName = !string.IsNullOrWhiteSpace(saveName)
                ? saveName!
                : (!string.IsNullOrWhiteSpace(firstNickname) ? firstNickname! : fallbackName);
            result.GameMode = gameMode ?? string.Empty;
            result.RawUrls = rawUrls;
            return result;
        }

        private static string DecodeJsonString(byte[] data, int start, int end, bool hasEscape)
        {
            if (end <= start) return string.Empty;
            if (!hasEscape)
            {
                return Encoding.UTF8.GetString(data, start, end - start);
            }

            string raw = Encoding.UTF8.GetString(data, start, end - start);
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (ch != '\\' || i + 1 >= raw.Length)
                {
                    sb.Append(ch);
                    continue;
                }

                char next = raw[++i];
                switch (next)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 < raw.Length && TryParseHex4(raw, i + 1, out int codeUnit))
                        {
                            sb.Append((char)codeUnit);
                            i += 4;
                        }
                        else
                        {
                            sb.Append("\\u");
                        }
                        break;
                    default:
                        sb.Append(next);
                        break;
                }
            }
            return sb.ToString();
        }

        private static bool TryParseHex4(string s, int offset, out int value)
        {
            value = 0;
            for (int k = 0; k < 4; k++)
            {
                char c = s[offset + k];
                int d;
                if (c >= '0' && c <= '9') d = c - '0';
                else if (c >= 'a' && c <= 'f') d = 10 + (c - 'a');
                else if (c >= 'A' && c <= 'F') d = 10 + (c - 'A');
                else return false;
                value = (value << 4) | d;
            }
            return true;
        }
    }
}
