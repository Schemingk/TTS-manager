# TTS 图包管家 (`TTS-manager`)

[中文](#中文文档) | [English](#english-documentation)

---

## 中文文档

### 项目简介

**TTS 图包管家** 是一款专为 **Tabletop Simulator（桌游模拟器，简称 TTS）** 打造的原生 Windows 高性能图包与缓存管理工具（基于 `.NET 6` + `WPF` 开发）。

针对传统单线程工具在管理数万个本地缓存文件、几十 MB 超大图包 JSON 时频繁卡顿甚至「未响应」的痛点，本项目采用**全异步后台管线 + 零 DOM 容错扫描器 + 增量持久化索引 + 虚拟化列表**架构：即使面对 40 GB+ 缓存与 50 MB+ 单体存档/工坊文件，依然保持界面丝滑响应。

---

### 核心功能特点

- **全异步零卡顿架构 & 增量索引**
  - 自研 `LenientJsonScanner` 单遍 UTF-8 字节扫描器，容错解析包含未转义控制字符的 TTS JSON，同时跳过 `LuaScript` / `XmlUI` 等脚本字段以保证毫秒级解析与绝对安全。
  - 本地持久化增量索引（`pack-index-v1.json`）结合虚拟化列表与后台缩略图解码，二次扫描秒级完成。
- **四类目录统一管理 & 跨目录引用保护**
  - 顶部一键切换 **工坊图包（Workshop）/ 本地存档（Saves）/ 保存物品（Saved Objects）/ 暂存归档**。
  - 删除图包或清理孤儿缓存前，自动对全部 4 类目录建立交叉引用保护，防止误删本地存档或暂存图包仍在使用的独占素材。
- **16 并发缺失资源补全 & 网络代理支持**
  - 支持多任务并发下载缺失贴图、3D 模型、AssetBundle、音频与 PDF，自动拦截 HTML 错误页并原子写入缓存目录。
  - 支持 **自动（系统/TUN 代理）/ 手动代理 / 直连** 三种模式，内置 **百度 / Steam CDN / Imgur** 一键连通性测速。
- **旧版 Steam CDN 链接修复 & 本地旧缓存零空间复用**
  - 自动将图包中失效的 `cloud-1~4.steamusercontent.com` 改写为 `https://steamusercontent-a.akamaihd.net/`，原文件自动备份且严格保留原有 JSON 排版与 Lua 脚本。
  - **自动映射旧缓存**：若本地已存有 `httpcloud3...` 等旧命名缓存（含 `.rawt` / `.rawm`），通过 NTFS 硬链接零额外磁盘占用直接复用为新 CDN 缓存文件名，免去重复下载并拯救已绝版资源。
- **智能零压缩极速打包 & 一键分享**
  - 导出 `.zip`（兼容 `.ttsmod`）时自动识别已压缩格式（PNG/JPG/MP3/OGG/PDF/Unity3D/RAWT 等），使用零压缩 `Store` 模式秒级封包，仅对 JSON/OBJ 等文本执行快速压缩，并自动附带可读 `清单.txt` 与 `tts-tool-manifest.json`。
  - 支持一键打包并写入系统剪贴板，自动拉起 **QQ / 微信 / KOOK**，同时支持一键复制发群说明文案。
- **安全导入与一键撤销**
  - 支持直接拖拽 `.zip` / `.rar` / `.ttsmod` 到窗口安全导入，覆盖同名文件前自动打包事务备份，随时支持「撤销上次导入」完整回退。
- **暂存归档 & 回收站批量清理**
  - **暂存归档**：将暂不游玩的超大旧版本 JSON 一键移入 `TTS图包管家-备份\暂存归档\`，保留缓存保护同时大幅瘦身活动目录。
  - **清理维护**：支持批量移入 Windows 回收站清理孤儿缓存、联网核验后仅刷新仍可重新下载的旧缓存、智能安全删除（独占素材先备份再移除）、一键整理遗留 `.tts-tool-bak-*` 备份。

---

### 快速开始与使用方法

#### 方式一：直接下载运行（推荐）
1. 从本仓库根目录下载编译好的 **[TTS图包管家.exe](./TTS图包管家.exe)**（或克隆仓库后直接运行）。
2. 系统要求：**Windows 10 / 11 (x64)**，且已安装 [.NET 6.0 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/6.0)（或更高版本 `.NET 8 / 10 Desktop Runtime`）。
3. 双击 `TTS图包管家.exe` 即可启动使用。

#### 方式二：从源码编译与发布
需要安装 `.NET 6.0 SDK`（或更高版本）：

```powershell
# 克隆仓库
git clone https://github.com/Schemingk/TTS-manager.git
cd TTS-manager

# Release 编译
dotnet build TtsManager.csproj -c Release

# 发布单文件可执行程序
dotnet publish TtsManager.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

#### 日常使用指南
1. **设置目录**：首次打开会自动从注册表、`libraryfolders.vdf` 与文档目录探测 TTS 的 `Mods` 与 `Saves` 目录；也可点击顶部 **「自动检测目录」** 或 **「更改 Mods / 更改 Saves」** 手动指定。
2. **修复与补全图包**：
   - 先筛选 **「旧链接/可复用缓存」**，点击 **「修复旧链接并映射缓存」**（或批量操作），优先把旧网址换成新 CDN 并复用本地已有旧缓存。
   - 再筛选 **「有缺失」**，如需代理可在顶部填写代理地址（如 `127.0.0.1:7890`）并点 **「测试连接」**，然后点击 **「补全缺失资源」**。
3. **打包导出与分享**：选中图包后，可点击 **「导出完整ZIP」**、**「复制到文件夹」**，或直接点击 **「发到 QQ / 微信 / KOOK」** 后在聊天窗口 `Ctrl+V` 发送。
4. **导入压缩包**：直接将 `.zip` / `.rar` / `.ttsmod` 拖入窗口任意位置即可安全导入；若需回退，点击 **「撤销上次导入」**。
5. **缓存维护与归档**：
   - 使用 **「查找无用缓存」** 可查看未被任何图包/存档/暂存包引用的孤儿文件，支持导出清单或安全移入回收站。
   - 对暂不游玩的超大版本图包，可点击 **「暂存归档」** 移出活动目录，需要时切到「暂存归档」标签页一键恢复。
6. **运行内置沙盒自检（可选）**：
   ```powershell
   .\TTS图包管家.exe --self-test "$env:TEMP\tts_selftest.txt"
   ```

---

### 安全与备份目录结构

所有备份、临时分享包与暂存归档统一存放在 `Mods` 同级的 **`TTS图包管家-备份`** 文件夹中，不污染 `Workshop` 目录：

```text
TTS图包管家-备份/
├── 链接修复备份/      # 修改 JSON 前的原始文件备份 & 整理的遗留 .tts-tool-bak 文件
├── 删除备份/          # 智能删除图包前打包的 JSON + 独占素材备份（附恢复说明）
├── 导入撤销备份/      # 最近一次导入前的被覆盖文件事务备份
├── 分享临时包/        # 一键分享生成的临时压缩包
└── 暂存归档/          # 从 Workshop / Saves / Saved Objects 暂存归档的项目
```

程序配置与增量索引保存在 `%LOCALAPPDATA%\TTS图包管家\`（`settings.json` 与 `pack-index-v1.json`）。

---

## English Documentation

### Overview

**TTS 图包管家 (`TTS-manager`)** is a high-performance, native Windows desktop manager for **Tabletop Simulator (TTS)** mods, saves, and local asset caches, built with **.NET 6** and **WPF**.

Traditional TTS mod utilities often freeze or become "Not Responding" when scanning tens of thousands of cached files and 50+ MB JSON saves on the UI thread. **TTS-manager** solves this with a **fully asynchronous worker architecture, a zero-DOM lenient UTF-8 JSON scanner, a persistent incremental index, and UI virtualization**, keeping interactions smooth even with 40+ GB of local caches.

### Key Features

- **Zero-Freeze Async Architecture & Incremental Index**:
  - Custom single-pass `LenientJsonScanner` handles malformed/unescaped control characters in real-world TTS JSONs while skipping `LuaScript` / `XmlUI` blocks.
  - Persistent `pack-index-v1.json` cache enables near-instant warm scans, paired with virtualized lists and background thumbnail decoding.
- **4-Category Management & Cross-Reference Protection**:
  - Manage **Workshop Mods**, **Local Saves**, **Saved Objects**, and **Archived Packs** from a unified interface.
  - Smart deletion and orphan cache scans check references across all 4 categories so shared assets used by saves or archived mods are never deleted by mistake.
- **16-Way Concurrent Downloader & Proxy Diagnostics**:
  - Downloads missing images, models, asset bundles, audio, and PDFs concurrently with automatic HTML error-page rejection and atomic writes.
  - Supports **Auto (System/TUN)**, **Manual Proxy**, and **Direct** modes with built-in connectivity checks (Baidu, Steam CDN, Imgur).
- **Legacy Steam CDN Fixer & Zero-Copy Local Cache Rescue**:
  - Rewrites deprecated `cloud-1~4.steamusercontent.com` URLs to `https://steamusercontent-a.akamaihd.net/` while preserving JSON formatting and untouched scripts.
  - Automatically maps existing legacy-named local caches (`httpcloud3...`, including `.rawt`/`.rawm`) to new CDN filenames via NTFS hardlinks (`CreateHardLinkW`), avoiding redundant downloads and rescuing dead links.
- **Smart Zero-Compression Export & 1-Click Share**:
  - Exports `.zip` bundles (compatible with `.ttsmod`) using `NoCompression` (`Store`) for already-compressed media/bundles and `Fastest` compression for JSON/OBJ text, complete with `清单.txt` and `tts-tool-manifest.json`.
  - Copies exported archives to the Windows clipboard and launches **QQ / WeChat / KOOK** with optional group message captions.
- **Safe Import (`ZIP` / `RAR` / `.ttsmod`) with 1-Click Undo**:
  - Drag and drop archives directly into the window; overwritten files are automatically backed up in a transaction archive for instant 1-click rollback.
- **Cold-Storage Archiving & Batched Recycle Bin Cleanup**:
  - Move rarely played giant JSON packs into cold storage without losing cache protection, and send orphan or refreshable caches to the Windows Recycle Bin in fast batched `SHFileOperationW` calls.

### Quick Start

1. **Run Prebuilt Executable**: Download [`TTS图包管家.exe`](./TTS图包管家.exe) from the repository root and double-click to run (requires Windows 10/11 x64 with [.NET 6.0+ Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/6.0)).
2. **Build from Source**:
   ```powershell
   git clone https://github.com/Schemingk/TTS-manager.git
   cd TTS-manager
   dotnet build TtsManager.csproj -c Release
   dotnet publish TtsManager.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
   ```
3. **Run Headless Sandbox Self-Test**:
   ```powershell
   .\TTS图包管家.exe --self-test "$env:TEMP\tts_selftest.txt"
   ```

---

## License

This project is open-sourced under the [MIT License](./LICENSE).
