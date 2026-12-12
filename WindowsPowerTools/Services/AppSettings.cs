﻿using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.UI.Xaml;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 一条可搜索条目：既包括侧边栏页面，也包括页面内的各个功能选项。
    /// <see cref="Tag"/> 是它所属页面的导航 Tag，命中后跳转到该页面。
    /// </summary>
    public sealed class SearchKeyword
    {
        /// <summary>功能唯一标识（仅功能条目有值）；非空表示可以加入首页快捷栏。</summary>
        public string Id { get; set; } = string.Empty;

        public string Tag { get; set; } = string.Empty;

        public string Zh { get; set; } = string.Empty;

        public string En { get; set; } = string.Empty;

        /// <summary>条目图标（Segoe Fluent Icons 字形）。</summary>
        public string Glyph { get; set; } = string.Empty;

        /// <summary>当前语言下用于展示的名称。</summary>
        public string Name => Localization.Current == Localization.English ? En : Zh;

        /// <summary>当前关键词是否命中查询串（中英文任一包含即算命中，忽略大小写）。</summary>
        public bool Matches(string query) =>
            (!string.IsNullOrEmpty(Zh) && Zh.Contains(query, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(En) && En.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 应用设置，以 JSON 持久化到
    /// <c>C:\Users\&lt;当前用户&gt;\AppData\WindowsPowerTools\WPT.Settings.Json</c>。
    /// 读取失败时回退到内置默认值，不影响启动；写入失败时仅本次运行内生效。
    /// </summary>
    public static class AppSettings
    {
        private const string FolderName = "WindowsPowerTools";
        private const string FileName = "WPT.Settings.Json";

        /// <summary>配置文件所在目录。</summary>
        public static string ConfigDirectory { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "AppData",
            FolderName);

        /// <summary>配置文件完整路径（设置页「打开设置存储位置」用它定位）。</summary>
        public static string ConfigPath { get; } = Path.Combine(ConfigDirectory, FileName);

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true,
            // 不转义中文，配置文件可直接阅读
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        private static SettingsModel _model = SettingsModel.CreateDefault();

        /// <summary>界面主题，默认深色。</summary>
        public static ElementTheme Theme
        {
            get => _model.Theme switch
            {
                "light" => ElementTheme.Light,
                "system" => ElementTheme.Default,
                _ => ElementTheme.Dark,
            };
            set => _model.Theme = value switch
            {
                ElementTheme.Light => "light",
                ElementTheme.Default => "system",
                _ => "dark",
            };
        }

        /// <summary>界面语言，默认简体中文。</summary>
        public static string Language
        {
            get => _model.Language;
            set => _model.Language = value;
        }

        /// <summary>点击关闭按钮后是否回退到托盘（不退出程序），默认开启。</summary>
        public static bool MinimizeToTray
        {
            get => _model.MinimizeToTray;
            set => _model.MinimizeToTray = value;
        }

        /// <summary>高级模式：打开后侧边栏才显示「程序员」入口。</summary>
        public static bool AdvancedMode
        {
            get => _model.AdvancedMode;
            set => _model.AdvancedMode = value;
        }

        /// <summary>启动时是否自动加载内核驱动（仅在开启高级模式时执行）。</summary>
        public static bool AutoLoadDriver
        {
            get => _model.AutoLoadDriver;
            set => _model.AutoLoadDriver = value;
        }

        /// <summary>日志等级："debug"=调试（记录所有内容）、"normal"=默认（只记录操作与错误）。</summary>
        public static string LogLevel
        {
            get => _model.LogLevel;
            set => _model.LogLevel = value;
        }

        /// <summary>是否记录调试级日志。</summary>
        public static bool IsDebugLogging => _model.LogLevel == "debug";

        /// <summary>是否启用「快捷键置顶窗口」。</summary>
        public static bool PinWindowHotkeyEnabled
        {
            get => _model.PinWindowHotkeyEnabled;
            set => _model.PinWindowHotkeyEnabled = value;
        }

        /// <summary>是否启用「卡死窗口强制关闭」：2 秒内连按两次 Alt+F4 强制结束前台窗口所属进程。</summary>
        public static bool KillHungWindowEnabled
        {
            get => _model.KillHungWindowEnabled;
            set => _model.KillHungWindowEnabled = value;
        }

        /// <summary>是否在资源管理器文件右键菜单中加入「强制删除」。</summary>
        public static bool ForceDeleteContextMenuEnabled
        {
            get => _model.ForceDeleteContextMenuEnabled;
            set => _model.ForceDeleteContextMenuEnabled = value;
        }

        /// <summary>是否启用「勒索病毒防护」（需要内核驱动，仅在高级模式下提供）。</summary>
        public static bool RansomwareProtectionEnabled
        {
            get => _model.RansomwareProtectionEnabled;
            set => _model.RansomwareProtectionEnabled = value;
        }

        /// <summary>结束进程时是否跳过确认对话框（用户勾选「不再提示」）。</summary>
        public static bool KillConfirmDisabled
        {
            get => _model.KillConfirmDisabled;
            set => _model.KillConfirmDisabled = value;
        }

        /// <summary>普通删除文件时是否跳过确认对话框（用户勾选「下次不再询问」）。</summary>
        public static bool FileDeleteConfirmDisabled
        {
            get => _model.FileDeleteConfirmDisabled;
            set => _model.FileDeleteConfirmDisabled = value;
        }

        /// <summary>置顶窗口用的全局快捷键，形如 <c>Ctrl + Win + T</c>。</summary>
        public static string PinWindowHotkey
        {
            get => _model.PinWindowHotkey;
            set => _model.PinWindowHotkey = value;
        }

        /// <summary>窗口置顶时四周提示边框的粗细（px）。</summary>
        public static double PinBorderThickness
        {
            get => _model.PinBorderThickness;
            set => _model.PinBorderThickness = value;
        }

        /// <summary>窗口置顶时四周提示边框的颜色，<c>#RRGGBB</c> 格式。</summary>
        public static string PinBorderColor
        {
            get => _model.PinBorderColor;
            set => _model.PinBorderColor = value;
        }

        /// <summary>窗口置顶时四周提示边框的圆角半径（px）。</summary>
        public static double PinBorderCornerRadius
        {
            get => _model.PinBorderCornerRadius;
            set => _model.PinBorderCornerRadius = value;
        }

        /// <summary>置顶成功时是否播放提示音。</summary>
        public static bool PinSoundEnabled
        {
            get => _model.PinSoundEnabled;
            set => _model.PinSoundEnabled = value;
        }

        /// <summary>是否启用「窗口反捕获」（含全局快捷键），默认开启。</summary>
        public static bool AntiCaptureEnabled
        {
            get => _model.AntiCaptureEnabled;
            set => _model.AntiCaptureEnabled = value;
        }

        /// <summary>窗口反捕获用的全局快捷键，形如 <c>Ctrl + Win + H</c>。</summary>
        public static string AntiCaptureHotkey
        {
            get => _model.AntiCaptureHotkey;
            set => _model.AntiCaptureHotkey = value;
        }

        /// <summary>反捕获提示边框的粗细（px）。</summary>
        public static double AntiCaptureBorderThickness
        {
            get => _model.AntiCaptureBorderThickness;
            set => _model.AntiCaptureBorderThickness = value;
        }

        /// <summary>反捕获提示边框的颜色，<c>#RRGGBB</c> 格式。</summary>
        public static string AntiCaptureBorderColor
        {
            get => _model.AntiCaptureBorderColor;
            set => _model.AntiCaptureBorderColor = value;
        }

        /// <summary>反捕获提示边框的圆角半径（px）。</summary>
        public static double AntiCaptureBorderCornerRadius
        {
            get => _model.AntiCaptureBorderCornerRadius;
            set => _model.AntiCaptureBorderCornerRadius = value;
        }

        /// <summary>切换到反捕获状态时是否播放提示音。</summary>
        public static bool AntiCaptureSoundEnabled
        {
            get => _model.AntiCaptureSoundEnabled;
            set => _model.AntiCaptureSoundEnabled = value;
        }

        /// <summary>「全局唤醒」是否启用快捷键方式。</summary>
        public static bool AiWakeHotkeyEnabled
        {
            get => _model.AiWakeHotkeyEnabled;
            set => _model.AiWakeHotkeyEnabled = value;
        }

        /// <summary>AI 思考控制：打开时推理强度 high，关闭时为 none。</summary>
        public static bool AiThinkingEnabled
        {
            get => _model.AiThinkingEnabled;
            set => _model.AiThinkingEnabled = value;
        }

        /// <summary>AI 功能总开关：关闭后隐藏 AI 入口与全局唤醒。</summary>
        public static bool AiEnabled
        {
            get => _model.AiEnabled;
            set => _model.AiEnabled = value;
        }

        /// <summary>AI 对话模式："qa"（问答）/ "agentAsk"（Agent 询问批准）/ "agentAuto"（Agent 完全批准）。</summary>
        public static string AiMode
        {
            get => _model.AiMode;
            set => _model.AiMode = value;
        }

        /// <summary>AI 请求地址（完整的 OpenAI 格式对话接口地址）。</summary>
        public const string DefaultAiApiBaseUrl = "https://api.deepseek.com/chat/completions";

        /// <summary>AI 请求地址：用户填写的完整 URL，原样使用，不做格式校验。</summary>
        public static string AiApiBaseUrl
        {
            get => string.IsNullOrWhiteSpace(_model.AiApiBaseUrl)
                ? DefaultAiApiBaseUrl
                : _model.AiApiBaseUrl.Trim();
            set => _model.AiApiBaseUrl = string.IsNullOrWhiteSpace(value)
                ? DefaultAiApiBaseUrl
                : value.Trim();
        }

        /// <summary>AI 上下文上限（token 估算值），超过后自动压缩历史；默认 128K。</summary>
        public static int AiContextLimit
        {
            get => _model.AiContextLimit;
            set => _model.AiContextLimit = Math.Clamp(value, 8192, 1048576);
        }

        /// <summary>「全局唤醒」的快捷键，形如 <c>Ctrl + Alt + W</c>。</summary>
        public static string AiWakeHotkey
        {
            get => _model.AiWakeHotkey;
            set => _model.AiWakeHotkey = value;
        }

        /// <summary>「全局唤醒」是否启用鼠标多击方式。</summary>
        public static bool AiWakeMouseEnabled
        {
            get => _model.AiWakeMouseEnabled;
            set => _model.AiWakeMouseEnabled = value;
        }

        /// <summary>鼠标唤醒后是否启用防误触（2 秒无操作或点击输入框以外即关窗）。</summary>
        public static bool AiWakeMisclickGuard
        {
            get => _model.AiWakeMisclickGuard;
            set => _model.AiWakeMisclickGuard = value;
        }

        /// <summary>「置顶窗口」是否启用鼠标多击触发（第二种触发方式）。</summary>
        public static bool PinWindowMouseEnabled
        {
            get => _model.PinWindowMouseEnabled;
            set => _model.PinWindowMouseEnabled = value;
        }

        /// <summary>「置顶窗口」的鼠标连击次数（2 秒内 4 / 5 / 6 击）。</summary>
        public static int PinWindowClickCount
        {
            get => _model.PinWindowClickCount;
            set => _model.PinWindowClickCount = value;
        }

        /// <summary>「窗口反捕获」是否启用鼠标多击触发（第二种触发方式）。</summary>
        public static bool AntiCaptureMouseEnabled
        {
            get => _model.AntiCaptureMouseEnabled;
            set => _model.AntiCaptureMouseEnabled = value;
        }

        /// <summary>「窗口反捕获」的鼠标连击次数（2 秒内 4 / 5 / 6 击）。</summary>
        public static int AntiCaptureClickCount
        {
            get => _model.AntiCaptureClickCount;
            set => _model.AntiCaptureClickCount = value;
        }

        /// <summary>「全局唤醒」的鼠标连击次数（2 秒内 4 / 5 / 6 击）。</summary>
        public static int AiWakeClickCount
        {
            get => _model.AiWakeClickCount;
            set => _model.AiWakeClickCount = value;
        }

        /// <summary>DPAPI 加密后的 DeepSeek API Key（Base64 密文，仅由 AiKeyStore 读写）。</summary>
        public static string AiKeyProtected
        {
            get => _model.AiKeyProtected;
            set => _model.AiKeyProtected = value;
        }

        /// <summary>AI 问答历史文件的引用（相对配置目录，最新的在最前）。</summary>
        public static IReadOnlyList<string> ChatHistoryFiles => _model.ChatHistoryFiles;

        /// <summary>记录一个历史文件引用（重复引用会被移到最前）。</summary>
        public static void AddChatHistoryFile(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
            {
                return;
            }

            _model.ChatHistoryFiles.RemoveAll(p => string.Equals(p, relativePath, StringComparison.OrdinalIgnoreCase));
            _model.ChatHistoryFiles.Insert(0, relativePath);

            // 只保留最近 100 条引用，避免配置文件无限增长
            while (_model.ChatHistoryFiles.Count > 100)
            {
                _model.ChatHistoryFiles.RemoveAt(_model.ChatHistoryFiles.Count - 1);
            }

            Save();
        }

        /// <summary>移除一个历史文件引用（删除历史时调用）。</summary>
        public static void RemoveChatHistoryFile(string relativePath)
        {
            if (_model.ChatHistoryFiles.RemoveAll(p => string.Equals(p, relativePath, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                Save();
            }
        }

        /// <summary>
        /// 全局搜索条目（含中文、英文两种写法）：页面本身 + 各页面内的功能选项。
        /// 属于静态配置，直接写在代码里，不随 WPT.Settings.Json 持久化。
        /// 新增功能时在这里补一条，搜索即可命中；带 <see cref="SearchKeyword.Id"/> 的条目才能加入首页快捷栏。
        /// </summary>
        public static IReadOnlyList<SearchKeyword> SearchKeywords { get; } = new List<SearchKeyword>
        {
            // 页面
            new() { Tag = "home", Zh = "首页", En = "Home", Glyph = "\uE80F" },
            new() { Tag = "powertools", Zh = "超级功能", En = "PowerTools", Glyph = "\uE90F" },
            new() { Tag = "programmer", Zh = "程序员", En = "Programmer", Glyph = "\uE756" },
            new() { Tag = "ai", Zh = "AI & Agent", En = "AI & Agent", Glyph = "\uE8BD" },
            new() { Tag = "settings", Zh = "设置", En = "Settings", Glyph = "\uE713" },

            // 首页 · 功能选项
            new() { Id = "startup", Tag = "home", Zh = "启动项管理", En = "Startup apps", Glyph = "\uE768" },
            new() { Id = "account", Tag = "home", Zh = "设置账户密码", En = "Set account password", Glyph = "\uE72E" },
            new() { Id = "bcd", Tag = "home", Zh = "BCD 设置（高级）", En = "BCD settings (advanced)", Glyph = "\uE713" },

            // 超级功能 · 功能选项（「快捷键置顶窗口」与「窗口反捕获」不支持加入快捷栏，故不设 Id）
            new() { Tag = "powertools", Zh = "快捷键置顶窗口", En = "Pin window with a hotkey", Glyph = "\uE840" },
            new() { Id = "dns", Tag = "powertools", Zh = "GitHub 修复", En = "GitHub Fix", Glyph = "\uE774" },
            new() { Id = "qr", Tag = "powertools", Zh = "二维码工具", En = "QR code tool", Glyph = "\uE71B" },
            new() { Id = "devices", Tag = "powertools", Zh = "隐藏/显示系统设备", En = "Hide/show system devices", Glyph = "\uE772" },
            new() { Id = "activation", Tag = "powertools", Zh = "激活 Windows", En = "Activate Windows", Glyph = "\uE192" },
            new() { Id = "pngico", Tag = "powertools", Zh = "PNG 转 ICO", En = "Convert PNG to ICO", Glyph = "\uE91B" },
            new() { Tag = "powertools", Zh = "窗口反捕获", En = "Anti-capture window", Glyph = "\uE72E" },
            new() { Tag = "powertools", Zh = "卡死窗口强制关闭", En = "Force-close hung windows", Glyph = "\uE711" },
            new() { Tag = "powertools", Zh = "文件右键强制删除", En = "Force-delete file context menu", Glyph = "\uE74D" },

            // AI & Agent · 功能选项
            new() { Id = "aiword", Tag = "ai", Zh = "AI 单词", En = "AI word", Glyph = "\uE8BD" },
            new() { Id = "aiqa", Tag = "ai", Zh = "AI 问答", En = "AI chat", Glyph = "\uE8BD" },
            new() { Tag = "ai", Zh = "AI & Agent API KEY 配置", En = "AI & Agent API key", Glyph = "\uE8D7" },
            new() { Tag = "ai", Zh = "全局唤醒", En = "Global wake", Glyph = "\uE945" },

            // 设置 · 功能选项
            new() { Tag = "settings", Zh = "主题", En = "Theme", Glyph = "\uE790" },
            new() { Tag = "settings", Zh = "语言", En = "Language", Glyph = "\uE774" },
            new() { Tag = "settings", Zh = "关闭按钮行为", En = "Close button behavior", Glyph = "\uE8B7" },
            new() { Tag = "settings", Zh = "存储位置", En = "Settings location", Glyph = "\uE8B7" },
            new() { Tag = "settings", Zh = "日志等级", En = "Log level", Glyph = "\uE7C3" },
            new() { Tag = "settings", Zh = "AI & Agent API KEY 配置", En = "AI & Agent API key", Glyph = "\uE8D7" },
            new() { Tag = "settings", Zh = "开机自启动", En = "Run at startup", Glyph = "\uE7E8" },
        };

        // ------------------------------------------------------------------
        // 首页快捷栏：保存功能 Id 列表，按添加顺序展示
        // ------------------------------------------------------------------

        /// <summary>快捷栏中的功能 Id（按添加顺序）。</summary>
        public static IReadOnlyList<string> QuickBarIds => _model.QuickBarIds;

        /// <summary>该功能是否已在快捷栏中。</summary>
        public static bool IsInQuickBar(string id) => _model.QuickBarIds.Contains(id);

        /// <summary>按 Id 查找可加入快捷栏的功能；找不到（或该功能不支持）返回 null。</summary>
        public static SearchKeyword? FindFeature(string id)
        {
            if (string.IsNullOrEmpty(id))
            {
                return null;
            }

            foreach (SearchKeyword keyword in SearchKeywords)
            {
                if (keyword.Id == id)
                {
                    return keyword;
                }
            }

            return null;
        }

        public static void AddToQuickBar(string id)
        {
            if (FindFeature(id) is null || _model.QuickBarIds.Contains(id))
            {
                return;
            }

            _model.QuickBarIds.Add(id);
            Save();
            AppLog.Operation($"快捷栏：添加 {id}");
        }

        public static void RemoveFromQuickBar(string id)
        {
            if (_model.QuickBarIds.Remove(id))
            {
                Save();
                AppLog.Operation($"快捷栏：移除 {id}");
            }
        }

        /// <summary>按拖动后的新顺序保存快捷栏（拖动排序结束时调用）。</summary>
        public static void SetQuickBarOrder(IReadOnlyList<string> ids)
        {
            var order = new List<string>(ids.Count);
            foreach (string id in ids)
            {
                if (FindFeature(id) is not null && !order.Contains(id))
                {
                    order.Add(id);
                }
            }

            _model.QuickBarIds = order;
            Save();
        }

        // ------------------------------------------------------------------
        // 列表列布局（列顺序 / 宽度 / 排序状态）
        // ------------------------------------------------------------------

        /// <summary>读取某个列表的列布局偏好；没有保存过时返回空偏好（使用默认列）。</summary>
        public static ColumnLayoutPreference GetColumnLayout(string viewKey)
        {
            return _model.ColumnLayouts.TryGetValue(viewKey, out ColumnLayoutPreference? preference)
                ? preference
                : new ColumnLayoutPreference();
        }

        /// <summary>保存某个列表的列布局偏好。</summary>
        public static void SetColumnLayout(string viewKey, ColumnLayoutPreference preference)
        {
            if (string.IsNullOrEmpty(viewKey))
            {
                return;
            }

            _model.ColumnLayouts[viewKey] = preference;
            Save();
        }

        // ------------------------------------------------------------------
        // 文件保护（过滤器 / 内核霸占）路径
        // ------------------------------------------------------------------

        /// <summary>文件保护规则：路径 + 模式（过滤器 / 霸占）+ 拦截权限位。</summary>
        public static IReadOnlyList<ProtectedPathRule> ProtectedFileRules => _model.ProtectedFileRules;

        /// <summary>写入一条保护规则（同路径已存在时覆盖模式与权限位）。</summary>
        public static void SetProtectedFileRule(string path, int mode, int permissions)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            ProtectedPathRule? existing = _model.ProtectedFileRules.FirstOrDefault(
                item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (existing.Mode == mode && existing.Permissions == permissions)
                {
                    return;
                }

                existing.Mode = mode;
                existing.Permissions = permissions;
                Save();
                return;
            }

            _model.ProtectedFileRules.Add(new ProtectedPathRule
            {
                Path = path,
                Mode = mode,
                Permissions = permissions,
            });
            Save();
        }

        public static void RemoveProtectedFileRule(string path)
        {
            int removed = _model.ProtectedFileRules.RemoveAll(
                item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                Save();
            }
        }

        public static void ClearProtectedFileRules()
        {
            if (_model.ProtectedFileRules.Count == 0)
            {
                return;
            }

            _model.ProtectedFileRules.Clear();
            Save();
        }

        public static void Load()
        {
            try
            {
                if (!File.Exists(ConfigPath))
                {
                    return;
                }

                SettingsModel? loaded = JsonSerializer.Deserialize<SettingsModel>(
                    File.ReadAllText(ConfigPath), JsonOptions);

                if (loaded is not null)
                {
                    _model = loaded.Normalize();
                }
            }
            catch
            {
                // 配置损坏时使用默认值，不影响启动
                _model = SettingsModel.CreateDefault();
            }
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(ConfigDirectory);
                File.WriteAllText(ConfigPath, JsonSerializer.Serialize(_model, JsonOptions));
            }
            catch
            {
                // 写盘失败时忽略，设置仅在本次运行内生效
            }
        }

        /// <summary>可直接序列化的配置结构。</summary>
        private sealed class SettingsModel
        {
            public string Theme { get; set; } = "dark";

            public string Language { get; set; } = Localization.ChineseSimplified;

            public bool MinimizeToTray { get; set; } = true;

            /// <summary>高级模式：默认关闭，打开后显示「程序员」侧边栏入口。</summary>
            public bool AdvancedMode { get; set; }

            /// <summary>启动时自动加载内核驱动：默认关闭。</summary>
            public bool AutoLoadDriver { get; set; }

            /// <summary>日志等级："debug"（调试）/ "normal"（默认，只记录操作与错误）。</summary>
            public string LogLevel { get; set; } = "normal";

            public bool PinWindowHotkeyEnabled { get; set; } = true;

            /// <summary>卡死窗口强制关闭：默认关闭。</summary>
            public bool KillHungWindowEnabled { get; set; }

            /// <summary>文件右键强制删除：默认关闭。</summary>
            public bool ForceDeleteContextMenuEnabled { get; set; }

            /// <summary>勒索病毒防护：默认关闭（需要内核驱动）。</summary>
            public bool RansomwareProtectionEnabled { get; set; }

            /// <summary>结束进程时跳过确认对话框（用户勾选「不再提示」）。</summary>
            public bool KillConfirmDisabled { get; set; }

            /// <summary>普通删除文件时跳过确认对话框（用户勾选「下次不再询问」）。</summary>
            public bool FileDeleteConfirmDisabled { get; set; }

            public string PinWindowHotkey { get; set; } = "Ctrl + Win + T";

            public double PinBorderThickness { get; set; } = 4;

            public string PinBorderColor { get; set; } = "#00FF00";

            public double PinBorderCornerRadius { get; set; } = 8;

            public bool PinSoundEnabled { get; set; } = true;

            public bool AntiCaptureEnabled { get; set; } = true;

            public string AntiCaptureHotkey { get; set; } = "Ctrl + Win + H";

            public double AntiCaptureBorderThickness { get; set; } = 1;

            public string AntiCaptureBorderColor { get; set; } = "#FFFFFF";

            public double AntiCaptureBorderCornerRadius { get; set; } = 2;

            public bool AntiCaptureSoundEnabled { get; set; } = true;

            public bool AiWakeHotkeyEnabled { get; set; }

            public bool AiThinkingEnabled { get; set; } = true;

            /// <summary>AI 功能总开关，默认打开。</summary>
            public bool AiEnabled { get; set; } = true;

            /// <summary>AI 对话模式：qa / agentAsk / agentAuto。</summary>
            public string AiMode { get; set; } = "qa";

            /// <summary>AI 请求地址（OpenAI 兼容格式的 base URL）。</summary>
            public string AiApiBaseUrl { get; set; } = DefaultAiApiBaseUrl;

            public int AiContextLimit { get; set; } = 131072;

            public string AiWakeHotkey { get; set; } = "Ctrl + Alt + W";

            public bool AiWakeMouseEnabled { get; set; }

            /// <summary>鼠标唤醒后的防误触：默认打开。</summary>
            public bool AiWakeMisclickGuard { get; set; } = true;

            public bool PinWindowMouseEnabled { get; set; }

            public int PinWindowClickCount { get; set; } = 4;

            public bool AntiCaptureMouseEnabled { get; set; }

            public int AntiCaptureClickCount { get; set; } = 4;

            /// <summary>2 秒内连击左键的次数：4 / 5 / 6。</summary>
            public int AiWakeClickCount { get; set; } = 4;

            /// <summary>DPAPI 加密后的 AI API Key（Base64）。</summary>
            public string AiKeyProtected { get; set; } = string.Empty;

            /// <summary>AI 问答历史文件引用（相对配置目录，最新的在最前）。</summary>
            public List<string> ChatHistoryFiles { get; set; } = new();

            /// <summary>首页快捷栏中的功能 Id，按添加顺序排列。</summary>
            public List<string> QuickBarIds { get; set; } = new();

            /// <summary>各列表的列布局偏好（键为列表面标识，如 process / window）。</summary>
            public Dictionary<string, ColumnLayoutPreference> ColumnLayouts { get; set; } = new();

            /// <summary>文件保护规则（路径 + 模式 + 权限位）。</summary>
            public List<ProtectedPathRule> ProtectedFileRules { get; set; } = new();

            /// <summary>旧版仅记录路径的保护列表：加载时迁移到 ProtectedFileRules。</summary>
            public List<string> ProtectedFilePaths { get; set; } = new();

            public static SettingsModel CreateDefault() => new();

            /// <summary>补齐缺失/非法字段，保证外部手改的文件不会让程序出问题。</summary>
            public SettingsModel Normalize()
            {
                if (Theme is not ("dark" or "light" or "system"))
                {
                    Theme = "dark";
                }

                if (!Localization.IsSupported(Language))
                {
                    Language = Localization.ChineseSimplified;
                }

                if (string.IsNullOrWhiteSpace(PinWindowHotkey))
                {
                    PinWindowHotkey = "Ctrl + Win + T";
                }

                if (PinBorderThickness is < 0 or > 32)
                {
                    PinBorderThickness = 4;
                }

                if (LogLevel is not ("debug" or "normal"))
                {
                    LogLevel = "normal";
                }

                if (AiMode is not ("qa" or "agentAsk" or "agentAuto"))
                {
                    AiMode = "qa";
                }

                if (string.IsNullOrWhiteSpace(PinBorderColor))
                {
                    PinBorderColor = "#00FF00";
                }

                if (PinBorderCornerRadius is < 0 or > 32)
                {
                    PinBorderCornerRadius = 8;
                }

                if (string.IsNullOrWhiteSpace(AntiCaptureHotkey))
                {
                    AntiCaptureHotkey = "Ctrl + Win + H";
                }

                if (string.IsNullOrWhiteSpace(AiWakeHotkey))
                {
                    AiWakeHotkey = "Ctrl + Alt + W";
                }

                if (AiWakeClickCount is not (4 or 5 or 6))
                {
                    AiWakeClickCount = 4;
                }

                if (PinWindowClickCount is not (4 or 5 or 6))
                {
                    PinWindowClickCount = 4;
                }

                if (AntiCaptureClickCount is not (4 or 5 or 6))
                {
                    AntiCaptureClickCount = 4;
                }

                AiKeyProtected ??= string.Empty;
                ChatHistoryFiles ??= new List<string>();

                if (AntiCaptureBorderThickness is < 0 or > 32)
                {
                    AntiCaptureBorderThickness = 1;
                }

                if (string.IsNullOrWhiteSpace(AntiCaptureBorderColor))
                {
                    AntiCaptureBorderColor = "#FFFFFF";
                }

                if (AntiCaptureBorderCornerRadius is < 0 or > 32)
                {
                    AntiCaptureBorderCornerRadius = 2;
                }

                // 快捷栏：丢掉已不存在 / 不支持快捷栏的功能 Id 与重复项
                var validIds = new List<string>();
                if (QuickBarIds is not null)
                {
                    foreach (string id in QuickBarIds)
                    {
                        if (AppSettings.FindFeature(id) is not null && !validIds.Contains(id))
                        {
                            validIds.Add(id);
                        }
                    }
                }

                QuickBarIds = validIds;

                ProtectedFileRules ??= new List<ProtectedPathRule>();
                ProtectedFileRules.RemoveAll(
                    rule => rule is null || string.IsNullOrWhiteSpace(rule.Path));
                foreach (ProtectedPathRule rule in ProtectedFileRules)
                {
                    rule.Path = rule.Path.Trim();
                    rule.Mode = rule.Mode == 1 ? 1 : 0;
                    rule.Permissions &= ProtectedPathRule.AllPermissions;
                    if (rule.Permissions == 0)
                    {
                        rule.Permissions = ProtectedPathRule.DefaultPermissions;
                    }
                }

                // 旧版只保存路径：迁移成默认权限的过滤器规则
                ProtectedFilePaths ??= new List<string>();
                ProtectedFilePaths.RemoveAll(string.IsNullOrWhiteSpace);
                foreach (string legacyPath in ProtectedFilePaths)
                {
                    if (!ProtectedFileRules.Any(rule => string.Equals(
                            rule.Path, legacyPath, StringComparison.OrdinalIgnoreCase)))
                    {
                        ProtectedFileRules.Add(new ProtectedPathRule
                        {
                            Path = legacyPath,
                            Mode = 0,
                            Permissions = ProtectedPathRule.DefaultPermissions,
                        });
                    }
                }

                ProtectedFilePaths.Clear();

                ColumnLayouts ??= new Dictionary<string, ColumnLayoutPreference>();
                foreach (KeyValuePair<string, ColumnLayoutPreference> entry in ColumnLayouts)
                {
                    if (entry.Value is null)
                    {
                        continue;
                    }

                    entry.Value.Columns ??= new List<ColumnPreference>();
                    entry.Value.SortKey ??= string.Empty;
                }

                return this;
            }
        }
    }

    /// <summary>
    /// 一条文件保护规则：路径、保护方式（过滤器 / 内核霸占）与要拦截的操作。
    /// 权限位与驱动（WPT_FILE_PERM_*）保持一致。
    /// </summary>
    public sealed class ProtectedPathRule
    {
        public const int ModeFilter = 0;
        public const int ModeOccupy = 1;

        public const int PermissionRead = 0x1;
        public const int PermissionWrite = 0x2;
        public const int PermissionDelete = 0x4;
        public const int PermissionRename = 0x8;

        /// <summary>全部权限位。</summary>
        public const int AllPermissions =
            PermissionRead | PermissionWrite | PermissionDelete | PermissionRename;

        /// <summary>默认拦截：写、删除、重命名（允许读取）。</summary>
        public const int DefaultPermissions =
            PermissionWrite | PermissionDelete | PermissionRename;

        /// <summary>受保护的 Windows 路径。</summary>
        public string Path { get; set; } = string.Empty;

        /// <summary>保护方式：0 = 过滤器，1 = 内核霸占。</summary>
        public int Mode { get; set; }

        /// <summary>拦截的权限位组合。</summary>
        public int Permissions { get; set; } = DefaultPermissions;
    }
}
