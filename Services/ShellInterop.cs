using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace TtsManager.Services
{
    public static class ShellInterop
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEOPSTRUCTW
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string? pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)]
            public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string? lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

        private const uint FO_DELETE = 0x0003;
        private const ushort FOF_SILENT = 0x0004;
        private const ushort FOF_NOCONFIRMATION = 0x0010;
        private const ushort FOF_ALLOWUNDO = 0x0040;
        private const ushort FOF_NOERRORUI = 0x0400;

        public static bool TryHardLinkOrCopy(string sourceFile, string destFile, out bool usedHardLink)
        {
            usedHardLink = false;
            string? parent = Path.GetDirectoryName(destFile);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            if (File.Exists(destFile))
            {
                return true;
            }

            if (CreateHardLinkW(destFile, sourceFile, IntPtr.Zero))
            {
                usedHardLink = true;
                return true;
            }

            File.Copy(sourceFile, destFile, overwrite: false);
            return true;
        }

        public static (int succeeded, int failed) SendToRecycleBinBatched(IReadOnlyList<string> paths, int batchSize = 200)
        {
            if (paths.Count == 0) return (0, 0);

            int succeeded = 0;
            int failed = 0;
            Exception? staError = null;

            RunOnStaThread(() =>
            {
                try
                {
                    for (int i = 0; i < paths.Count; i += batchSize)
                    {
                        var batch = new List<string>(Math.Min(batchSize, paths.Count - i));
                        for (int j = i; j < paths.Count && j < i + batchSize; j++)
                        {
                            if (File.Exists(paths[j]) || Directory.Exists(paths[j]))
                            {
                                batch.Add(paths[j]);
                            }
                        }
                        if (batch.Count == 0) continue;

                        var sb = new StringBuilder();
                        foreach (string p in batch)
                        {
                            sb.Append(p).Append('\0');
                        }
                        sb.Append('\0');

                        var op = new SHFILEOPSTRUCTW
                        {
                            hwnd = IntPtr.Zero,
                            wFunc = FO_DELETE,
                            pFrom = sb.ToString(),
                            pTo = null,
                            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
                        };

                        int res = SHFileOperationW(ref op);
                        if (res == 0 && !op.fAnyOperationsAborted)
                        {
                            succeeded += batch.Count;
                        }
                        else
                        {
                            // Fallback per-file if one item in batch failed
                            foreach (string single in batch)
                            {
                                var singleOp = new SHFILEOPSTRUCTW
                                {
                                    hwnd = IntPtr.Zero,
                                    wFunc = FO_DELETE,
                                    pFrom = single + "\0\0",
                                    pTo = null,
                                    fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
                                };
                                if (SHFileOperationW(ref singleOp) == 0 && !singleOp.fAnyOperationsAborted)
                                    succeeded++;
                                else
                                    failed++;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
            });

            if (staError != null)
            {
                throw staError;
            }
            return (succeeded, failed);
        }

        public static void OpenInExplorerSelect(string path)
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
        }

        public static void OpenFolder(string folder)
        {
            if (Directory.Exists(folder))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
            }
        }

        public static bool TrySetClipboardFileDrop(string filePath, out string? error)
        {
            error = null;
            if (!File.Exists(filePath))
            {
                error = "导出文件不存在";
                return false;
            }

            string? err = null;
            bool ok = false;
            RunOnStaThread(() =>
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        var col = new StringCollection { filePath };
                        System.Windows.Forms.Clipboard.SetFileDropList(col);
                        ok = true;
                        err = null;
                        return;
                    }
                    catch (Exception ex)
                    {
                        err = ex.Message;
                        Thread.Sleep(60);
                    }
                }
            });
            error = err;
            return ok;
        }

        public static bool TrySetClipboardText(string text, out string? error)
        {
            error = null;
            string? err = null;
            bool ok = false;
            RunOnStaThread(() =>
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        System.Windows.Forms.Clipboard.SetText(text);
                        ok = true;
                        err = null;
                        return;
                    }
                    catch (Exception ex)
                    {
                        err = ex.Message;
                        Thread.Sleep(60);
                    }
                }
            });
            error = err;
            return ok;
        }

        public static string? PickFolderDialog(string description, string? initialDir = null)
        {
            string? selected = null;
            RunOnStaThread(() =>
            {
                using var dlg = new System.Windows.Forms.FolderBrowserDialog
                {
                    Description = description,
                    UseDescriptionForTitle = true,
                    ShowNewFolderButton = true
                };
                if (!string.IsNullOrEmpty(initialDir) && Directory.Exists(initialDir))
                {
                    dlg.SelectedPath = initialDir;
                }
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    selected = dlg.SelectedPath;
                }
            });
            return selected;
        }

        public static string? PickOpenArchiveDialog()
        {
            string? selected = null;
            RunOnStaThread(() =>
            {
                using var dlg = new System.Windows.Forms.OpenFileDialog
                {
                    Title = "选择要导入的 TTS 图包压缩包",
                    Filter = "TTS 图包 (*.zip;*.rar;*.ttsmod)|*.zip;*.rar;*.ttsmod|所有文件 (*.*)|*.*",
                    Multiselect = false
                };
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    selected = dlg.FileName;
                }
            });
            return selected;
        }

        public static void OpenUri(string uri)
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }

        private static void RunOnStaThread(Action action)
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            {
                action();
                return;
            }
            var t = new Thread(() => action())
            {
                IsBackground = true
            };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();
        }
    }
}
