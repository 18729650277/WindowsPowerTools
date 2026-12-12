using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using WindowsPowerTools.Pages.Programmer;
using WindowsPowerTools.Services;

namespace WindowsPowerTools.Pages
{
    /// <summary>输入栏中已添加的附件。</summary>
    public sealed class AttachmentItem
    {
        public string Name { get; set; } = string.Empty;

        public string Path { get; set; } = string.Empty;

        public bool IsImage { get; set; }

        /// <summary>文本类附件的内容（txt / log）。</summary>
        public string Text { get; set; } = string.Empty;

        /// <summary>图片缩略图（非图片或解码失败时为 null）。</summary>
        public ImageSource? Thumbnail { get; set; }

        /// <summary>是否允许移除：对话气泡里的图片卡片不显示移除按钮。</summary>
        public bool Removable { get; set; } = true;

        /// <summary>粘贴文本超过 4 行时生成的附件，可一键恢复成输入框文本。</summary>
        public bool IsPastedText { get; set; }

        /// <summary>附件图标（图片 / 文本），没有缩略图时占位显示。</summary>
        public string Glyph => IsImage ? "\uEB9F" : "\uE8A5";

        public Visibility ThumbnailVisibility =>
            Thumbnail is null ? Visibility.Collapsed : Visibility.Visible;

        public Visibility GlyphVisibility =>
            Thumbnail is null ? Visibility.Visible : Visibility.Collapsed;

        public Visibility RemoveVisibility =>
            Removable ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>「作为文本粘贴」只在粘贴生成的文本附件上显示。</summary>
        public Visibility RestoreTextVisibility =>
            IsPastedText && Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        public string RestoreTextLabel => Localization.T("AiPasteAsText");
    }

    /// <summary>
    /// AI 功能页：直接展示 AI 聊天界面，右上角提供「AI 单词」入口（弹出独立小窗）。
    /// 对话使用原生控件渲染 Markdown 与 LaTeX（Markdig + CSharpMath，不依赖 WebView）。
    /// </summary>
    public sealed partial class AiPage : Page
    {
        /// <summary>问答请求是否正在进行。</summary>
        private bool _qaBusy;

        /// <summary>当前回答的取消源；停止生成时取消；空闲时为 null。</summary>
        private CancellationTokenSource? _generationCts;

        /// <summary>输入栏中待发送的附件。</summary>
        public ObservableCollection<AttachmentItem> Attachments { get; } = new();

        /// <summary>一条对话消息（助手消息带本轮输出统计）。</summary>
        private sealed class ChatTurn
        {
            public ChatTurn(string role, string content, string reasoning = "")
            {
                Role = role;
                Content = content;
                Reasoning = reasoning;
                DisplayContent = content;
            }

            public string Role { get; }

            public string Content { get; }

            /// <summary>显示用文本：用户消息去掉「[图片附件：…]」占位行，图片改为卡片展示。</summary>
            public string DisplayContent { get; set; }

            public string Reasoning { get; }

            /// <summary>本次回答中执行过的 Agent 步骤（完成后随消息一起保留，默认收起）。</summary>
            public List<AgentStepSnapshot> Steps { get; init; } = new();

            /// <summary>show_user 告知用户的关键进度 / 结果。</summary>
            public List<string> Notes { get; init; } = new();

            /// <summary>本轮任务用时。</summary>
            public TimeSpan Duration { get; set; }

            /// <summary>这条用户消息携带的图片（当前会话带缩略图，历史记录只有名称）。</summary>
            public List<AttachmentItem> Images { get; init; } = new();

            /// <summary>发送时的全部附件快照，修改消息时还原到输入栏。</summary>
            public List<AttachmentItem> Attachments { get; init; } = new();

            /// <summary>本轮输出的 token 数与平均速度；载入历史时为 null。</summary>
            public AiChatResult? Stats { get; set; }

            /// <summary>Agent 任务未调用 finish_task 或异常结束：显示「重试」按钮从最后一步继续。</summary>
            public bool NeedsRetry { get; set; }
        }

        /// <summary>本次会话的问答历史（不持久化，清空后即丢弃）；思考过程随助手消息一起保留以便折叠查看。</summary>
        private readonly List<ChatTurn> _qaTurns = new();

        /// <summary>正在修改的用户消息下标；-1 表示普通发送。</summary>
        private int _editingIndex = -1;

        /// <summary>正在流式接收的回答片段。</summary>
        private readonly StringBuilder _streaming = new();

        /// <summary>当前这轮回答的思考过程（reasoning_content）。</summary>
        private readonly StringBuilder _reasoning = new();

        /// <summary>是否仍在思考阶段（思考内容自动展开，回答开始后自动折叠）。</summary>
        private bool _thinking;

        /// <summary>当前对话对应的历史 md 文件；为空表示下一条消息会新建一个。</summary>
        private string _historyPath = string.Empty;

        /// <summary>超长上下文的压缩摘要，以及已被摘要覆盖的轮数。</summary>
        private string _contextSummary = string.Empty;

        private int _contextCompressedTurns;

        /// <summary>对话区末尾的小字提示（正在思考 / 正在联网搜索）。</summary>
        private string _statusHint = string.Empty;

        /// <summary>是否跟随输出自动滚动；用户向上翻看时暂停，滑回底部后恢复。</summary>
        private bool _followOutput = true;

        /// <summary>正在流式输出的助手气泡及其内部控件（只更新它们，不重建整段对话）。</summary>
        private Border? _streamBubble;

        private StackPanel? _streamContent;

        private Expander? _streamExpand;

        private TextBlock? _streamThinkText;

        /// <summary>Agent 模式：每条思考显示为底部独立的一行无框文本。</summary>
        private StackPanel? _streamThoughtPanel;

        private ThoughtItem? _streamThoughtLive;

        private int _thoughtProcessedChars;

        /// <summary>Agent 任务开始时间与运行中的用时标题。</summary>
        private DateTime _taskStartedAt;

        private Expander? _streamTraceExpander;

        private DispatcherTimer? _taskTimer;

        /// <summary>show_user 的可见区域（不随思考 / 工具折叠）。</summary>
        private StackPanel? _streamNotesPanel;

        private readonly List<string> _agentNotes = new();

        private TextBlock? _streamHint;

        /// <summary>Agent 步骤容器（思考块下方、正文上方）。</summary>
        private StackPanel? _streamStepsPanel;

        /// <summary>本次回答的 Agent 步骤控件。</summary>
        private readonly Dictionary<string, AgentStepUi> _agentSteps = new();

        /// <summary>当前对话模式。</summary>
        private AiChatMode _aiMode = AiChatMode.Qa;

        /// <summary>模式下拉框初始化完成后才响应选择变化，避免启动时误写设置。</summary>
        private bool _modeInitialized;

        /// <summary>一个已完成的 Agent 步骤快照（用于回答结束后重绘对话）。</summary>
        private sealed class AgentStepSnapshot
        {
            public string Kind { get; init; } = "command";

            public string Header { get; init; } = string.Empty;

            public string Output { get; init; } = string.Empty;

            public IReadOnlyList<AiDiffLine> Diff { get; init; } = Array.Empty<AiDiffLine>();

            public bool Success { get; init; }
        }

        /// <summary>一个 Agent 步骤：展开显示目标与内容，完成后自动收起。</summary>
        private sealed class AgentStepUi
        {
            public string BaseHeader { get; init; } = string.Empty;

            public string Kind { get; init; } = "command";

            public int Sequence { get; init; }

            public TextBlock Header { get; init; } = null!;

            public TextBox Output { get; init; } = null!;

            public StackPanel Content { get; init; } = null!;

            public Button StopButton { get; init; } = null!;

            public StringBuilder Buffer { get; } = new();

            public IReadOnlyList<AiDiffLine> Diff { get; set; } = Array.Empty<AiDiffLine>();

            public bool Success { get; set; }

            public Action? StopAction { get; set; }
        }

        /// <summary>一条可折叠的思考卡片：折叠时只显示标题，展开后显示文本框。</summary>
        private sealed class ThoughtItem
        {
            public StackPanel Root { get; init; } = null!;

            public TextBox Box { get; init; } = null!;
        }

        /// <summary>步骤序号，保证快照按执行顺序重绘。</summary>
        private int _agentStepSequence;

        /// <summary>
        /// 步骤的线程安全数据副本：回调和 UI 刷新是异步的，快照必须从这份数据取，
        /// 否则回答刚结束时可能拿到尚未刷新的状态。
        /// </summary>
        private readonly object _agentRecordsLock = new();

        private readonly List<AgentStepRecord> _agentRecords = new();

        /// <summary>Agent 步骤的原始数据（不依赖 UI 控件）。</summary>
        private sealed class AgentStepRecord
        {
            public string Id { get; init; } = string.Empty;

            public int Sequence { get; init; }

            public string Kind { get; init; } = "command";

            public string Header { get; init; } = string.Empty;

            public StringBuilder Buffer { get; } = new();

            public IReadOnlyList<AiDiffLine> Diff { get; set; } = Array.Empty<AiDiffLine>();

            public bool Success { get; set; }
        }

        /// <summary>是否已有一个流式刷新排队（合并到一次 UI 刷新，不丢 token）。</summary>
        private bool _streamUpdateQueued;
        private string? _aiBalance;
        private bool _balanceRefreshing;

        /// <summary>配置面板初始化完成后才响应控件事件，避免启动时误写设置。</summary>
        private bool _configInitialized;

        /// <summary>正在录入「全局唤醒」快捷键。</summary>
        private bool _recordingWakeHotkey;

        /// <summary>API KEY 输入框里显示的是占位点（已有 Key，未修改过）。</summary>
        private bool _apiKeyMasked;

        /// <summary>已保存 Key 时输入框里显示的占位内容，不代表真实值。</summary>
        private const string ApiKeyMask = "••••••••";

        /// <summary>正在选择导入文件 / 选择 Key：这段时间不按「点击窗口外」关闭窗口。</summary>
        private bool _importingKey;

        public AiPage()
        {
            InitializeComponent();

            ApplyLanguage();

            // 恢复上次的对话模式（问答 / Agent 询问批准 / Agent 完全批准）
            _aiMode = ParseMode(AppSettings.AiMode);
            AiModeComboBox.SelectedIndex = (int)_aiMode;
            _modeInitialized = true;

            // 思考开关初值与设置一致
            ThinkingButton.IsChecked = AppSettings.AiThinkingEnabled;
            UpdateThinkingButtonText();
            ApplyThinkingPolicy();

            // AI 配置面板初值
            WakeHotkeyCheckBox.IsChecked = AppSettings.AiWakeHotkeyEnabled;
            WakeMouseCheckBox.IsChecked = AppSettings.AiWakeMouseEnabled;
            WakeGuardCheckBox.IsChecked = AppSettings.AiWakeMisclickGuard;
            WakeClickComboBox.SelectedIndex = AppSettings.AiWakeClickCount switch
            {
                5 => 1,
                6 => 2,
                _ => 0,
            };
            WakeHotkeyBox.Text = AppSettings.AiWakeHotkey;
            ContextLimitBox.Value = AppSettings.AiContextLimit;
            ApiBaseUrlBox.Text = AppSettings.AiApiBaseUrl;
            _configInitialized = true;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Localization.LanguageChanged += ApplyLanguage;

            // 提权进程收不到 OLE 拖放消息，由 WindowDropService 接管 WM_DROPFILES 后转成事件
            WindowDropService.FilesDropped -= OnWindowFilesDropped;
            WindowDropService.FilesDropped += OnWindowFilesDropped;

            // 录入全局唤醒快捷键时接收钩子独占捕获到的按键
            if (App.MainWindow is { } mainWindow)
            {
                mainWindow.AiWakeHotKeyCaptured -= OnWakeHotKeyCaptured;
                mainWindow.AiWakeHotKeyCaptured += OnWakeHotKeyCaptured;
            }

            // 页面被缓存（NavigationCacheMode=Required），离开期间语言可能已切换，
            // 重新进入时需要重新套用文案（ApplyLanguage 内部会重绘对话）。
            ApplyLanguage();

            _ = RefreshBalanceAsync();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            Localization.LanguageChanged -= ApplyLanguage;
            WindowDropService.FilesDropped -= OnWindowFilesDropped;

            if (App.MainWindow is { } mainWindow)
            {
                mainWindow.AiWakeHotKeyCaptured -= OnWakeHotKeyCaptured;
            }

            // 兜底：离开页面时若仍在录入快捷键，结束键盘独占
            _recordingWakeHotkey = false;
            App.MainWindow?.EndAiWakeHotKeyCapture();
        }

        private void OnWindowFilesDropped(IReadOnlyList<string> paths) => _ = AddDroppedFilesAsync(paths);

        /// <summary>把资源管理器拖入的文件加到附件栏（与 OLE 拖放共用添加入口）。</summary>
        private async Task AddDroppedFilesAsync(IReadOnlyList<string> paths)
        {
            foreach (string path in paths)
            {
                try
                {
                    await AddAttachmentAsync(path, Path.GetFileName(path));
                }
                catch (Exception ex)
                {
                    AppLog.Error($"拖入附件失败：{path}", ex);
                }
            }
        }

        /// <summary>右键功能卡片：加入快捷栏。</summary>
        private void FeatureCard_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            if (sender is not FrameworkElement element || element.Tag is not string featureId)
            {
                return;
            }

            QuickBarMenus.ShowAddMenu(element, featureId, e.GetPosition(element));
            e.Handled = true;
        }

        /// <summary>执行本页的某个功能（供快捷栏 / 搜索调用）。</summary>
        internal void InvokeFeature(string featureId)
        {
            if (!IsLoaded)
            {
                void OnLoadedOnce(object sender, RoutedEventArgs e)
                {
                    Loaded -= OnLoadedOnce;
                    InvokeFeature(featureId);
                }

                Loaded += OnLoadedOnce;
                return;
            }

            switch (featureId)
            {
                case "aiword":
                    App.MainWindow?.ShowAiWordWindow();
                    break;
                case "aiqa":
                    QaInputBox.Focus(FocusState.Programmatic);
                    break;
            }
        }

        /// <summary>从「AI 单词」转入对话：把该单词作为一条提问直接发进当前对话。</summary>
        internal void StartWordChat(string word)
        {
            if (!IsLoaded)
            {
                void OnLoadedOnce(object sender, RoutedEventArgs e)
                {
                    Loaded -= OnLoadedOnce;
                    StartWordChat(word);
                }

                Loaded += OnLoadedOnce;
                return;
            }

            string prompt = string.Format(Localization.T("AiWordToChatPrompt"), word);
            EndEdit(clearInput: false);
            QaInputBox.Text = prompt;

            // 正在回答时不打断，只把问题填进输入框
            if (_qaBusy)
            {
                QaInputBox.Focus(FocusState.Programmatic);
                return;
            }

            _ = SendQaAsync();
        }

        private void ApplyLanguage()
        {
            TitleText.Text = Localization.T("AiTitle");
            AiWordButtonText.Text = Localization.T("AiWordCardTitle");
            UpdateBalanceText();

            QaInputBox.PlaceholderText = Localization.T("AiQaInputPlaceholder");
            UpdateSendButtonAppearance();
            ToolTipService.SetToolTip(NewChatButton, Localization.T("AiQaClearTooltip"));
            ToolTipService.SetToolTip(HistoryButton, Localization.T("AiHistoryTooltip"));
            ToolTipService.SetToolTip(AttachButton, Localization.T("AiAttachTooltip"));
            ToolTipService.SetToolTip(ThinkingButton, Localization.T("AiThinkingTooltip"));
            ToolTipService.SetToolTip(RefreshBalanceButton, Localization.T("AiRefreshBalance"));
            HistoryTitleText.Text = Localization.T("AiHistoryTitle");
            EditHintText.Text = Localization.T("AiEditHint");
            EditCancelButton.Content = Localization.T("AiEditCancel");

            AiModeQaItem.Content = Localization.T("AiModeQa");
            AiModeAgentAskItem.Content = Localization.T("AiModeAgentAsk");
            AiModeAgentAutoItem.Content = Localization.T("AiModeAgentAuto");
            ToolTipService.SetToolTip(AiModeComboBox, Localization.T("AiModeTooltip"));
            ToolTipService.SetToolTip(AiConfigButton, Localization.T("AiConfigTooltip"));

            ApplyConfigLanguage();
            UpdateThinkingButtonText();

            RenderConversation();
        }

        /// <summary>设置里的模式字符串 → 枚举。</summary>
        private static AiChatMode ParseMode(string mode) => mode switch
        {
            "agentAsk" => AiChatMode.AgentAsk,
            "agentAuto" => AiChatMode.AgentAuto,
            _ => AiChatMode.Qa,
        };

        private void AiModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_modeInitialized)
            {
                return;
            }

            _aiMode = (AiChatMode)Math.Clamp(AiModeComboBox.SelectedIndex, 0, 2);
            AppSettings.AiMode = _aiMode switch
            {
                AiChatMode.AgentAsk => "agentAsk",
                AiChatMode.AgentAuto => "agentAuto",
                _ => "qa",
            };
            AppSettings.Save();
            ApplyThinkingPolicy();
            AppLog.Operation($"AI 对话模式：{AppSettings.AiMode}");
        }

        /// <summary>Agent 模式强制开启思考；问答模式恢复为可手动切换。</summary>
        private void ApplyThinkingPolicy()
        {
            bool agent = _aiMode != AiChatMode.Qa;
            if (agent)
            {
                ThinkingButton.IsChecked = true;
                ThinkingButton.IsEnabled = false;
                AppSettings.AiThinkingEnabled = true;
            }
            else
            {
                ThinkingButton.IsEnabled = true;
            }

            UpdateThinkingButtonText();
        }

        /// <summary>思考开关文案与外观：打开为蓝色「思考：开」，关闭为默认「思考：关」。</summary>
        private void UpdateThinkingButtonText()
        {
            bool enabled = ThinkingButton.IsChecked == true;
            ThinkingButton.Content = Localization.T(enabled ? "AiThinkingButtonOn" : "AiThinkingButtonOff");
            ThinkingButton.Style = (Style)Resources[enabled ? "ThinkingToggleOnStyle" : "ThinkingToggleOffStyle"];
        }

        private void ThinkingButton_Click(object sender, RoutedEventArgs e)
        {
            bool enabled = ThinkingButton.IsChecked == true;
            UpdateThinkingButtonText();

            if (enabled == AppSettings.AiThinkingEnabled)
            {
                return;
            }

            AppSettings.AiThinkingEnabled = enabled;
            AppSettings.Save();
            AppLog.Operation($"AI 思考控制：{(enabled ? "打开（high）" : "关闭（none）")}");
        }

        private void AiWordButton_Click(object sender, RoutedEventArgs e) => App.MainWindow?.ShowAiWordWindow();

        /// <summary>进入页面时刷新 DeepSeek 账户余额（未配置 Key 时不显示）。</summary>
        private async Task RefreshBalanceAsync()
        {
            if (_balanceRefreshing || !AiService.HasApiKey || !AiService.IsDeepSeekProvider)
            {
                UpdateBalanceText();
                return;
            }

            _balanceRefreshing = true;
            RefreshBalanceButton.IsEnabled = false;
            try
            {
                _aiBalance = await AiService.TryGetBalanceTextAsync();
            }
            finally
            {
                _balanceRefreshing = false;
                RefreshBalanceButton.IsEnabled = AiService.HasApiKey;
            }

            UpdateBalanceText();
        }

        private async void RefreshBalanceButton_Click(object sender, RoutedEventArgs e) =>
            await RefreshBalanceAsync();

        private void UpdateBalanceText()
        {
            // 余额与刷新按钮仅在 DeepSeek 官方地址下显示
            bool showBalance = AiService.HasApiKey && AiService.IsDeepSeekProvider;
            AiBalanceText.Text = showBalance
                ? string.Format(Localization.T("AiBalanceText"), _aiBalance ?? "--")
                : string.Empty;
            RefreshBalanceButton.Visibility = showBalance
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        // ------------------------------------------------------------------
        // 历史记录：配置里引用的 md 文件
        // ------------------------------------------------------------------

        private void HistoryFlyout_Opening(object sender, object e) => RefreshHistory();

        /// <summary>重建历史列表：一行一条，右侧带删除按钮。</summary>
        private void RefreshHistory()
        {
            HistoryListPanel.Children.Clear();

            IReadOnlyList<ChatHistoryEntry> entries = ChatHistoryService.List();
            foreach (ChatHistoryEntry entry in entries)
            {
                HistoryListPanel.Children.Add(CreateHistoryRow(entry));
            }

            HistoryEmptyText.Text = Localization.T("AiHistoryEmpty");
            HistoryEmptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private FrameworkElement CreateHistoryRow(ChatHistoryEntry entry)
        {
            var grid = new Grid { ColumnSpacing = 4 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // 左侧：点击即切换到该历史
            var open = new Button
            {
                Tag = entry.Path,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 6, 8, 6),
                MinWidth = 0,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
            };

            var title = new TextBlock
            {
                Text = entry.Title,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
            };

            // 当前正在查看的历史用强调色标出
            if (string.Equals(entry.Path, _historyPath, StringComparison.OrdinalIgnoreCase) &&
                Application.Current.Resources.TryGetValue("AccentTextFillColorPrimaryBrush", out object accent) &&
                accent is Brush accentBrush)
            {
                title.Foreground = accentBrush;
            }

            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(title);
            stack.Children.Add(new TextBlock
            {
                Text = entry.Time,
                FontSize = 12,
                Foreground = Application.Current.Resources.TryGetValue("TextFillColorSecondaryBrush", out object secondary)
                    ? secondary as Brush
                    : null,
            });

            open.Content = stack;
            open.Click += HistoryOpen_Click;
            Grid.SetColumn(open, 0);
            grid.Children.Add(open);

            // 右侧：删除该条历史
            var delete = new Button
            {
                Tag = entry.Path,
                Width = 28,
                Height = 28,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 12 },
            };
            ToolTipService.SetToolTip(delete, Localization.T("AiHistoryDelete"));
            delete.Click += HistoryDelete_Click;
            Grid.SetColumn(delete, 1);
            grid.Children.Add(delete);

            return grid;
        }

        private void HistoryOpen_Click(object sender, RoutedEventArgs e)
        {
            if (_qaBusy || sender is not FrameworkElement { Tag: string path })
            {
                return;
            }

            HistoryFlyout.Hide();
            LoadHistory(path);
        }

        private void HistoryDelete_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: string path })
            {
                return;
            }

            ChatHistoryService.Delete(path);

            // 删掉的正好是当前对话时，只解除关联，屏幕上内容保持不变
            if (string.Equals(path, _historyPath, StringComparison.OrdinalIgnoreCase))
            {
                _historyPath = string.Empty;
            }

            RefreshHistory();
        }

        /// <summary>把历史 md 文件读回当前对话，可继续追加提问。</summary>
        private void LoadHistory(string path)
        {
            List<ChatHistoryTurn> turns = ChatHistoryService.Load(path);
            if (turns.Count == 0)
            {
                return;
            }

            _streaming.Clear();
            _reasoning.Clear();
            _thinking = false;
            _statusHint = string.Empty;

            _qaTurns.Clear();
            ResetContextCompression();
            foreach (ChatHistoryTurn record in turns)
            {
                var turn = new ChatTurn(record.Role, record.Content, record.Reasoning)
                {
                    Notes = new List<string>(record.Notes),
                    Duration = TimeSpan.FromSeconds(record.DurationSeconds),
                    Steps = record.Steps.Select(step => new AgentStepSnapshot
                    {
                        Kind = step.Kind,
                        Header = step.Header,
                        Output = step.Output,
                        Success = step.Success,
                        Diff = step.Diff
                            .Select(line => new AiDiffLine(line.Text, line.Kind))
                            .ToArray(),
                    }).ToList(),
                };

                ApplyImagePlaceholders(turn);
                _qaTurns.Add(turn);
            }

            EndEdit(clearInput: true);
            _historyPath = path;

            // 切换到另一段历史时直接定位到底部并恢复跟随
            _followOutput = true;
            ScrollToBottomButton.Visibility = Visibility.Collapsed;

            RenderConversation();
            AppLog.Operation($"AI 问答：载入历史 {Path.GetFileName(path)}");
        }

        // ------------------------------------------------------------------
        // AI 问答
        // ------------------------------------------------------------------

        /// <summary>
        /// 输入框按键：Enter 发送，Ctrl / Shift+Enter 换行。
        /// 必须挂在 PreviewKeyDown：AcceptsReturn=True 的多行 TextBox 会在内部先处理 Enter
        /// （插入换行并把 KeyDown 标记为已处理），普通 KeyDown 收不到回车。
        /// </summary>
        private void QaInputBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Enter)
            {
                return;
            }

            // 输入框支持多行：Ctrl / Shift+Enter 换行，Enter 发送
            if (IsKeyDown(VirtualKey.Control) || IsKeyDown(VirtualKey.Shift))
            {
                e.Handled = true;
                InsertLineBreak();
                return;
            }

            e.Handled = true;
            _ = SendQaAsync();
        }

        /// <summary>输入框粘贴：文件 / 图片走附件，纯文本超过 4 行转为文本附件。</summary>
        private void QaInputBox_Paste(object sender, TextControlPasteEventArgs e)
        {
            e.Handled = true;
            _ = PasteWithTextLimitAsync();
        }

        /// <summary>在当前光标处插入换行（多行输入，替换选中内容）。</summary>
        private void InsertLineBreak()
        {
            string text = QaInputBox.Text ?? string.Empty;
            int start = Math.Clamp(QaInputBox.SelectionStart, 0, text.Length);
            int length = Math.Clamp(QaInputBox.SelectionLength, 0, text.Length - start);

            QaInputBox.Text = text.Remove(start, length).Insert(start, "\r");
            QaInputBox.SelectionStart = start + 1;
        }

        private static bool IsKeyDown(VirtualKey key)
        {
            return (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
                & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
        }

        private static bool ClipboardHasAttachments()
        {
            try
            {
                DataPackageView view = Clipboard.GetContent();
                return view.Contains(StandardDataFormats.StorageItems) || view.Contains(StandardDataFormats.Bitmap);
            }
            catch
            {
                return false;
            }
        }

        private void QaSendButton_Click(object sender, RoutedEventArgs e)
        {
            if (_qaBusy)
            {
                StopGeneration();
                return;
            }

            _ = SendQaAsync();
        }

        /// <summary>按当前状态切换发送 / 停止按钮的外观。</summary>
        private void UpdateSendButtonAppearance()
        {
            QaSendButton.Content = _qaBusy
                ? Localization.T("AiStopGeneration")
                : Localization.T("AiQaSend");
        }

        // ------------------------------------------------------------------
        // 附件（图片 / TXT / LOG）：选择、拖入、移除
        // ------------------------------------------------------------------

        // DeepSeek Files API 仅接受 JPEG / PNG / GIF / WebP 图片
        private static readonly string[] SupportedImageExtensions =
            { ".png", ".jpg", ".jpeg", ".gif", ".webp" };

        private static readonly string[] SupportedTextExtensions = { ".txt", ".log" };

        private static readonly string[] SupportedExtensions =
            { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".txt", ".log" };

        private const int MaxTextChars = 20000;
        private const int MaxAttachments = 6;

        private async void AttachButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                IReadOnlyList<StorageFile> files;

                // Windows 10 下 UWP 选择器在管理员运行时失效，改用 Win32 对话框
                if (NativeFileDialog.IsWindows10)
                {
                    nint owner = App.MainWindow is { } mainWindow
                        ? WinRT.Interop.WindowNative.GetWindowHandle(mainWindow)
                        : 0;

                    var picked = new List<StorageFile>();
                    foreach (string path in NativeFileDialog.OpenFiles(owner, multiSelect: true, SupportedExtensions))
                    {
                        if (await NativeFileDialog.ToStorageFileAsync(path, createIfMissing: false) is { } file)
                        {
                            picked.Add(file);
                        }
                    }

                    files = picked;
                }
                else
                {
                    var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                    if (App.MainWindow is { } window)
                    {
                        WinRT.Interop.InitializeWithWindow.Initialize(
                            picker,
                            WinRT.Interop.WindowNative.GetWindowHandle(window));
                    }

                    foreach (string extension in SupportedExtensions)
                    {
                        picker.FileTypeFilter.Add(extension);
                    }

                    files = await picker.PickMultipleFilesAsync();
                }

                foreach (StorageFile file in files)
                {
                    await AddAttachmentAsync(file);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("选择 AI 附件失败", ex);
            }
        }

        private void AttachmentRemove_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: AttachmentItem item })
            {
                Attachments.Remove(item);
            }

            AttachmentScroll.Visibility = Attachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>把粘贴生成的文本附件恢复成输入框文本。</summary>
        private void AttachmentRestoreText_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: AttachmentItem item } || !item.IsPastedText)
            {
                return;
            }

            Attachments.Remove(item);
            AttachmentScroll.Visibility = Attachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            InsertTextAtCaret(item.Text);
            AppLog.Operation("AI 问答：粘贴文本已恢复为输入框文本");
        }

        private void RootGrid_DragOver(object sender, DragEventArgs e)
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                return;
            }

            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = Localization.T("AiAttachTooltip");
            e.DragUIOverride.IsCaptionVisible = true;
            e.Handled = true;
        }

        private async void RootGrid_Drop(object sender, DragEventArgs e)
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                return;
            }

            try
            {
                IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
                foreach (IStorageItem item in items)
                {
                    if (item is StorageFile file)
                    {
                        await AddAttachmentAsync(file);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("拖入 AI 附件失败", ex);
            }
        }

        private async Task AddAttachmentAsync(StorageFile file)
        {
            await AddAttachmentAsync(file.Path, file.Name);
        }

        /// <summary>按路径添加附件（拖入、粘贴、选择都走这里）。</summary>
        private async Task AddAttachmentAsync(string path, string name)
        {
            string extension = Path.GetExtension(path).ToLowerInvariant();
            bool isImage = SupportedImageExtensions.Contains(extension);
            if (!isImage && !SupportedTextExtensions.Contains(extension))
            {
                return;
            }

            if (Attachments.Count >= MaxAttachments ||
                Attachments.Any(a => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            string text = string.Empty;
            if (!isImage)
            {
                try
                {
                    string raw = await File.ReadAllTextAsync(path);
                    text = raw.Length > MaxTextChars
                        ? raw[..MaxTextChars] + "\n…（内容过长，已截断）"
                        : raw;
                }
                catch (Exception ex)
                {
                    AppLog.Error($"读取附件失败：{path}", ex);
                    return;
                }
            }

            Attachments.Add(new AttachmentItem
            {
                Name = name,
                Path = path,
                IsImage = isImage,
                Text = text,
                Thumbnail = isImage ? await LoadThumbnailAsync(path) : null,
            });

            AttachmentScroll.Visibility = Visibility.Visible;
            AppLog.Operation($"AI 问答：添加附件 {name}");
        }

        /// <summary>读取图片缩略图：限制解码宽度，避免大图占用过多内存。</summary>
        private static async Task<ImageSource?> LoadThumbnailAsync(string path)
        {
            try
            {
                using IRandomAccessStream stream =
                    await FileRandomAccessStream.OpenAsync(path, FileAccessMode.Read);

                var bitmap = new BitmapImage
                {
                    DecodePixelWidth = 208,
                    DecodePixelType = DecodePixelType.Logical,
                };

                await bitmap.SetSourceAsync(stream);
                return bitmap;
            }
            catch (Exception ex)
            {
                AppLog.Error($"读取图片缩略图失败：{path}", ex);
                return null;
            }
        }

        // ------------------------------------------------------------------
        // 粘贴：以管理员运行时 Windows（UIPI）不允许从资源管理器拖入提权窗口，
        // 因此额外支持 Ctrl+V 粘贴文件与剪贴板图片。
        // ------------------------------------------------------------------

        private static bool IsPasteGesture(KeyRoutedEventArgs e) =>
            e.Key == VirtualKey.V && IsControlDown();

        private static bool IsControlDown()
        {
            return Microsoft.UI.Input.InputKeyboardSource
                .GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        }

        private void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            // 正在修改提问时按 Esc 退出修改
            if (e.Key == VirtualKey.Escape && _editingIndex >= 0)
            {
                e.Handled = true;
                EndEdit(clearInput: true);
                return;
            }

            // 输入框里的 Ctrl+V 交给文本框自己处理（粘贴文字），这里只处理页面其他位置的粘贴
            if (e.OriginalSource is TextBox || e.OriginalSource is RichEditBox)
            {
                return;
            }

            if (IsPasteGesture(e))
            {
                e.Handled = true;
                _ = PasteWithTextLimitAsync();
            }
        }

        /// <summary>
        /// 粘贴：文件 / 图片走附件；纯文本超过 4 行时转为文本附件，否则插入输入框。
        /// </summary>
        private async Task PasteWithTextLimitAsync()
        {
            if (ClipboardHasAttachments() && await PasteAttachmentsAsync())
            {
                return;
            }

            string text = string.Empty;
            try
            {
                DataPackageView view = Clipboard.GetContent();
                if (view.Contains(StandardDataFormats.Text))
                {
                    text = await view.GetTextAsync();
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("读取剪贴板文本失败", ex);
                return;
            }

            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            if (CountLines(text) > 4 && Attachments.Count < MaxAttachments)
            {
                AddPastedTextAttachment(text);
                return;
            }

            InsertTextAtCaret(text);
        }

        /// <summary>粘贴的多行文本转为文本附件（发送时与普通文本附件一致）。</summary>
        private void AddPastedTextAttachment(string text)
        {
            string content = text.Length > MaxTextChars
                ? text[..MaxTextChars] + "\n…（内容过长，已截断）"
                : text;

            Attachments.Add(new AttachmentItem
            {
                Name = Localization.T("AiPastedTextName"),
                IsPastedText = true,
                Text = content,
            });

            AttachmentScroll.Visibility = Visibility.Visible;
            AppLog.Operation($"AI 问答：粘贴文本转为附件（{text.Length} 字符，{CountLines(text)} 行）");
        }

        /// <summary>按逻辑行数统计（忽略结尾换行）。</summary>
        private static int CountLines(string text)
        {
            string normalized = text.Replace("\r\n", "\n").TrimEnd('\n');
            return normalized.Length == 0 ? 0 : normalized.Count(c => c == '\n') + 1;
        }

        /// <summary>在输入框当前光标处插入文本（替换选中内容）。</summary>
        private void InsertTextAtCaret(string text)
        {
            string current = QaInputBox.Text ?? string.Empty;
            int start = Math.Clamp(QaInputBox.SelectionStart, 0, current.Length);
            int length = Math.Clamp(QaInputBox.SelectionLength, 0, current.Length - start);

            QaInputBox.Text = current.Remove(start, length).Insert(start, text);
            QaInputBox.SelectionStart = start + text.Length;
            QaInputBox.Focus(FocusState.Programmatic);
        }

        /// <summary>把剪贴板里的文件 / 图片加为附件；没有可用的内容时返回 false。</summary>
        private async Task<bool> PasteAttachmentsAsync()
        {
            try
            {
                DataPackageView view = Clipboard.GetContent();

                if (view.Contains(StandardDataFormats.StorageItems))
                {
                    IReadOnlyList<IStorageItem> items = await view.GetStorageItemsAsync();
                    int before = Attachments.Count;
                    foreach (IStorageItem item in items)
                    {
                        if (item is StorageFile file)
                        {
                            await AddAttachmentAsync(file.Path, file.Name);
                        }
                    }

                    return Attachments.Count > before;
                }

                if (view.Contains(StandardDataFormats.Bitmap))
                {
                    RandomAccessStreamReference reference = await view.GetBitmapAsync();
                    using var stream = await reference.OpenReadAsync();
                    var reader = new DataReader(stream);
                    await reader.LoadAsync((uint)stream.Size);
                    byte[] png = new byte[stream.Size];
                    reader.ReadBytes(png);
                    reader.Dispose();

                    // 剪贴板位图落到临时目录，上传时按普通图片读取
                    string path = Path.Combine(
                        Path.GetTempPath(),
                        $"wpt-paste-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png");
                    await File.WriteAllBytesAsync(path, png);
                    await AddAttachmentAsync(path, Path.GetFileName(path));
                    return true;
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("粘贴 AI 附件失败", ex);
            }

            return false;
        }

        /// <summary>把附件内容拼进用户消息：文本文件带内容，图片由 Files API 单独上传并在正文里注明文件名。</summary>
        private string BuildOutgoingText(string input)
        {
            if (Attachments.Count == 0)
            {
                return input;
            }

            var builder = new StringBuilder();
            foreach (AttachmentItem item in Attachments)
            {
                if (item.IsImage)
                {
                    builder.AppendLine($"[图片附件：{item.Name}]");
                    continue;
                }

                builder.AppendLine($"[文件：{item.Name}]");
                builder.AppendLine("```");
                builder.AppendLine(item.Text);
                builder.AppendLine("```");
            }

            builder.AppendLine();
            builder.Append(input);
            return builder.ToString().TrimEnd();
        }

        private void ClearAttachments()
        {
            Attachments.Clear();
            AttachmentScroll.Visibility = Visibility.Collapsed;
        }

        private async Task SendQaAsync()
        {
            string text = QaInputBox.Text?.Trim() ?? string.Empty;
            if ((text.Length == 0 && Attachments.Count == 0) || _qaBusy)
            {
                return;
            }

            if (!AiService.HasApiKey)
            {
                // 未配置 Key：提示后自动打开本页右上角的 AI 配置（API KEY 输入）
                _qaTurns.Add(new ChatTurn("assistant", Localization.T("AiNoKey")));
                RenderConversation();
                DispatcherQueue.TryEnqueue(OpenAiConfig);
                return;
            }

            string outgoing = BuildOutgoingText(text);
            List<AttachmentItem> imageAttachments = Attachments.Where(a => a.IsImage).ToList();

            // 修改已发送的提问：丢弃这条及其之后的所有回答，按新内容重新提问
            if (_editingIndex >= 0 && _editingIndex < _qaTurns.Count)
            {
                _qaTurns.RemoveRange(_editingIndex, _qaTurns.Count - _editingIndex);
                ResetContextCompression();
            }

            EndEdit(clearInput: true);

            // 图片单独留一份给气泡显示：原文（含 [图片附件：…] 占位行）仍照旧发给模型
            var userTurn = new ChatTurn("user", outgoing)
            {
                Attachments = Attachments.Select(CloneAttachment).ToList(),
                Images = imageAttachments
                    .Select(image => new AttachmentItem
                    {
                        Name = image.Name,
                        Path = image.Path,
                        IsImage = true,
                        Thumbnail = image.Thumbnail,
                        Removable = false,
                    })
                    .ToList(),
            };
            ApplyImagePlaceholders(userTurn);
            _qaTurns.Add(userTurn);

            // 首条消息时新建历史文件，之后每条都写回同一个文件
            if (string.IsNullOrEmpty(_historyPath))
            {
                string title = text.Length > 0
                    ? text
                    : (imageAttachments.Count > 0 ? imageAttachments[0].Name : Localization.T("AiQaTitleFallback"));
                _historyPath = ChatHistoryService.Begin(title);
            }

            ClearAttachments();
            SaveHistory();
            await RequestAnswerAsync(imageAttachments);
        }

        private void ResetContextCompression()
        {
            _contextSummary = string.Empty;
            _contextCompressedTurns = 0;
        }

        /// <summary>超过配置的上下文上限时，把较早的对话交给模型压缩成一段摘要。</summary>
        private async Task CompressContextIfNeededAsync(CancellationToken cancellationToken)
        {
            int limit = AppSettings.AiContextLimit;
            if (limit <= 0)
            {
                return;
            }

            _contextCompressedTurns = Math.Min(_contextCompressedTurns, _qaTurns.Count);
            long chars = _contextSummary.Length;
            for (int index = _contextCompressedTurns; index < _qaTurns.Count; index++)
            {
                chars += _qaTurns[index].Content.Length;
            }

            // 粗略估算：1 token ≈ 1.5 个字符（中英混合），超过上限才压缩
            long estimatedTokens = (long)(chars / 1.5);
            if (estimatedTokens <= limit)
            {
                return;
            }

            // 至少保留最近一轮问答不压缩
            int keep = Math.Min(2, _qaTurns.Count - _contextCompressedTurns);
            int end = _qaTurns.Count - keep;
            if (end <= _contextCompressedTurns)
            {
                return;
            }

            var builder = new StringBuilder();
            if (_contextSummary.Length > 0)
            {
                builder.AppendLine("[已有摘要]").AppendLine(_contextSummary);
            }

            for (int index = _contextCompressedTurns; index < end; index++)
            {
                builder.AppendLine(_qaTurns[index].Role + "：" + _qaTurns[index].Content);
            }

            _statusHint = Localization.T("AiCompressingContext");
            UpdateStreamBubble();

            try
            {
                string summary = await AiService.SummarizeAsync(builder.ToString(), cancellationToken);
                if (summary.Length > 0)
                {
                    _contextSummary = summary;
                    _contextCompressedTurns = end;
                    AppLog.Operation($"AI 上下文：已压缩 {end} 轮对话");
                }
            }
            catch (OperationCanceledException)
            {
                // 用户停止：跳过压缩，后续请求会正常进入取消流程
            }
            catch (Exception ex)
            {
                AppLog.Error("AI 上下文压缩失败", ex);
            }

            _statusHint = string.Empty;
        }

        /// <summary>把当前整段对话写回历史 md（修改提问 / 重新生成后内容才与界面一致）。</summary>
        private void SaveHistory()
        {
            ChatHistoryService.Save(
                _historyPath,
                _qaTurns.Select(ToHistoryRecord).ToList());
        }

        /// <summary>把一条会话记录转换为可持久化的历史记录。</summary>
        private static ChatHistoryTurn ToHistoryRecord(ChatTurn turn) => new()
        {
            Role = turn.Role,
            Content = turn.Content,
            Reasoning = turn.Reasoning,
            Notes = new List<string>(turn.Notes),
            DurationSeconds = turn.Duration.TotalSeconds,
            Steps = turn.Steps.Select(step => new ChatHistoryStep
            {
                Kind = step.Kind,
                Header = step.Header,
                Output = step.Output,
                Success = step.Success,
                Diff = step.Diff
                    .Select(line => new ChatHistoryDiff { Text = line.Text, Kind = line.Kind })
                    .ToList(),
            }).ToList(),
        };

        /// <summary>Agent 每执行一步就把当前进度（含进行中的回答）写入 JSON 历史。</summary>
        private void SaveProgress()
        {
            if (string.IsNullOrEmpty(_historyPath))
            {
                return;
            }

            var turns = new List<ChatHistoryTurn>(_qaTurns.Count + 1);
            turns.AddRange(_qaTurns.Select(ToHistoryRecord));
            turns.Add(new ChatHistoryTurn
            {
                Role = "assistant",
                Content = _streaming.ToString(),
                Reasoning = _reasoning.ToString(),
                Notes = new List<string>(_agentNotes),
                DurationSeconds = (DateTime.UtcNow - _taskStartedAt).TotalSeconds,
                Steps = SnapshotAgentSteps().Select(step => new ChatHistoryStep
                {
                    Kind = step.Kind,
                    Header = step.Header,
                    Output = step.Output,
                    Success = step.Success,
                    Diff = step.Diff
                        .Select(line => new ChatHistoryDiff { Text = line.Text, Kind = line.Kind })
                        .ToList(),
                }).ToList(),
            });

            ChatHistoryService.Save(_historyPath, turns);
        }

        /// <summary>发起一轮请求：发送与重新生成共用（调用前 _qaTurns 的最后一条必须是用户提问）。</summary>
        private async Task RequestAnswerAsync(List<AttachmentItem> imageAttachments)
        {
            _qaBusy = true;
            UpdateSendButtonAppearance();

            _generationCts?.Dispose();
            _generationCts = new CancellationTokenSource();
            CancellationToken generationToken = _generationCts.Token;

            _streaming.Clear();
            _reasoning.Clear();
            _thinking = true;
            _statusHint = Localization.T("AiQaThinking");

            // 新一轮回答：清空上一轮的步骤数据
            lock (_agentRecordsLock)
            {
                _agentRecords.Clear();
            }

            _agentStepSequence = 0;
            RenderConversation();

            // 上下文超过上限时，先把较早的对话压缩成摘要
            await CompressContextIfNeededAsync(generationToken);

            // 发给模型的只包含角色与内容（被摘要覆盖的旧轮次不再重复发送）
            var payload = new List<(string Role, string Content)>(_qaTurns.Count + 1);
            if (_contextSummary.Length > 0)
            {
                payload.Add(("user", "[此前对话摘要]\n" + _contextSummary));
            }

            int payloadStart = Math.Min(_contextCompressedTurns, _qaTurns.Count);
            for (int index = payloadStart; index < _qaTurns.Count; index++)
            {
                payload.Add((_qaTurns[index].Role, _qaTurns[index].Content));
            }

            try
            {
                // 图片先上传到 DeepSeek Files API，再在对话中用 file_id 引用
                var imageFileIds = new List<string>();
                foreach (AttachmentItem image in imageAttachments)
                {
                    _statusHint = string.Format(Localization.T("AiUploadingImage"), image.Name);
                    UpdateStreamBubble();
                    imageFileIds.Add(await AiService.UploadImageAsync(image.Path, image.Name));

                    // 粘贴产生的临时图片不再删除：修改该消息时需要重新上传同一文件
                }

                _statusHint = Localization.T("AiQaThinking");
                UpdateStreamBubble();

                // Agent 模式：把步骤 / 审批 / 停止按钮回调交给服务层
                AiAgentCallbacks? agentCallbacks = _aiMode == AiChatMode.Qa
                    ? null
                    : new AiAgentCallbacks
                    {
                        Mode = _aiMode,
                        ConfirmAsync = ConfirmAgentActionAsync,
                        StepStarted = OnAgentStepStarted,
                        StepOutput = OnAgentStepOutput,
                        StepDiff = OnAgentStepDiff,
                        StepStopHandler = OnAgentStepStopHandler,
                        StepFinished = OnAgentStepFinished,
                        ShowUser = OnAgentShowUser,
                        EnsureDriverAsync = EnsureDriverReadyAsync,
                    };

                _taskStartedAt = DateTime.UtcNow;
                _agentNotes.Clear();

                AiChatResult result = await AiService.AskAsync(
                    payload,
                    imageFileIds,
                    delta =>
                    {
                        // 回答正文开始输出：思考阶段结束，思考块自动折叠
                        _thinking = false;
                        if (_statusHint == Localization.T("AiQaThinking"))
                        {
                            _statusHint = string.Empty;
                        }

                        _streaming.Append(delta);
                        QueueStreamUpdate();
                    },
                    reasoning =>
                    {
                        _statusHint = string.Empty;
                        _thinking = true;
                        _reasoning.Append(reasoning);
                        QueueStreamUpdate();
                    },
                    message =>
                    {
                        // 联网搜索 / 抓取时在对话区显示一行小字提示
                        _statusHint = message;
                        QueueStreamUpdate();
                    },
                    agentCallbacks,
                    generationToken);

                string finalAnswer = result.Text.Length == 0 ? Localization.T("AiBadResponse") : result.Text;
                _qaTurns.Add(new ChatTurn("assistant", finalAnswer, _reasoning.ToString())
                {
                    Stats = result,
                    Steps = SnapshotAgentSteps(),
                    Notes = new List<string>(_agentNotes),
                    Duration = DateTime.UtcNow - _taskStartedAt,
                });
                SaveHistory();
            }
            catch (OperationCanceledException) when (generationToken.IsCancellationRequested)
            {
                // 用户点击停止：保留已经生成的内容，并附加“已停止”提示
                string partial = _streaming.ToString();
                string stopped = partial.Length > 0
                    ? partial + "\n\n" + Localization.T("AiStopped")
                    : Localization.T("AiStopped");
                _qaTurns.Add(new ChatTurn("assistant", stopped, _reasoning.ToString())
                {
                    Steps = SnapshotAgentSteps(),
                    Notes = new List<string>(_agentNotes),
                    Duration = DateTime.UtcNow - _taskStartedAt,
                    NeedsRetry = _aiMode != AiChatMode.Qa,
                });
                SaveHistory();
                AppLog.Operation("AI 回答已停止");
            }
            catch (Exception ex)
            {
                AppLog.Error("AI 问答失败", ex);
                _qaTurns.Add(new ChatTurn("assistant", string.Format(Localization.T("AiQaFailed"), ex.Message))
                {
                    Steps = SnapshotAgentSteps(),
                    Notes = new List<string>(_agentNotes),
                    Duration = DateTime.UtcNow - _taskStartedAt,
                    NeedsRetry = _aiMode != AiChatMode.Qa,
                });
            }
            finally
            {
                StopTaskTimer();
                _streaming.Clear();
                _reasoning.Clear();
                _thinking = false;
                _statusHint = string.Empty;
                _qaBusy = false;
                QaSendButton.IsEnabled = true;
                UpdateSendButtonAppearance();
                _generationCts?.Dispose();
                _generationCts = null;
                RenderConversation();

                // 每次任务结束后自动刷新余额（成功、失败、停止都会刷新）
                _ = RefreshBalanceAsync();
            }
        }

        /// <summary>停止正在生成的回答；按钮点击与重新生成前的取消都走这里。</summary>
        private void StopGeneration()
        {
            if (!_qaBusy || _generationCts is null)
            {
                return;
            }

            // 停止后立刻禁用按钮，避免重复取消
            QaSendButton.IsEnabled = false;
            _statusHint = Localization.T("AiStopping");
            QueueStreamUpdate();
            _generationCts.Cancel();
        }

        /// <summary>点击「重新生成」：丢掉最后一条回答，按同样的上下文再请求一次。</summary>
        private async void Regenerate_Click(object sender, RoutedEventArgs e)
        {
            if (_qaBusy || sender is not FrameworkElement { Tag: int index })
            {
                return;
            }

            if (index != _qaTurns.Count - 1 || _qaTurns[index].Role != "assistant")
            {
                return;
            }

            _qaTurns.RemoveAt(index);
            SaveHistory();
            await RequestAnswerAsync(new List<AttachmentItem>());
        }

        /// <summary>
        /// 「重试」：请求失败 / 手动打断导致任务终止且未调用 finish_task 时，
        /// 直接丢掉这条失败回答，按原来的用户提问重新请求一次，不额外追加提示内容。
        /// </summary>
        private async void RetryTask_Click(object sender, RoutedEventArgs e)
        {
            if (_qaBusy || _aiMode == AiChatMode.Qa || sender is not FrameworkElement { Tag: int index })
            {
                return;
            }

            // 只能重试最后一轮，避免破坏后续已完成的对话
            if (index != _qaTurns.Count - 1 || index <= 0)
            {
                return;
            }

            ChatTurn failed = _qaTurns[index];
            ChatTurn userTurn = _qaTurns[index - 1];
            if (failed.Role != "assistant" || !failed.NeedsRetry ||
                userTurn.Role != "user")
            {
                return;
            }

            // 去掉失败的助手回答，最后一条仍是原来的用户提问，直接重新请求
            _qaTurns.RemoveAt(index);
            SaveHistory();
            RenderConversation();

            List<AttachmentItem> images = userTurn.Attachments
                .Where(attachment => attachment.IsImage)
                .ToList();
            await RequestAnswerAsync(images);
        }

        /// <summary>回答下方的统计行：平均输出速度、输出 token 数；最后一轮附带「重新生成」。</summary>
        private FrameworkElement CreateStatsRow(AiChatResult stats, bool isLast)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Margin = new Thickness(0, 2, 0, 0),
            };

            row.Children.Add(new TextBlock
            {
                Text = string.Format(
                    Localization.T("AiStatsLine"),
                    stats.TokensPerSecond.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture),
                    stats.CompletionTokens),
                Style = (Style)Resources["AiHintTextStyle"],
                VerticalAlignment = VerticalAlignment.Center,
            });

            row.Children.Add(new TextBlock
            {
                Text = string.Format(
                    Localization.T("AiCostText"),
                    stats.EstimatedCostCny.ToString(
                        "0.000000",
                        System.Globalization.CultureInfo.CurrentCulture)),
                Style = (Style)Resources["AiHintTextStyle"],
                VerticalAlignment = VerticalAlignment.Center,
            });

            if (!isLast)
            {
                return row;
            }

            var regenerate = new Button
            {
                Tag = _qaTurns.Count - 1,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(8, 2, 8, 2),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE72C", FontSize = 12 },
                        new TextBlock { Text = Localization.T("AiRegenerate"), FontSize = 12 },
                    },
                },
            };
            regenerate.Click += Regenerate_Click;
            row.Children.Add(regenerate);

            return row;
        }

        /// <summary>点击自己的提问：放回输入框，发送后从这条重新回答。</summary>
        private void UserBubble_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (_qaBusy || sender is not FrameworkElement { Tag: int index })
            {
                return;
            }

            if (index < 0 || index >= _qaTurns.Count || _qaTurns[index].Role != "user")
            {
                return;
            }

            _editingIndex = index;
            QaInputBox.Text = _qaTurns[index].DisplayContent;
            RestoreAttachments(_qaTurns[index].Attachments);
            EditHintPanel.Visibility = Visibility.Visible;
            QaInputBox.Focus(FocusState.Programmatic);
            e.Handled = true;
        }

        /// <summary>发送 / 恢复附件时使用的一份独立副本（缩略图共用，避免重复解码）。</summary>
        private static AttachmentItem CloneAttachment(AttachmentItem item) => new()
        {
            Name = item.Name,
            Path = item.Path,
            IsImage = item.IsImage,
            Text = item.Text,
            Thumbnail = item.Thumbnail,
        };

        /// <summary>进入修改状态时把原消息里的附件恢复为输入栏卡片。</summary>
        private void RestoreAttachments(List<AttachmentItem> attachments)
        {
            ClearAttachments();

            foreach (AttachmentItem attachment in attachments)
            {
                if (attachment.IsImage)
                {
                    // 图片文件已被清理时无法重新上传，跳过
                    if (string.IsNullOrEmpty(attachment.Path) || !File.Exists(attachment.Path))
                    {
                        continue;
                    }
                }
                else if (attachment.Text.Length == 0)
                {
                    continue;
                }

                Attachments.Add(CloneAttachment(attachment));
            }

            if (Attachments.Count > 0)
            {
                AttachmentScroll.Visibility = Visibility.Visible;
            }
        }

        private void EditCancelButton_Click(object sender, RoutedEventArgs e) => EndEdit(clearInput: true);

        /// <summary>退出「修改提问」状态。</summary>
        private void EndEdit(bool clearInput)
        {
            _editingIndex = -1;
            EditHintPanel.Visibility = Visibility.Collapsed;

            if (clearInput)
            {
                QaInputBox.Text = string.Empty;
            }
        }

        /// <summary>
        /// 每个流式片段（token）到达后立即排队刷新；同一时刻只排一个，
        /// UI 线程处理完立刻再取最新内容，既不丢 token 也不会堆积回调。
        /// </summary>
        private void QueueStreamUpdate()
        {
            if (!_qaBusy || _streamUpdateQueued)
            {
                return;
            }

            _streamUpdateQueued = true;
            DispatcherQueue.TryEnqueue(() =>
            {
                _streamUpdateQueued = false;
                UpdateStreamBubble();
            });
        }

        /// <summary>重建整段对话（历史消息 + 正在流式输出的这一轮）。</summary>
        private void RenderConversation()
        {
            _streamBubble = null;
            _streamContent = null;
            _streamExpand = null;
            _streamThinkText = null;
            _streamThoughtPanel = null;
            _streamThoughtLive = null;
            _thoughtProcessedChars = 0;
            _streamHint = null;
            _streamStepsPanel = null;
            _streamTraceExpander = null;
            _streamNotesPanel = null;
            _agentSteps.Clear();

            MessagePanel.Children.Clear();

            bool dark = ActualTheme == ElementTheme.Dark;

            for (int turnIndex = 0; turnIndex < _qaTurns.Count; turnIndex++)
            {
                ChatTurn turn = _qaTurns[turnIndex];
                bool isUser = turn.Role == "user";
                var bubble = new Border
                {
                    Style = (Style)Resources[isUser ? "AiUserBubbleStyle" : "AiAssistantBubbleStyle"],
                };

                if (isUser)
                {
                    // 点自己的提问即可修改，发送后从这条重新回答
                    bubble.Tag = MessagePanel.Children.Count;
                    bubble.Tapped += UserBubble_Tapped;
                    ToolTipService.SetToolTip(bubble, Localization.T("AiEditTooltip"));
                }

                var stack = new StackPanel { Spacing = 6 };

                bool groupedTrace = !isUser
                    && _aiMode != AiChatMode.Qa
                    && (!string.IsNullOrEmpty(turn.Reasoning) || turn.Steps.Count > 0);

                if (groupedTrace)
                {
                    // 结束后把思考与工具调用收进同一个折叠框
                    var trace = new StackPanel();
                    if (!string.IsNullOrWhiteSpace(turn.Reasoning))
                    {
                        trace.Children.Add(CreateThoughtItem(turn.Reasoning.Trim()).Root);
                    }

                    foreach (AgentStepSnapshot step in turn.Steps)
                    {
                        trace.Children.Add(CreateAgentStepExpander(step));
                    }

                    stack.Children.Add(new Expander
                    {
                        Header = string.Format(
                            Localization.T("AiTaskCompletedHeader"),
                            FormatDuration(turn.Duration)),
                        IsExpanded = false,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Content = trace,
                    });
                }
                else if (!string.IsNullOrEmpty(turn.Reasoning))
                {
                    stack.Children.Add(new Expander
                    {
                        Header = Localization.T("AiThinkingDone"),
                        IsExpanded = false,
                        Content = new TextBlock
                        {
                            Text = turn.Reasoning,
                            Style = (Style)Resources["AiThinkTextStyle"],
                        },
                    });
                }

                // show_user 的关键进度：始终展示，不随思考 / 工具折叠
                if (!isUser)
                {
                    foreach (string note in turn.Notes)
                    {
                        stack.Children.Add(new TextBlock
                        {
                            Text = note,
                            FontSize = 13,
                            TextWrapping = TextWrapping.Wrap,
                            IsTextSelectionEnabled = true,
                        });
                    }
                }

                // 用户消息里的图片用卡片显示，不再显示 [图片附件：…] 文字行
                if (isUser && turn.Images.Count > 0)
                {
                    stack.Children.Add(CreateTurnImageRow(turn.Images));
                }

                var contentPanel = new StackPanel { Spacing = 4 };
                string displayText = isUser ? turn.DisplayContent : turn.Content;
                if (displayText.Length > 0)
                {
                    MarkdownRenderer.Render(displayText, contentPanel, dark, renderMath: true);
                }

                stack.Children.Add(contentPanel);

                // 统计信息 + 重新生成（只有本次会话生成的回答才有统计）
                if (!isUser && turn.Stats is { } stats && stats.CompletionTokens > 0)
                {
                    stack.Children.Add(CreateStatsRow(
                        stats,
                        isLast: turnIndex == _qaTurns.Count - 1));
                }

                // Agent 任务未调用 finish_task 或异常结束：提供「重试」，从最后一步之后继续
                if (!isUser && turn.NeedsRetry)
                {
                    var retryButton = new Button
                    {
                        Content = Localization.T("AiRetryTask"),
                        Tag = turnIndex,
                        MinWidth = 0,
                        Padding = new Thickness(12, 2, 12, 2),
                        HorizontalAlignment = HorizontalAlignment.Left,
                    };
                    ToolTipService.SetToolTip(retryButton, Localization.T("AiRetryTaskTooltip"));
                    retryButton.Click += RetryTask_Click;
                    stack.Children.Add(retryButton);
                }

                bubble.Child = stack;
                MessagePanel.Children.Add(bubble);
            }

            if (_qaBusy)
            {
                UpdateStreamBubble();
                return;
            }

            if (_qaTurns.Count == 0)
            {
                MessagePanel.Children.Add(new TextBlock
                {
                    Text = Localization.T("AiQaEmpty"),
                    Style = (Style)Resources["AiHintTextStyle"],
                    Margin = new Thickness(8),
                });
            }

            ScrollToBottom();
        }

        /// <summary>用户消息里图片占位行的前缀（发送给模型时用于说明附图）。</summary>
        private const string ImagePlaceholderPrefix = "[图片附件：";

        /// <summary>
        /// 把用户消息里的「[图片附件：名称]」占位行从显示文本中移除，并还原成图片卡片。
        /// 发给模型的 Content 保持不变。
        /// </summary>
        private static void ApplyImagePlaceholders(ChatTurn turn)
        {
            if (turn.Role != "user" ||
                turn.Content.IndexOf(ImagePlaceholderPrefix, StringComparison.Ordinal) < 0)
            {
                return;
            }

            var kept = new List<string>();
            var imageNames = new List<string>();
            foreach (string line in turn.Content.Replace("\r\n", "\n").Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith(ImagePlaceholderPrefix, StringComparison.Ordinal) &&
                    trimmed.EndsWith(']'))
                {
                    string name = trimmed[ImagePlaceholderPrefix.Length..^1].Trim();
                    if (name.Length > 0)
                    {
                        imageNames.Add(name);
                    }

                    continue;
                }

                kept.Add(line);
            }

            // 当前会话的图片已按同样顺序带在 turn.Images 里，只补历史记录缺的名额
            for (int index = turn.Images.Count; index < imageNames.Count; index++)
            {
                // 从历史记录还原时没有原图文件，只保留名称，卡片用图标占位
                turn.Images.Add(new AttachmentItem
                {
                    Name = imageNames[index],
                    IsImage = true,
                    Removable = false,
                });
            }

            turn.DisplayContent = string.Join("\n", kept).Trim();
        }

        /// <summary>用户气泡里的图片卡片（缩略图在上、名称在下），复用输入栏的卡片模板。</summary>
        private FrameworkElement CreateTurnImageRow(List<AttachmentItem> images)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
            };

            var template = (DataTemplate)Resources["AiAttachmentCardTemplate"];
            foreach (AttachmentItem image in images)
            {
                row.Children.Add(new ContentControl
                {
                    Content = image,
                    ContentTemplate = template,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                });
            }

            return row;
        }

        // ------------------------------------------------------------------
        // Agent 步骤 UI
        // ------------------------------------------------------------------

        /// <summary>步骤开始：创建展开的折叠块，首行显示本次操作目标。</summary>
        private void OnAgentStepStarted(string id, string kind, string header)
        {
            int sequence;
            lock (_agentRecordsLock)
            {
                if (_agentRecords.Any(record => record.Id == id))
                {
                    return;
                }

                sequence = _agentStepSequence++;
                _agentRecords.Add(new AgentStepRecord
                {
                    Id = id,
                    Sequence = sequence,
                    Kind = kind,
                    Header = header,
                });
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_qaBusy || _agentSteps.ContainsKey(id))
                {
                    return;
                }

                _statusHint = string.Empty;
                UpdateStreamBubble();
                if (_streamStepsPanel is null)
                {
                    return;
                }

                // 封存之前的思考，后续思考会排在命令下方
                SealThoughtLine();

                // 折叠标题：> 执行命令 XXX（命令压成一行，超出省略）
                var headerText = new TextBlock
                {
                    Text = Localization.T("AiCommandCollapsed") + ToSingleLine(header),
                    FontSize = 12,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                var stopButton = new Button
                {
                    Content = Localization.T("AiAgentStop"),
                    MinWidth = 0,
                    MinHeight = 0,
                    Padding = new Thickness(8, 2, 8, 2),
                    FontSize = 11,
                    Visibility = kind == "command" ? Visibility.Visible : Visibility.Collapsed,
                };
                ToolTipService.SetToolTip(stopButton, Localization.T("AiAgentStopTooltip"));

                var headerRow = new Grid();
                headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                headerRow.Children.Add(headerText);
                Grid.SetColumn(stopButton, 1);
                headerRow.Children.Add(stopButton);

                // 展开后的复合控件：第一行是完整多行命令 + 复制按钮，底部是结果文本框
                var commandBox = new TextBox
                {
                    Text = header,
                    IsReadOnly = true,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12,
                    MinHeight = 40,
                    MaxHeight = 160,
                };
                ScrollViewer.SetVerticalScrollBarVisibility(commandBox, ScrollBarVisibility.Auto);

                var copyButton = new Button
                {
                    Content = new FontIcon { Glyph = "\uE8C8", FontSize = 12 },
                    MinWidth = 0,
                    MinHeight = 0,
                    Padding = new Thickness(8, 6, 8, 6),
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Top,
                };
                ToolTipService.SetToolTip(copyButton, Localization.T("AiCopyCommand"));
                copyButton.Click += (_, _) => CopyText(header);

                var commandRow = new Grid { ColumnSpacing = 6 };
                commandRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                commandRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                commandRow.Children.Add(commandBox);
                Grid.SetColumn(copyButton, 1);
                commandRow.Children.Add(copyButton);

                var output = new TextBox
                {
                    IsReadOnly = true,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12,
                    MinHeight = 40,
                    MaxHeight = 200,
                    Margin = new Thickness(0, 6, 0, 0),
                    Visibility = Visibility.Collapsed,
                };
                ScrollViewer.SetVerticalScrollBarVisibility(output, ScrollBarVisibility.Auto);

                // 步骤进行中自动展开，完成后在 StepFinished 里自动闭合
                var content = new StackPanel { Visibility = Visibility.Visible };
                content.Children.Add(commandRow);
                content.Children.Add(output);

                headerText.Tapped += (_, args) =>
                {
                    content.Visibility = content.Visibility == Visibility.Visible
                        ? Visibility.Collapsed
                        : Visibility.Visible;
                    args.Handled = true;
                };

                var whole = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
                whole.Children.Add(headerRow);
                whole.Children.Add(content);

                var step = new AgentStepUi
                {
                    BaseHeader = header,
                    Kind = kind,
                    Sequence = sequence,
                    Header = headerText,
                    Output = output,
                    Content = content,
                    StopButton = stopButton,
                };

                stopButton.Click += (_, _) =>
                {
                    stopButton.IsEnabled = false;
                    step.StopAction?.Invoke();
                };

                _agentSteps[id] = step;
                _streamStepsPanel.Children.Add(whole);
                SaveProgress();
                ScrollToBottom();
            });
        }

        /// <summary>命令 / 文件内容的实时输出。</summary>
        private void OnAgentStepOutput(string id, string chunk)
        {
            lock (_agentRecordsLock)
            {
                AgentStepRecord? record = _agentRecords.FirstOrDefault(item => item.Id == id);
                if (record is not null && record.Buffer.Length < 100000)
                {
                    record.Buffer.Append(chunk);
                }
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_agentSteps.TryGetValue(id, out AgentStepUi? step))
                {
                    return;
                }

                if (step.Buffer.Length < 100000)
                {
                    step.Buffer.Append(chunk);
                }

                step.Output.Text = step.Buffer.ToString();
                step.Output.Visibility = Visibility.Visible;
                ScrollToBottom();
            });
        }

        /// <summary>写文件 Diff：新增行绿色背景、删除行红色背景。</summary>
        private void OnAgentStepDiff(string id, IReadOnlyList<AiDiffLine> diff)
        {
            lock (_agentRecordsLock)
            {
                AgentStepRecord? record = _agentRecords.FirstOrDefault(item => item.Id == id);
                if (record is not null)
                {
                    record.Diff = diff;
                }
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_agentSteps.TryGetValue(id, out AgentStepUi? step))
                {
                    return;
                }

                step.Diff = diff;
                step.Content.Children.Add(CreateDiffView(diff));
                ScrollToBottom();
            });
        }

        /// <summary>show_user：在思考 / 工具折叠区之外持续显示的关键进度。</summary>
        private void OnAgentShowUser(string message)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _agentNotes.Add(message);
                SaveProgress();
                if (_streamNotesPanel is not null)
                {
                    _streamNotesPanel.Children.Add(new TextBlock
                    {
                        Text = message,
                        FontSize = 13,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true,
                    });
                }

                ScrollToBottom();
            });
        }

        private void StartTaskTimer()
        {
            if (_taskTimer is not null)
            {
                return;
            }

            _taskTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _taskTimer.Tick += (_, _) =>
            {
                if (_streamTraceExpander is not null && _qaBusy)
                {
                    _streamTraceExpander.Header = string.Format(
                        Localization.T("AiTaskRunningHeader"),
                        FormatDuration(DateTime.UtcNow - _taskStartedAt));
                }
            };
            _taskTimer.Start();
        }

        private void StopTaskTimer()
        {
            _taskTimer?.Stop();
            _taskTimer = null;
        }

        /// <summary>用时格式：(h):m:s。</summary>
        private static string FormatDuration(TimeSpan duration)
        {
            if (duration < TimeSpan.Zero)
            {
                duration = TimeSpan.Zero;
            }

            return $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}";
        }

        /// <summary>把停止按钮接到正在执行的命令上。</summary>
        private void OnAgentStepStopHandler(string id, Action stop)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_agentSteps.TryGetValue(id, out AgentStepUi? step))
                {
                    step.StopAction = stop;
                }
            });
        }

        /// <summary>步骤完成：自动收起，并在标题前标记成功 / 失败。</summary>
        private void OnAgentStepFinished(string id, bool success)
        {
            lock (_agentRecordsLock)
            {
                AgentStepRecord? record = _agentRecords.FirstOrDefault(item => item.Id == id);
                if (record is not null)
                {
                    record.Success = success;
                }
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_agentSteps.TryGetValue(id, out AgentStepUi? step))
                {
                    return;
                }

                step.StopButton.Visibility = Visibility.Collapsed;
                step.Header.Text = Localization.T("AiCommandCollapsed")
                    + ToSingleLine(step.BaseHeader);

                // 步骤完成：自动闭合展开区域
                step.Content.Visibility = Visibility.Collapsed;
                SaveProgress();
                step.Header.Opacity = success ? 1.0 : 0.7;
                step.Success = success;
                ScrollToBottom();
            });
        }

        /// <summary>Diff 视图：新增行绿色背景、删除行红色背景，可横向滚动。</summary>
        private static FrameworkElement CreateDiffView(IReadOnlyList<AiDiffLine> diff)
        {
            var panel = new StackPanel();
            foreach (AiDiffLine line in diff)
            {
                var text = new TextBlock
                {
                    Text = line.Kind switch
                    {
                        1 => "+ " + line.Text,
                        -1 => "- " + line.Text,
                        _ => "  " + line.Text,
                    },
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12,
                    TextWrapping = TextWrapping.NoWrap,
                };

                var row = new Border
                {
                    Padding = new Thickness(6, 1, 6, 1),
                    Child = text,
                };

                if (line.Kind > 0)
                {
                    row.Background = new SolidColorBrush(Color.FromArgb(0x40, 0x2E, 0xA0, 0x43));
                }
                else if (line.Kind < 0)
                {
                    row.Background = new SolidColorBrush(Color.FromArgb(0x40, 0xD1, 0x34, 0x38));
                }

                panel.Children.Add(row);
            }

            return new ScrollViewer
            {
                MaxHeight = 280,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = panel,
            };
        }

        /// <summary>把本次回答的步骤复制成快照，回答结束后仍能显示（默认收起）。</summary>
        private List<AgentStepSnapshot> SnapshotAgentSteps()
        {
            lock (_agentRecordsLock)
            {
                return _agentRecords
                    .OrderBy(record => record.Sequence)
                    .Select(record => new AgentStepSnapshot
                    {
                        Kind = record.Kind,
                        Header = record.Header,
                        Output = record.Buffer.ToString(),
                        Diff = record.Diff,
                        Success = record.Success,
                    })
                    .ToList();
            }
        }

        /// <summary>重绘对话时生成可折叠的命令卡片：标题单行，展开为命令 + 复制 + 结果。</summary>
        private static FrameworkElement CreateAgentStepExpander(AgentStepSnapshot step)
        {
            var headerText = new TextBlock
            {
                Text = Localization.T("AiCommandCollapsed") + ToSingleLine(step.Header),
                FontSize = 12,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Opacity = step.Success ? 1.0 : 0.7,
            };

            var commandBox = new TextBox
            {
                Text = step.Header,
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                MinHeight = 40,
                MaxHeight = 160,
            };
            ScrollViewer.SetVerticalScrollBarVisibility(commandBox, ScrollBarVisibility.Auto);

            var copyButton = new Button
            {
                Content = new FontIcon { Glyph = "\uE8C8", FontSize = 12 },
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(8, 6, 8, 6),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Top,
            };
            ToolTipService.SetToolTip(copyButton, Localization.T("AiCopyCommand"));
            copyButton.Click += (_, _) => CopyText(step.Header);

            var commandRow = new Grid { ColumnSpacing = 6 };
            commandRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            commandRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            commandRow.Children.Add(commandBox);
            Grid.SetColumn(copyButton, 1);
            commandRow.Children.Add(copyButton);

            var content = new StackPanel { Visibility = Visibility.Collapsed };
            content.Children.Add(commandRow);

            if (!string.IsNullOrEmpty(step.Output))
            {
                var output = new TextBox
                {
                    Text = step.Output,
                    IsReadOnly = true,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12,
                    MinHeight = 40,
                    MaxHeight = 200,
                    Margin = new Thickness(0, 6, 0, 0),
                };
                ScrollViewer.SetVerticalScrollBarVisibility(output, ScrollBarVisibility.Auto);
                content.Children.Add(output);
            }

            if (step.Diff.Count > 0)
            {
                content.Children.Add(CreateDiffView(step.Diff));
            }

            headerText.Tapped += (_, args) =>
            {
                content.Visibility = content.Visibility == Visibility.Visible
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                args.Handled = true;
            };

            var root = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
            root.Children.Add(headerText);
            root.Children.Add(content);
            return root;
        }

        /// <summary>Agent 操作审批：显示命令 / Diff 预览，用户选择允许或拒绝。</summary>
        private async Task<bool> ConfirmAgentActionAsync(string title, string message, string detail)
        {
            if (!DispatcherQueue.HasThreadAccess)
            {
                var completion = new TaskCompletionSource<bool>();
                DispatcherQueue.TryEnqueue(async () =>
                {
                    try
                    {
                        completion.TrySetResult(await ConfirmAgentActionAsync(title, message, detail));
                    }
                    catch (Exception ex)
                    {
                        completion.TrySetException(ex);
                    }
                });
                return await completion.Task;
            }

            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(new TextBlock
            {
                Text = message,
                TextWrapping = TextWrapping.Wrap,
            });

            if (!string.IsNullOrEmpty(detail))
            {
                var detailBox = new TextBox
                {
                    Text = detail,
                    IsReadOnly = true,
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.NoWrap,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 12,
                    Height = 260,
                    IsSpellCheckEnabled = false,
                };
                ScrollViewer.SetHorizontalScrollBarVisibility(detailBox, ScrollBarVisibility.Auto);
                ScrollViewer.SetVerticalScrollBarVisibility(detailBox, ScrollBarVisibility.Auto);
                content.Children.Add(detailBox);
            }

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = AppSettings.Theme,
                Title = title,
                Content = content,
                PrimaryButtonText = Localization.T("AiAgentApproveAllow"),
                CloseButtonText = Localization.T("AiAgentApproveDeny"),
                DefaultButton = ContentDialogButton.Close,
            };

            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }

        /// <summary>
        /// Agent 驱动工具：由用户确认后加载内核驱动（绝不自动加载），可能从后台线程调用。
        /// </summary>
        private async Task<bool> EnsureDriverReadyAsync()
        {
            if (!DispatcherQueue.HasThreadAccess)
            {
                var completion = new TaskCompletionSource<bool>();
                bool queued = DispatcherQueue.TryEnqueue(async () =>
                {
                    try
                    {
                        completion.TrySetResult(await EnsureDriverReadyAsync());
                    }
                    catch (Exception ex)
                    {
                        completion.TrySetException(ex);
                    }
                });

                if (!queued)
                {
                    return false;
                }

                return await completion.Task;
            }

            return await ProcessExplorerView.EnsureKernelReadyAsync(XamlRoot);
        }

        /// <summary>创建（或复用）正在流式输出的助手气泡，并只重绘这一条内容。</summary>
        private void UpdateStreamBubble()
        {
            // 已经回答完（或已重建对话）时，晚到的排队刷新不能凭空再造一个空气泡
            if (!_qaBusy)
            {
                return;
            }

            if (_streamBubble is null)
            {
                var stack = new StackPanel { Spacing = 6 };

                if (_aiMode == AiChatMode.Qa)
                {
                    _streamThinkText = new TextBlock { Style = (Style)Resources["AiThinkTextStyle"] };
                    _streamExpand = new Expander
                    {
                        Visibility = Visibility.Collapsed,
                        IsExpanded = true,
                        Content = _streamThinkText,
                    };
                    stack.Children.Add(_streamExpand);
                }
                else
                {
                    // Agent 模式：思考与命令共用一条时间线，新内容始终追加到最底下
                    var trace = new StackPanel();
                    _streamThoughtPanel = trace;
                    _streamStepsPanel = trace;
                    _thoughtProcessedChars = 0;
                    _streamThoughtLive = null;

                    // 运行中显示「任务正在进行 用时」，结束后由历史重绘为已完成的折叠框
                    _streamTraceExpander = new Expander
                    {
                        Header = string.Format(
                            Localization.T("AiTaskRunningHeader"),
                            FormatDuration(DateTime.UtcNow - _taskStartedAt)),
                        IsExpanded = true,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Content = trace,
                    };
                    stack.Children.Add(_streamTraceExpander);
                    StartTaskTimer();

                    _streamNotesPanel = new StackPanel
                    {
                        Spacing = 4,
                        Margin = new Thickness(0, 4, 0, 0),
                    };
                    stack.Children.Add(_streamNotesPanel);
                }

                if (_aiMode == AiChatMode.Qa)
                {
                    // Agent 模式的步骤列表：每条操作是独立的折叠块
                    _streamStepsPanel = new StackPanel { Spacing = 6 };
                    stack.Children.Add(_streamStepsPanel);
                }

                _streamContent = new StackPanel { Spacing = 4 };
                stack.Children.Add(_streamContent);

                _streamHint = new TextBlock
                {
                    Style = (Style)Resources["AiHintTextStyle"],
                    Visibility = Visibility.Collapsed,
                };
                stack.Children.Add(_streamHint);

                _streamBubble = new Border
                {
                    Style = (Style)Resources["AiAssistantBubbleStyle"],
                    Child = stack,
                };
                MessagePanel.Children.Add(_streamBubble);
            }

            if (_aiMode == AiChatMode.Qa)
            {
                if (_streamExpand is not null && _streamThinkText is not null)
                {
                    bool hasReasoning = _reasoning.Length > 0;
                    _streamExpand.Visibility = hasReasoning ? Visibility.Visible : Visibility.Collapsed;
                    _streamExpand.Header = Localization.T(_thinking ? "AiThinkingInProgress" : "AiThinkingDone");
                    _streamExpand.IsExpanded = _thinking;
                    _streamThinkText.Text = _reasoning.ToString();
                }
            }
            else
            {
                UpdateThoughtLines();

                // 思考阶段结束（开始输出正文 / 执行命令）后，正在进行的思考卡片自动闭合
                if (_streamThoughtLive is not null && !_thinking)
                {
                    _streamThoughtLive.Box.Visibility = Visibility.Collapsed;
                }
            }

            if (_streamHint is not null)
            {
                _streamHint.Text = _statusHint;
                _streamHint.Visibility = _statusHint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }

            if (_streamContent is not null)
            {
                // 流式期间不排版公式（原文显示 $...$），结束后整段重建时再渲染
                MarkdownRenderer.Render(
                    _streaming.ToString(),
                    _streamContent,
                    ActualTheme == ElementTheme.Dark,
                    renderMath: false);
            }

            ScrollToBottom();
        }

        /// <summary>把多行文本压成单行（命令 / 思考显示用）。</summary>
        private static string ToSingleLine(string text) =>
            text.Replace('\r', ' ').Replace('\n', ' ').Trim();

        /// <summary>复制文本到剪贴板。</summary>
        private static void CopyText(string text)
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        }

        /// <summary>创建一条可折叠的思考卡片：标题固定为「&gt; 思考内容」，点击展开文本框。</summary>
        private ThoughtItem CreateThoughtItem(string content, bool expanded = false)
        {
            var box = new TextBox
            {
                Text = content,
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Margin = new Thickness(0, 2, 0, 4),
                MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Visibility = expanded ? Visibility.Visible : Visibility.Collapsed,
            };

            var header = new TextBlock
            {
                Text = Localization.T("AiThoughtCollapsed"),
                FontSize = 12,
                Opacity = 0.7,
                Margin = new Thickness(0, 0, 0, 2),
            };

            header.Tapped += (_, args) =>
            {
                box.Visibility = box.Visibility == Visibility.Visible
                    ? Visibility.Collapsed
                    : Visibility.Visible;
                args.Handled = true;
            };

            var root = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
            root.Children.Add(header);
            root.Children.Add(box);
            return new ThoughtItem { Root = root, Box = box };
        }

        /// <summary>Agent 模式：一段连续思考只维护一个折叠卡片，不再按换行拆分。</summary>
        private void UpdateThoughtLines()
        {
            if (_streamThoughtPanel is null)
            {
                return;
            }

            string all = _reasoning.ToString();
            if (all.Length <= _thoughtProcessedChars)
            {
                return;
            }

            string segment = all[_thoughtProcessedChars..].Trim();
            if (segment.Length == 0)
            {
                return;
            }

            if (_streamThoughtLive is null)
            {
                // 正在思考：新卡片自动展开
                _streamThoughtLive = CreateThoughtItem(segment, expanded: true);
                _streamThoughtPanel.Children.Add(_streamThoughtLive.Root);
            }
            else
            {
                _streamThoughtLive.Box.Text = segment;

                // 思考阶段展开；开始输出正文 / 执行命令后自动闭合
                _streamThoughtLive.Box.Visibility = _thinking
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }

        /// <summary>命令开始前封存当前思考卡片，之后的思考作为新卡片追加到命令下方。</summary>
        private void SealThoughtLine()
        {
            if (_streamThoughtLive is not null)
            {
                // 这一段思考已经结束，自动闭合
                _streamThoughtLive.Box.Visibility = Visibility.Collapsed;
                _streamThoughtLive = null;
            }

            _thoughtProcessedChars = _reasoning.Length;
        }

        private void ScrollToBottom()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                // 任务进行中始终贴底，不因自动换行 / 展开导致的高度变化而停止跟随
                if (!_followOutput && !_qaBusy)
                {
                    return;
                }

                // 先完成布局，拿到最新的可滚动高度再滚到底
                ChatScroll.UpdateLayout();
                ChatScroll.ChangeView(null, ChatScroll.ScrollableHeight, null, true);
            });
        }

        /// <summary>
        /// 滚动位置变化：任务进行中始终保持在底部；
        /// 空闲时在底部则恢复自动跟随，向上翻看则停止跟随并显示「回到底部」按钮。
        /// </summary>
        private void ChatScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            if (_qaBusy)
            {
                _followOutput = true;
                ScrollToBottomButton.Visibility = Visibility.Collapsed;
                return;
            }

            bool atBottom = ChatScroll.ScrollableHeight - ChatScroll.VerticalOffset <= 16;
            _followOutput = atBottom;
            ScrollToBottomButton.Visibility = atBottom ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>点「回到底部」：滚到底并恢复自动跟随。</summary>
        private void ScrollToBottomButton_Click(object sender, RoutedEventArgs e)
        {
            _followOutput = true;
            ScrollToBottomButton.Visibility = Visibility.Collapsed;
            ChatScroll.ChangeView(null, ChatScroll.ScrollableHeight, null, true);
        }

        /// <summary>左上角「+」：直接开始新对话（不清空已保存的历史文件）。</summary>
        private void NewChatButton_Click(object sender, RoutedEventArgs e)
        {
            if (_qaBusy)
            {
                return;
            }

            ClearConversation();
        }

        private void ClearConversation()
        {
            _qaTurns.Clear();
            ResetContextCompression();
            _streaming.Clear();
            _reasoning.Clear();
            _thinking = false;
            _statusHint = string.Empty;
            _historyPath = string.Empty;
            ClearAttachments();
            EndEdit(clearInput: true);

            _followOutput = true;
            ScrollToBottomButton.Visibility = Visibility.Collapsed;

            RenderConversation();
            AppLog.Operation("AI 问答：已新建对话");
        }

        // ------------------------------------------------------------------
        // AI 配置（右上角齿轮）：API KEY / 全局唤醒 / 上下文上限
        // ------------------------------------------------------------------

        /// <summary>打开右上角的 AI 配置弹层（未配置 Key 时由外部调用）。</summary>
        internal void OpenAiConfig()
        {
            if (!IsLoaded)
            {
                void OnLoadedOnce(object sender, RoutedEventArgs e)
                {
                    Loaded -= OnLoadedOnce;
                    OpenAiConfig();
                }

                Loaded += OnLoadedOnce;
                return;
            }

            ShowAiConfigFlyout();
        }

        /// <summary>配置弹层里的文案与选项。</summary>
        private void ApplyConfigLanguage()
        {
            ConfigTitle.Text = Localization.T("AiConfigTitle");
            ApiBaseUrlTitle.Text = Localization.T("AiApiBaseUrlTitle");
            ApiBaseUrlDescription.Text = Localization.T("AiApiBaseUrlDescription");
            ApiBaseUrlBox.PlaceholderText = Localization.T("AiApiBaseUrlPlaceholder");
            ApiBaseUrlSaveButton.Content = Localization.T("AiApiBaseUrlSave");
            ApiKeyTitle.Text = Localization.T("AiKeyCardTitle");
            ApiKeyDescription.Text = Localization.T("AiKeyCardDescription");
            ApiKeyBox.PlaceholderText = Localization.T("AiKeyPlaceholder");
            ApiKeySaveButton.Content = Localization.T("AiKeySave");
            ImportKeyMenuItem.Text = Localization.T("AiKeyImportMenuItem");
            WakeHotkeyCheckBox.Content = Localization.T("AiWakeHotkeyCheckBox");
            WakeMouseCheckBox.Content = Localization.T("AiWakeMouseCheckBox");
            WakeGuardCheckBox.Content = Localization.T("AiWakeGuardCheckBox");
            WakeHotkeyBox.PlaceholderText = Localization.T("HotkeyPlaceholder");
            WakeClick4Item.Content = string.Format(Localization.T("AiWakeClickCount"), 4);
            WakeClick5Item.Content = string.Format(Localization.T("AiWakeClickCount"), 5);
            WakeClick6Item.Content = string.Format(Localization.T("AiWakeClickCount"), 6);
            ContextLimitTitle.Text = Localization.T("AiContextLimitTitle");
            ContextLimitDescription.Text = Localization.T("AiContextLimitDescription");
        }

        /// <summary>展开配置弹层（已有 Key 时输入框只显示占位点，不可查看）。</summary>
        /// <param name="resetKey">为 false 时保留输入框当前状态（导入文件后重新打开弹层用）。</param>
        private bool ShowAiConfigFlyout(bool resetKey = true)
        {
            try
            {
                if (resetKey)
                {
                    _apiKeyMasked = AiKeyStore.Load().Length > 0;
                    ApiKeyBox.Password = _apiKeyMasked ? ApiKeyMask : string.Empty;
                }

                AiConfigFlyout.ShowAt(AiConfigButton);
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error("打开 AI 配置失败", ex);
                return false;
            }
        }

        /// <summary>保存请求地址：校验 http / https 与地址格式后写入设置。</summary>
        private void ApiBaseUrlSaveButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_configInitialized)
            {
                return;
            }

            // 不校验格式，用户填什么就用什么（留空则回落到默认地址）
            string normalized = AiService.NormalizeBaseUrl(ApiBaseUrlBox.Text);
            AppSettings.AiApiBaseUrl = normalized;
            AppSettings.Save();
            ApiBaseUrlBox.Text = AppSettings.AiApiBaseUrl;
            ApiBaseUrlStatusText.Text = Localization.T("AiApiBaseUrlSaved");

            // 供应商可能变化：余额只在 DeepSeek 官方地址下显示
            _aiBalance = null;
            UpdateBalanceText();
            _ = RefreshBalanceAsync();
            AppLog.Operation($"AI 请求地址：{AppSettings.AiApiBaseUrl}");
        }

        /// <summary>点进输入框时清掉占位点，方便直接输入新的 Key。</summary>
        private void ApiKeyBox_GotFocus(object sender, RoutedEventArgs e)
        {
            if (!_apiKeyMasked)
            {
                return;
            }

            _apiKeyMasked = false;
            ApiKeyBox.Password = string.Empty;
        }

        private void ApiKeySaveButton_Click(object sender, RoutedEventArgs e)
        {
            // 还是占位点：说明没有改动，保持原 Key
            if (_apiKeyMasked)
            {
                ApiKeyStatusText.Text = Localization.T("AiKeySaved");
                return;
            }

            SaveApiKey(ApiKeyBox.Password?.Trim() ?? string.Empty);
        }

        /// <summary>保存 DeepSeek API Key（空内容表示清除）；保存后输入框重新只显示点。</summary>
        private void SaveApiKey(string key)
        {
            bool stored = AiKeyStore.Save(key);

            if (!stored)
            {
                ApiKeyStatusText.Text = Localization.T("AiKeySaveFailed");
                AppLog.Operation("AI API Key：保存失败，仅内存有效");
                return;
            }

            ApiKeyStatusText.Text = Localization.T(key.Length == 0 ? "AiKeyCleared" : "AiKeySaved");
            AppLog.Operation(key.Length == 0 ? "AI API Key：已清除" : "AI API Key：已保存");

            _apiKeyMasked = key.Length > 0;
            ApiKeyBox.Password = _apiKeyMasked ? ApiKeyMask : string.Empty;
        }

        /// <summary>右键「保存」→ 从文件导入：txt 一行一个 Key，按首尾各 4 个字符选择。</summary>
        private async void ImportApiKeyFromFile_Click(object sender, RoutedEventArgs e)
        {
            if (_importingKey)
            {
                return;
            }

            _importingKey = true;

            try
            {
                // 选择文件时弹层会被系统的“失焦关闭”收起来，选完后重新打开
                AiConfigFlyout.Hide();

                StorageFile? file;
                nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow!);
                if (NativeFileDialog.IsWindows10)
                {
                    // Windows 10 下 UWP 选择器会以 0x80004005 失败，改用 Win32 对话框
                    file = null;
                    foreach (string path in NativeFileDialog.OpenFiles(hwnd, multiSelect: false, ".txt"))
                    {
                        file = await NativeFileDialog.ToStorageFileAsync(path, createIfMissing: false);
                        break;
                    }
                }
                else
                {
                    var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
                    picker.FileTypeFilter.Add(".txt");
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

                    file = await picker.PickSingleFileAsync();
                }

                bool flyoutOpened = ShowAiConfigFlyout(resetKey: false);

                if (file is null || !flyoutOpened)
                {
                    _importingKey = false;
                    return;
                }

                var candidates = new List<string>();
                foreach (string line in await FileIO.ReadLinesAsync(file))
                {
                    string key = line.Trim();
                    if (key.Length > 0 && !candidates.Contains(key))
                    {
                        candidates.Add(key);
                    }
                }

                if (candidates.Count == 0)
                {
                    ApiKeyStatusText.Text = Localization.T("AiKeyImportEmpty");
                    _importingKey = false;
                    return;
                }

                var menu = new MenuFlyout();
                menu.Closed += (_, _) => _importingKey = false;

                foreach (string key in candidates)
                {
                    var item = new MenuFlyoutItem { Text = MaskKey(key), Tag = key };
                    item.Click += (s, _) =>
                    {
                        string chosen = (string)((MenuFlyoutItem)s).Tag;
                        _apiKeyMasked = false;
                        ApiKeyBox.Password = chosen;
                        SaveApiKey(chosen);
                    };
                    menu.Items.Add(item);
                }

                // 配置弹层刚重新打开，等它真正显示出来再把候选菜单挂到「保存」按钮上
                if (AiConfigFlyout.IsOpen)
                {
                    menu.ShowAt(ApiKeySaveButton);
                }
                else
                {
                    void OnOpened(object? s, object args)
                    {
                        AiConfigFlyout.Opened -= OnOpened;
                        menu.ShowAt(ApiKeySaveButton);
                    }

                    AiConfigFlyout.Opened += OnOpened;
                }

                AppLog.Operation($"AI API Key：从文件导入，共 {candidates.Count} 个候选");
            }
            catch (Exception ex)
            {
                _importingKey = false;
                AppLog.Error("从文件导入 API Key 失败", ex);
            }
        }

        /// <summary>只显示开头与结尾各 4 个字符（过短的直接遮住）。</summary>
        private static string MaskKey(string key) =>
            key.Length <= 8 ? new string('•', key.Length) : $"{key[..4]}…{key[^4..]}";

        private void WakeHotkeyCheckBox_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_configInitialized)
            {
                return;
            }

            AppSettings.AiWakeHotkeyEnabled = WakeHotkeyCheckBox.IsChecked == true;
            AppSettings.Save();
            App.MainWindow?.ApplyAiWakeHotKey();
        }

        private void WakeMouseCheckBox_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_configInitialized)
            {
                return;
            }

            AppSettings.AiWakeMouseEnabled = WakeMouseCheckBox.IsChecked == true;
            AppSettings.Save();
            App.MainWindow?.ApplyAiWakeMouse();
        }

        private void WakeClickComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_configInitialized)
            {
                return;
            }

            int count = WakeClickComboBox.SelectedIndex switch
            {
                1 => 5,
                2 => 6,
                _ => 4,
            };

            if (count == AppSettings.AiWakeClickCount)
            {
                return;
            }

            AppSettings.AiWakeClickCount = count;
            AppSettings.Save();
            App.MainWindow?.ApplyAiWakeMouse();
        }

        private void WakeGuardCheckBox_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_configInitialized)
            {
                return;
            }

            AppSettings.AiWakeMisclickGuard = WakeGuardCheckBox.IsChecked == true;
            AppSettings.Save();
        }

        private void ContextLimitBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (!_configInitialized || double.IsNaN(args.NewValue))
            {
                return;
            }

            AppSettings.AiContextLimit = (int)Math.Round(args.NewValue);
            AppSettings.Save();
        }

        private void WakeHotkeyBox_GotFocus(object sender, RoutedEventArgs e) => StartWakeHotKeyRecording();

        private void WakeHotkeyBox_Tapped(object sender, TappedRoutedEventArgs e) =>
            StartWakeHotKeyRecording(restart: true);

        private void StartWakeHotKeyRecording(bool restart = false)
        {
            if (_recordingWakeHotkey && !restart)
            {
                return;
            }

            _recordingWakeHotkey = true;
            WakeHotkeyBox.Text = Localization.T("HotkeyRecording");

            // 录入期间由钩子独占键盘，既不触发全局快捷键，也不让系统/其他程序抢按键
            App.MainWindow?.BeginAiWakeHotKeyCapture();
        }

        private void WakeHotkeyBox_LostFocus(object sender, RoutedEventArgs e)
        {
            _recordingWakeHotkey = false;
            WakeHotkeyBox.Text = AppSettings.AiWakeHotkey;
            WakeHotkeyBox.Select(0, 0);

            App.MainWindow?.EndAiWakeHotKeyCapture();
        }

        /// <summary>录入期间收到独占捕获的按键：组合合法时保存并自动启用快捷键方式。</summary>
        private void OnWakeHotKeyCaptured(GlobalHotKey.CapturedKey captured)
        {
            if (!_recordingWakeHotkey)
            {
                return;
            }

            if (captured.Key == VirtualKey.Escape)
            {
                WakeHotkeyBox.Text = AppSettings.AiWakeHotkey;
                WakeHotkeyBox.Select(0, 0);
                return;
            }

            if (captured.Key == VirtualKey.Tab)
            {
                _recordingWakeHotkey = false;
                WakeHotkeyBox.Text = AppSettings.AiWakeHotkey;
                WakeHotkeyBox.Select(0, 0);
                App.MainWindow?.EndAiWakeHotKeyCapture();
                FocusManager.TryMoveFocus(FocusNavigationDirection.Next);
                return;
            }

            if (GlobalHotKey.IsModifierKey(captured.Key))
            {
                WakeHotkeyBox.Text = GlobalHotKey.BuildText(captured.Ctrl, captured.Alt, captured.Shift, captured.Win, null);
                WakeHotkeyBox.Select(0, 0);
                return;
            }

            string? keyName = GlobalHotKey.GetKeyName(captured.Key);
            if (keyName is null)
            {
                return;
            }

            bool hasModifier = captured.Ctrl || captured.Alt || captured.Shift || captured.Win;
            bool isFunctionKey = captured.Key >= VirtualKey.F1 && captured.Key <= VirtualKey.F24;
            if (!hasModifier && !isFunctionKey)
            {
                return;
            }

            string text = GlobalHotKey.BuildText(captured.Ctrl, captured.Alt, captured.Shift, captured.Win, keyName);
            if (!GlobalHotKey.TryParse(text, out _, out _))
            {
                return;
            }

            AppSettings.AiWakeHotkey = text;
            AppSettings.AiWakeHotkeyEnabled = true;
            AppSettings.Save();
            WakeHotkeyBox.Text = text;
            WakeHotkeyBox.Select(0, 0);
            WakeHotkeyCheckBox.IsChecked = true;

            AppLog.Operation($"全局唤醒：快捷键设为 {text}");
        }
    }
}
