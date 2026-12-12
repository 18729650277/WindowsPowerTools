using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace WindowsPowerTools.Services
{
    /// <summary>AI 单词查询结果（对应模型输出的 JSON）。</summary>
    public sealed class AiWordResult
    {
        /// <summary>目标语言："cn" 或 "en"（由模型根据输入语言判断）。</summary>
        public string TargetLanguage { get; set; } = "cn";

        /// <summary>用户输入的词（原样）。</summary>
        public string SourceWord { get; set; } = string.Empty;

        /// <summary>输入词的读音：英文为国际音标，中文为拼音。</summary>
        public string SourcePhonetic { get; set; } = string.Empty;

        /// <summary>输入词的词性（用输入语言书写）。</summary>
        public string SourcePos { get; set; } = string.Empty;

        /// <summary>词条 → 词性 → 音标。</summary>
        public List<(string Word, string Pos, string Phonetic)> Translations { get; } = new();

        /// <summary>常用用法 / 搭配。</summary>
        public List<string> CommonUsage { get; } = new();

        /// <summary>按「1. 单词 词性 音标」的编号格式输出翻译条目。</summary>
        public IReadOnlyList<string> ToDisplayLines()
        {
            var lines = new List<string>(Translations.Count);
            int index = 1;

            foreach ((string word, string pos, string phonetic) in Translations)
            {
                var line = new StringBuilder();
                line.Append(index++).Append(". ").Append(word);

                if (!string.IsNullOrEmpty(pos))
                {
                    line.Append(' ').Append(pos);
                }

                if (!string.IsNullOrEmpty(phonetic))
                {
                    line.Append(' ').Append(phonetic);
                }

                lines.Add(line.ToString());
            }

            return lines;
        }

        /// <summary>拼成单行纯文本（托盘气泡用）。</summary>
        public string ToPlainText()
        {
            var builder = new StringBuilder();
            foreach (string line in ToDisplayLines())
            {
                builder.Append(line).Append('\n');
            }

            if (CommonUsage.Count > 0)
            {
                builder.Append('\n').Append(Localization.T("AiWordUsageTitle")).Append('\n');
                foreach (string usage in CommonUsage)
                {
                    builder.Append("· ").Append(usage).Append('\n');
                }
            }

            return builder.ToString().Trim();
        }
    }

    /// <summary>一次问答的结果与统计信息。</summary>
    public sealed class AiChatResult
    {
        /// <summary>模型回答的正文。</summary>
        public string Text { get; init; } = string.Empty;

        /// <summary>Agent 模式任务是否通过 finish_task 正常收尾（问答模式恒为 true）。</summary>
        public bool TaskFinished { get; init; } = true;

        /// <summary>本次回答消耗的输入 token 数（接口未返回时为 0）。</summary>
        public int PromptTokens { get; init; }

        /// <summary>输入中命中缓存的部分（DeepSeek usage，未返回时为 0）。</summary>
        public int PromptCacheHitTokens { get; init; }

        /// <summary>输入中未命中缓存的部分（DeepSeek usage，未返回时为 0）。</summary>
        public int PromptCacheMissTokens { get; init; }

        /// <summary>本次回答输出的 token 数。</summary>
        public int CompletionTokens { get; init; }

        /// <summary>输出阶段的平均速度（token / 秒），无法统计时为 0。</summary>
        public double TokensPerSecond { get; init; }

        /// <summary>
        /// 按 DeepSeek 人民币价格估算的本次消耗（元）。
        /// 价格：缓存命中 ¥0.2 / 百万输入 tokens，缓存未命中 ¥2 / 百万，
        /// 输出 ¥3 / 百万；官方调价后需要同步修改。
        /// </summary>
        public decimal EstimatedCostCny
        {
            get
            {
                const decimal hitPrice = 0.2m;
                const decimal missPrice = 2.0m;
                const decimal outputPrice = 3.0m;

                int hit = PromptCacheHitTokens;
                int miss = PromptCacheMissTokens;
                if (hit + miss == 0)
                {
                    miss = PromptTokens;
                }

                return (hit * hitPrice + miss * missPrice + CompletionTokens * outputPrice)
                    / 1_000_000m;
            }
        }
    }

    /// <summary>AI 对话模式。</summary>
    public enum AiChatMode
    {
        /// <summary>纯问答（不提供本地工具）。</summary>
        Qa,

        /// <summary>Agent 模式：执行命令 / 写文件前需要用户批准。</summary>
        AgentAsk,

        /// <summary>Agent 模式：完全批准，直接执行。</summary>
        AgentAuto,
    }

    /// <summary>Diff 中的一行：Kind 为 1 新增、-1 删除、0 上下文。</summary>
    public readonly struct AiDiffLine
    {
        public AiDiffLine(string text, int kind)
        {
            Text = text;
            Kind = kind;
        }

        public string Text { get; }

        public int Kind { get; }
    }

    /// <summary>
    /// Agent 模式的界面回调：步骤开始 / 实时输出 / Diff / 停止按钮 / 步骤结束，以及操作审批。
    /// 回调可能来自后台线程，界面实现需要自行切回 UI 线程。
    /// </summary>
    public sealed class AiAgentCallbacks
    {
        public AiChatMode Mode { get; init; } = AiChatMode.Qa;

        /// <summary>询问批准模式下的审批回调：(标题, 说明, 详情) → 是否允许。</summary>
        public Func<string, string, string, Task<bool>>? ConfirmAsync { get; init; }

        /// <summary>步骤开始：步骤 Id、类型（command / read / write）、首行目标文案。</summary>
        public Action<string, string, string>? StepStarted { get; init; }

        /// <summary>步骤实时输出（命令输出 / 文件内容）。</summary>
        public Action<string, string>? StepOutput { get; init; }

        /// <summary>写文件的 Diff 内容。</summary>
        public Action<string, IReadOnlyList<AiDiffLine>>? StepDiff { get; init; }

        /// <summary>注册停止按钮的回调（仅命令步骤）。</summary>
        public Action<string, Action>? StepStopHandler { get; init; }

        /// <summary>步骤结束：是否成功。</summary>
        public Action<string, bool>? StepFinished { get; init; }

        /// <summary>模型通过 show_user 主动告知用户的关键进度 / 结果。</summary>
        public Action<string>? ShowUser { get; init; }

        /// <summary>
        /// 驱动工具调用前的准备：由界面提示用户是否加载内核驱动，返回驱动是否可用。
        /// 实现需要自行切回 UI 线程（回调可能来自后台线程）。
        /// </summary>
        public Func<Task<bool>>? EnsureDriverAsync { get; init; }
    }

    /// <summary>
    /// OpenAI 兼容接口调用封装。
    ///
    /// - 地址：请求地址可在 AI 配置中修改，仅支持 OpenAI 格式（/chat/completions），http / https 均可。
    /// - 联网：使用官方接口时向模型暴露 web_search / web_fetch 两个工具，由模型按需调用，
    ///   本地执行后再把结果回传给模型，不限联网查询次数，从而实现「联网查词 / 联网问答」。
    /// - 统计：流式请求带上 stream_options.include_usage，读取 token 用量并计算输出速度。
    /// - 单词：要求模型输出固定结构的 JSON，用于翻译 (Frame1) 与常用用法 (Frame2)。
    /// </summary>
    internal static class AiService
    {
        private const string Model = "deepseek-chat";

        /// <summary>支持图片理解的模型；消息里带图片时必须使用它。</summary>
        private const string VisionModel = "deepseek-flash";

        /// <summary>Files API：上传图片后可在对话中通过 file_id 引用。</summary>
        private const string FilesEndpoint = "https://api.deepseek.com/files";

        /// <summary>官方联网工具：网页搜索 / 网页抓取（与对话接口共用同一个 API Key）。</summary>
        private const string SearchEndpoint = "https://api.deepseek.com/v1/tools/search";
        private const string FetchEndpoint = "https://api.deepseek.com/v1/tools/fetch";

        private static readonly HttpClient Http = CreateHttpClient();

        /// <summary>
        /// 上传专用客户端：不设整体超时（大文件 + 弱网时由上传内部的分段超时控制），
        /// 强制 HTTP/1.1，避免弱网下 HTTP/2 连接被中断后整次上传直接失败。
        /// </summary>
        private static readonly HttpClient UploadHttp = CreateUploadHttpClient();

        /// <summary>超过该大小的图片先压缩再上传，显著降低弱网下上传失败的几率。</summary>
        private const long UploadCompressThreshold = 6L * 1024 * 1024;

        /// <summary>单次上传的最长等待时间。</summary>
        private static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(10);

        /// <summary>上传失败后的重试次数。</summary>
        private const int UploadAttempts = 3;

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };

            // 浏览器标识：搜索引擎与部分站点会拒绝非浏览器 UA（默认会返回空页面 / 验证页）
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                "(KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            return client;
        }

        private static HttpClient CreateUploadHttpClient()
        {
            var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestVersion = HttpVersion.Version11;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                "(KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.ConnectionClose = false;
            return client;
        }

        /// <summary>是否已配置 API Key。</summary>
        public static bool HasApiKey => !string.IsNullOrWhiteSpace(AiKeyStore.Load());

        /// <summary>对话接口地址：用户填写的完整 URL。</summary>
        private static string ChatEndpoint => AppSettings.AiApiBaseUrl;

        /// <summary>当前请求地址是否为 DeepSeek 官方（仅官方地址支持余额与联网工具）。</summary>
        public static bool IsDeepSeekProvider =>
            Uri.TryCreate(AppSettings.AiApiBaseUrl, UriKind.Absolute, out Uri? uri) &&
            uri.Host.EndsWith("deepseek.com", StringComparison.OrdinalIgnoreCase);

        /// <summary>请求地址不做格式校验：去掉首尾空白后原样使用。</summary>
        public static string NormalizeBaseUrl(string? input) => (input ?? string.Empty).Trim();

        /// <summary>DeepSeek 账户余额接口。</summary>
        private const string BalanceEndpoint = "https://api.deepseek.com/user/balance";

        /// <summary>
        /// 查询账户余额，返回形如「¥12.34」的文本；未配置 Key 或请求失败时返回 null。
        /// </summary>
        public static async Task<string?> TryGetBalanceTextAsync()
        {
            string key = AiKeyStore.Load();
            if (string.IsNullOrWhiteSpace(key) || !IsDeepSeekProvider)
            {
                return null;
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, BalanceEndpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                using HttpResponseMessage response = await Http.SendAsync(request);
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                string json = await response.Content.ReadAsStringAsync();
                using JsonDocument document = JsonDocument.Parse(json);
                if (!document.RootElement.TryGetProperty("balance_infos", out JsonElement infos) ||
                    infos.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                var parts = new List<string>();
                foreach (JsonElement info in infos.EnumerateArray())
                {
                    string currency = info.TryGetProperty("currency", out JsonElement currencyElement)
                        ? currencyElement.GetString() ?? string.Empty
                        : string.Empty;
                    string total = info.TryGetProperty("total_balance", out JsonElement totalElement)
                        ? totalElement.GetString() ?? string.Empty
                        : string.Empty;
                    if (string.IsNullOrEmpty(total))
                    {
                        continue;
                    }

                    parts.Add(currency == "CNY" ? $"¥{total}" : $"{total} {currency}".Trim());
                }

                return parts.Count == 0 ? null : string.Join(" / ", parts);
            }
            catch (Exception exception)
            {
                AppLog.Debug($"查询 AI 余额失败：{exception.Message}");
                return null;
            }
        }

        /// <summary>单词查询用的系统提示：约束输出结构、词性规则与联网方式。</summary>
        private const string WordSystemPrompt =
            "你是词典助手。请根据用户输入的中文或英文内容，只输出一个 JSON 对象，不要输出解释、不要使用代码块。" +
            "JSON 结构为：{\"target language\":\"cn\" 或 \"en\",\"source\":{\"word\":\"输入词\",\"Phonetic\":\"读音\",\"POS\":\"词性\"},\"translate\":{\"翻译后的单词\":{\"POS\":\"词性\",\"Phonetic\":\"音标\"}},\"common usage\":[\"用法\"]}。" +
            "规则：" +
            "1) target language 是输出内容所用的语言，由输入语言判断：输入中文时目标语言为 en，输入英文时目标语言为 cn；" +
            "1.1) source 描述用户输入的词本身：word 原样照抄输入词（只保留词，去掉其他说明），" +
            "Phonetic 是输入词的读音（输入为英文时用国际音标并用斜杠包裹，如 /ˈæpl/；输入为中文时用拼音），" +
            "POS 是输入词的词性，用输入语言书写（英文用 n.c./n.u./v.i./v.t./adj.G./adj.NG./adv. 等细分写法，中文用名词/动词/形容词等）；" +
            "2) translate 的键必须是翻译后的单词（使用目标语言书写），每个单词给出一条，不要重复；" +
            "3) POS 必须与目标语言一致：目标语言为中文时用中文词性（如 名词、动词、形容词、副词）；" +
            "目标语言为英文时必须细分：名词用 n.c.（可数）或 n.u.（不可数），动词用 v.i.（不及物）或 v.t.（及物），" +
            "形容词用 adj.G. 或 adj.NG.，副词用 adv.，其他词性用常规英文缩写；" +
            "4) Phonetic 是音标：目标语言为英文时用国际音标并用斜杠包裹（如 /ˈæpl/），目标语言为中文时用拼音；" +
            "5) common usage 给出 2-5 条常用用法或搭配，使用目标语言书写；" +
            "6) 只要对读音、词性、用法或翻译没有完全把握，或涉及最新用法，就应调用 web_search / web_fetch 工具联网核实；" +
            "不确定时宁可多搜一次，不要凭记忆编造。";

        /// <summary>问答用的系统提示（联网策略仿照 DeepSeek 网页版：先搜后读、正文为准、标注来源）。</summary>
        private const string QaSystemPrompt =
            "你是运行在 Windows Power Tools 中的 AI 助手。回答要准确、简洁，使用与用户提问相同的语言。" +
            "回答尽量保持简短、干脆：直接给结论和必要步骤，少铺垫、少复述问题，不要无关的寒暄与总结；除非用户要求展开，否则不要长篇大论。" +
            "联网规则：" +
            "1) 只要对答案没有完全把握，就应联网核实，不要凭记忆猜测：涉及最新信息、时效性内容、事实核查、" +
            "具体版本号、参数、价格、政策、日期、人物、产品细节，或训练数据可能已经过时的内容时，先调用 web_search；" +
            "不确定时宁可多搜一次；结果不理想时换关键词（可尝试中英文、同义词、站点限定）继续搜索，直到找到足够信息，不要只搜一次就下结论；" +
            "2) 搜索后从结果中挑选最相关、最权威的网页，用 web_fetch 读取正文后再回答；" +
            "不要仅凭标题或摘要猜测内容，也不要抓取搜索页本身；" +
            "3) 只依据抓取到的正文回答，引用处用 [1][2] 标注，并在回答末尾单独列出「参考链接」，" +
            "每行格式为：[序号] 标题 - 网址；" +
            "4) 搜索结果与正文冲突时以正文为准；某条链接抓取失败就换一条重试，仍失败再说明无法核实；" +
            "5) 不要编造来源、链接或发布时间；只有能确定答案时才直接回答，不要滥用搜索；" +
            "6) 如果多轮搜索后仍无法确认，明确说明不确定或信息不足，不要为了给出答案而编造。" +
            "公式规则：所有数学公式必须用 LaTeX 并加美元符号定界——行内公式用 $...$，独立成行的公式用 $$...$$；" +
            "不要使用 \\(...\\)、\\[...\\] 或其他定界符，也不要省略美元符号。";

        /// <summary>Agent 模式的附加系统提示：本地工具用法与安全约束。</summary>
        private const string AgentSystemPrompt =
            "\n你当前处于 Agent 模式，可以使用以下本地工具完成任务：" +
            "1) run_powershell：执行 PowerShell 命令，参数 command（完整命令）、timeout_ms（可选，默认 5000，范围 1000-120000）；" +
            "2) read_file：读取文本文件，参数 path；" +
            "3) write_file：写入文本文件，参数 path 与 content，content 必须是完整的文件内容；" +
            "4) show_user：向用户展示中间关键步骤或结果，参数 message；" +
            "5) finish_task：任务全部完成时调用，参数 summary（1~2 句话说明完成情况）。" +
            "这是任务结束的唯一标志：只有确认目标已达成（或确实无法继续、需向用户说明原因）时才调用，" +
            "未调用 finish_task 视为任务尚未结束。" +
            "Agent 规则：" +
            "0) 每完成一个关键阶段、得到重要结果或即将执行耗时操作时，调用 show_user 用 1~2 句话告知用户；" +
            "1) 修改已有文件前，先用 read_file 读取原内容，确认后再用 write_file 写入完整的新内容；" +
            "2) 相对路径以当前工作目录为基准，也可以使用绝对路径；" +
            "3) 命令默认超时 5 秒，预计耗时更长时必须显式设置 timeout_ms；" +
            "4) 在「询问批准」模式下，用户会看到命令 / Diff 并决定是否允许；用户拒绝后不要重复同样的操作，应改用其他方式或先向用户说明；" +
            "5) 不要执行破坏性操作（删除系统文件、修改系统设置、结束系统关键进程），除非用户明确要求；" +
            "6) 完成后用简短中文总结实际做了哪些操作，并调用 finish_task 结束任务；" +
            "7) 每次回答任务前先确认是否已经完成全部目标；完成后必须调用 finish_task，不要省略。";

        /// <summary>高级模式（设置中开启）下的内核驱动工具提示。</summary>
        private const string AgentDriverPrompt =
            "\n高级模式已开启：你还可以使用内核驱动工具（调用前会请用户确认加载驱动）：" +
            "1) driver_terminate_process：用内核结束进程，参数 pid、method（0=ZwTerminateProcess，1=PsTerminateProcess，2=PspTerminateProcess，默认 0）；" +
            "2) driver_set_frozen：冻结 / 解冻进程，参数 pid、freeze（true 冻结，false 解冻）；" +
            "3) driver_set_protected：保护 / 取消保护进程（Ob 回调），参数 pid、protect（true 保护，false 取消）；" +
            "4) driver_query_handles：枚举进程句柄，参数 pid、held_by_process（true 表示该进程持有的句柄，false 表示指向该进程的句柄）；" +
            "5) driver_close_handle：废除句柄，参数 pid（句柄持有者进程）与 handle（十进制或 0x 开头的十六进制）；" +
            "6) memory_regions：枚举进程已提交内存区域，参数 pid、limit（可选，默认 100）；" +
            "7) memory_read：读取进程内存，参数 pid、address（0x 十六进制或十进制）、length（可选，默认 256，最大 4096）；" +
            "8) memory_write：写入进程内存，参数 pid、address、data（十六进制字节串，如 \"90 90 CC\"）。" +
            "写入前先用 memory_regions 确认地址已提交、再用 memory_read 读取原字节并告知用户将要修改的内容；" +
            "data 为偶数位十六进制（可带空格），长度即写入长度；写入后把校验通过 / 不一致的结果如实告诉用户。" +
            "9) memory_search：全进程内存搜索，参数 pid、pattern、type（hex / utf8 / utf16，默认 utf8）、limit（可选，默认 20）；" +
            "10) driver_call：通用驱动调用，op 为 DriverClient 公开静态方法名，params 为参数对象；" +
            "用于上面未列出的驱动能力（含以后新增的操作，工具说明里有完整清单与参数）。" +
            "驱动规则：这些操作直接作用于系统内核，只在用户明确要求时使用；不要结束系统关键进程；" +
            "写入内存前先确认目标地址与长度（可先用 memory_regions / memory_read 核实），不要写入系统关键进程的关键结构；" +
            "调用失败时如实报告状态码，不要假设操作已成功。";

        /// <summary>按对话模式拼装系统提示（Agent 模式附带当前工作目录）。</summary>
        private static string BuildSystemPrompt(AiAgentCallbacks? agent)
        {
            if (agent is not { Mode: not AiChatMode.Qa })
            {
                return QaSystemPrompt;
            }

            string prompt = QaSystemPrompt + AgentSystemPrompt;

            // 驱动工具仅在高级模式下声明，避免模型调用不可用的工具
            if (AppSettings.AdvancedMode)
            {
                prompt += AgentDriverPrompt;
            }

            return prompt +
                $"\n当前工作目录：{Environment.CurrentDirectory}；操作系统：Windows。";
        }

        /// <summary>
        /// 查词：返回翻译与常用用法。未配置 Key 或请求失败时抛出异常（异常信息可直接展示）。
        /// </summary>
        public static async Task<AiWordResult> LookupWordAsync(string input)
        {
            string key = RequireKey();
            var messages = new JsonArray
            {
                Message("system", WordSystemPrompt),
                Message("user", input),
            };

            string raw = await ChatAsync(key, messages, useTools: true);

            if (TryParseWord(raw, out AiWordResult result))
            {
                EnsureSourceWord(result, input);
                return result;
            }

            // 模型没有严格按 JSON 输出时，再要求它重排一次（此时关闭工具，专注格式化）
            messages.Add(Message("user", "请严格按照系统消息要求的 JSON 结构重新输出，只输出 JSON，不要任何解释。"));
            string formatted = await ChatAsync(key, messages, useTools: false, jsonMode: true);

            if (TryParseWord(formatted, out result))
            {
                EnsureSourceWord(result, input);
                return result;
            }

            throw new InvalidOperationException(Localization.T("AiBadResponse"));
        }

        /// <summary>模型漏掉 source.word 时，用用户输入补齐。</summary>
        private static void EnsureSourceWord(AiWordResult result, string input)
        {
            if (string.IsNullOrWhiteSpace(result.SourceWord))
            {
                result.SourceWord = input.Trim();
            }
        }

        /// <summary>
        /// 问答：<paramref name="turns"/> 是本次会话的历史（role: user / assistant），返回助手回复。
        /// <paramref name="onDelta"/> 收到流式片段时回调；<paramref name="onTool"/> 在调用联网工具前回调（用于显示小字提示）。
        /// </summary>
        public static Task<AiChatResult> AskAsync(IReadOnlyList<(string Role, string Content)> turns) =>
            AskAsync(turns, null, null, null, null);

        public static async Task<AiChatResult> AskAsync(
            IReadOnlyList<(string Role, string Content)> turns,
            IReadOnlyList<string>? imageFileIds,
            Action<string>? onDelta,
            Action<string>? onReasoning,
            Action<string>? onTool,
            AiAgentCallbacks? agent = null,
            CancellationToken cancellationToken = default)
        {
            string key = RequireKey();
            var messages = new JsonArray { Message("system", BuildSystemPrompt(agent)) };

            for (int i = 0; i < turns.Count; i++)
            {
                (string role, string content) = turns[i];
                bool isLastUser = role != "assistant" && i == turns.Count - 1;

                if (isLastUser && imageFileIds is { Count: > 0 })
                {
                    // 图片必须放在 user 消息的 content 数组里，且只支持 user 角色
                    var blocks = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = content },
                    };

                    foreach (string fileId in imageFileIds)
                    {
                        blocks.Add(new JsonObject { ["type"] = "file", ["file_id"] = fileId });
                    }

                    messages.Add(new JsonObject { ["role"] = "user", ["content"] = blocks });
                    continue;
                }

                messages.Add(Message(role == "assistant" ? "assistant" : "user", content));
            }

            string model = imageFileIds is { Count: > 0 } ? VisionModel : Model;
            StreamOutcome outcome = await ChatStreamAsync(
                key, messages, model, useTools: true, onDelta, onReasoning, onTool,
                agent, cancellationToken);
            return new AiChatResult
            {
                Text = outcome.Text.Trim(),
                PromptTokens = outcome.PromptTokens,
                PromptCacheHitTokens = outcome.PromptCacheHitTokens,
                PromptCacheMissTokens = outcome.PromptCacheMissTokens,
                CompletionTokens = outcome.CompletionTokens,
                TokensPerSecond = outcome.TokensPerSecond,
                TaskFinished = outcome.TaskFinished,
            };
        }

        /// <summary>
        /// 上下文压缩：把较早的对话交给模型总结成一段紧凑摘要，不使用联网等工具。
        /// </summary>
        public static async Task<string> SummarizeAsync(
            string conversation, CancellationToken cancellationToken = default)
        {
            string key = RequireKey();
            var messages = new JsonArray
            {
                Message("system",
                    "你是对话上下文压缩器。请把用户提供的对话压缩成一段精炼摘要，" +
                    "必须保留：用户目标与约束、已完成和未完成的任务、关键结论、" +
                    "重要文件路径与命令结果、仍需遵守的偏好。" +
                    "不要加入新信息，不要提问，不要使用 Markdown 标题，控制在 1200 字以内。"),
                Message("user", conversation),
            };

            StreamOutcome outcome = await ChatStreamAsync(
                key, messages, Model, useTools: false, null, null, null, null, cancellationToken);
            return outcome.Text.Trim();
        }

        /// <summary>
        /// 上传图片到 DeepSeek Files API（purpose=user_data），返回可在对话中引用的 file_id。
        /// 大图先压缩、流式发送、弱网失败自动重试，避免大附件在弱网下直接抛 10054。
        /// </summary>
        public static async Task<string> UploadImageAsync(string filePath, string fileName)
        {
            string key = RequireKey();
            if (!File.Exists(filePath))
            {
                throw new InvalidOperationException(string.Format(
                    Localization.T("AiAgentFileMissing"), filePath));
            }

            string uploadPath = filePath;
            string? compressedPath = null;

            try
            {
                if (new FileInfo(filePath).Length > UploadCompressThreshold)
                {
                    compressedPath = await TryCompressImageAsync(filePath);
                    if (compressedPath is not null)
                    {
                        uploadPath = compressedPath;

                        // 压缩后格式可能变成 JPEG，文件名 / MIME 必须与真实内容一致
                        fileName = Path.GetFileName(compressedPath);
                    }
                }

                long size = new FileInfo(uploadPath).Length;
                if (size <= 0)
                {
                    throw new InvalidOperationException("图片为空文件，无法上传");
                }

                if (size > 64L * 1024 * 1024)
                {
                    throw new InvalidOperationException("图片超过 64 MiB，无法上传");
                }

                Exception? lastError = null;
                for (int attempt = 1; attempt <= UploadAttempts; attempt++)
                {
                    try
                    {
                        return await UploadOnceAsync(uploadPath, fileName, key);
                    }
                    catch (Exception ex) when (IsTransientUploadError(ex) && attempt < UploadAttempts)
                    {
                        lastError = ex;
                        AppLog.Error($"上传图片失败（第 {attempt}/{UploadAttempts} 次），准备重试：{fileName}", ex);
                        await Task.Delay(TimeSpan.FromSeconds(attempt * 2));
                    }
                    catch (Exception ex) when (IsTransientUploadError(ex))
                    {
                        lastError = ex;
                    }
                }

                throw new InvalidOperationException(string.Format(
                    Localization.T("AiUploadFailed"), lastError?.Message ?? string.Empty, UploadAttempts), lastError);
            }
            finally
            {
                if (compressedPath is not null)
                {
                    try
                    {
                        File.Delete(compressedPath);
                    }
                    catch
                    {
                        // 临时文件删除失败不影响上传结果
                    }
                }
            }
        }

        /// <summary>单次上传：FileStream + StreamContent 流式发送，避免把整个文件读进内存。</summary>
        private static async Task<string> UploadOnceAsync(string path, string fileName, string key)
        {
            using var cts = new CancellationTokenSource(UploadTimeout);
            using var form = new MultipartFormDataContent();

            var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var fileContent = new StreamContent(stream);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue(GuessImageMime(fileName));
            form.Add(fileContent, "file", fileName);
            form.Add(new StringContent("user_data"), "purpose");

            using var request = new HttpRequestMessage(HttpMethod.Post, FilesEndpoint) { Content = form };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

            using HttpResponseMessage response = await UploadHttp.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            string body = await response.Content.ReadAsStringAsync(cts.Token);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"上传图片失败，HTTP {(int)response.StatusCode}: {Truncate(body, 200)}");
            }

            using JsonDocument document = JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("id", out JsonElement idElement) ||
                idElement.GetString() is not { Length: > 0 } fileId)
            {
                throw new InvalidOperationException("上传图片失败：返回中缺少 file_id");
            }

            return fileId;
        }

        /// <summary>弱网 / 连接被重置等可重试的异常。</summary>
        private static bool IsTransientUploadError(Exception ex) =>
            ex is HttpRequestException or IOException or OperationCanceledException ||
            ex.InnerException is IOException;

        /// <summary>
        /// 把超大图片缩放到最长边 2048 像素后再编码，返回临时文件路径；
        /// 无法解码（GIF / WebP 等）时返回 null，按原图上传。
        /// </summary>
        private static async Task<string?> TryCompressImageAsync(string sourcePath)
        {
            string extension = Path.GetExtension(sourcePath).ToLowerInvariant();
            if (extension is not (".jpg" or ".jpeg" or ".png" or ".bmp"))
            {
                return null;
            }

            try
            {
                StorageFile file = await StorageFile.GetFileFromPathAsync(sourcePath);
                using IRandomAccessStream input = await file.OpenAsync(FileAccessMode.Read);
                BitmapDecoder decoder = await BitmapDecoder.CreateAsync(input);

                double longest = Math.Max(decoder.PixelWidth, decoder.PixelHeight);
                double scale = longest > 2048 ? 2048 / longest : 1;
                uint width = Math.Max(1, (uint)Math.Round(decoder.PixelWidth * scale));
                uint height = Math.Max(1, (uint)Math.Round(decoder.PixelHeight * scale));

                var transform = new BitmapTransform
                {
                    ScaledWidth = width,
                    ScaledHeight = height,
                    InterpolationMode = BitmapInterpolationMode.Fant,
                };

                PixelDataProvider pixels = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage);

                Guid encoderId = extension == ".png" ? BitmapEncoder.PngEncoderId : BitmapEncoder.JpegEncoderId;
                string outputPath = Path.Combine(
                    Path.GetTempPath(),
                    $"wpt-ai-{Guid.NewGuid():N}{(encoderId == BitmapEncoder.PngEncoderId ? ".png" : ".jpg")}");

                using (var output = new InMemoryRandomAccessStream())
                {
                    BitmapEncoder encoder = await BitmapEncoder.CreateAsync(encoderId, output);
                    encoder.SetPixelData(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Premultiplied,
                        width,
                        height,
                        96,
                        96,
                        pixels.DetachPixelData());
                    await encoder.FlushAsync();

                    output.Seek(0);
                    using Stream source = output.AsStreamForRead();
                    using var target = new FileStream(
                        outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                    await source.CopyToAsync(target);
                }

                AppLog.Operation(
                    $"AI 上传：图片过大，已压缩到 {width}×{height}（原图 {decoder.PixelWidth}×{decoder.PixelHeight}）");
                return outputPath;
            }
            catch (Exception ex)
            {
                AppLog.Error("压缩图片失败，改为原图上传", ex);
                return null;
            }
        }

        private static string GuessImageMime(string fileName) =>
            Path.GetExtension(fileName).ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                _ => "image/jpeg",
            };

        private static string RequireKey()
        {
            string key = AiKeyStore.Load();
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new InvalidOperationException(Localization.T("AiNoKey"));
            }

            return key.Trim();
        }

        private static JsonObject Message(string role, string content) => new()
        {
            ["role"] = role,
            ["content"] = content,
        };

        /// <summary>
        /// 发起对话，并在模型请求工具时本地执行、回传结果。
        /// <paramref name="jsonMode"/> 为 true 时要求模型返回 JSON 对象（DeepSeek 的 response_format）。
        /// </summary>
        private static async Task<string> ChatAsync(string key, JsonArray messages, bool useTools, bool jsonMode = false)
        {
            // 不限联网查询轮数：模型不再请求工具时自然会结束
            for (int round = 0; ; round++)
            {
                var payload = new JsonObject
                {
                    ["model"] = Model,
                    ["messages"] = messages.DeepClone(),
                    ["temperature"] = 0.2,
                };

                if (jsonMode)
                {
                    payload["response_format"] = new JsonObject { ["type"] = "json_object" };
                }
                else if (useTools)
                {
                    JsonArray tools = BuildTools(false);
                    if (tools.Count > 0)
                    {
                        payload["tools"] = tools;
                        payload["tool_choice"] = "auto";
                    }
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, ChatEndpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

                // 调试日志：完整记录发给模型的全部消息
                if (AppSettings.IsDebugLogging)
                {
                    AppLog.Debug($"AI 请求（非流式，第 {round + 1} 轮）：{messages.ToJsonString()}");
                }

                using HttpResponseMessage response = await Http.SendAsync(request);
                string body = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException($"HTTP {(int)response.StatusCode}: {Truncate(body, 200)}");
                }

                JsonNode? message = ParseMessage(body);
                if (message is null)
                {
                    throw new InvalidOperationException(Localization.T("AiBadResponse"));
                }

                JsonArray? toolCalls = message["tool_calls"] as JsonArray;
                if (useTools && toolCalls is { Count: > 0 })
                {
                    // 先把带 tool_calls 的 assistant 消息放回历史，再逐条追加工具结果
                    var assistant = Message("assistant", GetNodeText(message["content"]));
                    assistant["tool_calls"] = toolCalls.DeepClone();
                    messages.Add(assistant);

                    foreach (JsonNode? call in toolCalls)
                    {
                        string name = call?["function"]?["name"]?.GetValue<string>() ?? string.Empty;
                        string arguments = call?["function"]?["arguments"]?.GetValue<string>() ?? "{}";
                        string toolResult = await RunToolAsync(key, name, arguments);
                        messages.Add(new JsonObject
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = call?["id"]?.GetValue<string>() ?? string.Empty,
                            ["content"] = toolResult,
                        });

                        if (AppSettings.IsDebugLogging)
                        {
                            AppLog.Debug($"AI 工具调用（{name}）：{arguments}");
                            AppLog.Debug($"AI 工具结果（{name}）：{toolResult}");
                        }
                    }

                    continue;
                }

                string content = GetNodeText(message["content"]);
                messages.Add(Message("assistant", content));

                if (AppSettings.IsDebugLogging)
                {
                    AppLog.Debug($"AI 输出（非流式）：{content}");
                }

                return content;
            }
        }

        /// <summary>思考控制：打开时 reasoning_effort = high，关闭时 none。</summary>
        private static void ApplyThinking(JsonObject payload)
        {
            payload["reasoning_effort"] = AppSettings.AiThinkingEnabled ? "high" : "none";
        }

        /// <summary>一轮流式请求的结果：正文、token 用量与输出速度。</summary>
        private readonly struct StreamOutcome
        {
            public StreamOutcome(
                string text,
                int promptTokens,
                int promptCacheHitTokens,
                int promptCacheMissTokens,
                int completionTokens,
                double tokensPerSecond,
                bool taskFinished)
            {
                Text = text;
                PromptTokens = promptTokens;
                PromptCacheHitTokens = promptCacheHitTokens;
                PromptCacheMissTokens = promptCacheMissTokens;
                CompletionTokens = completionTokens;
                TokensPerSecond = tokensPerSecond;
                TaskFinished = taskFinished;
            }

            public string Text { get; }

            public int PromptTokens { get; }

            public int PromptCacheHitTokens { get; }

            public int PromptCacheMissTokens { get; }

            public int CompletionTokens { get; }

            public double TokensPerSecond { get; }

            /// <summary>Agent 模式是否调用了 finish_task（问答模式恒为 true）。</summary>
            public bool TaskFinished { get; }
        }

        /// <summary>流式对话：逐段回调文本；模型请求工具时本地执行后继续。返回正文与用量统计。</summary>
        private static async Task<StreamOutcome> ChatStreamAsync(
            string key,
            JsonArray messages,
            string model,
            bool useTools,
            Action<string>? onDelta,
            Action<string>? onReasoning,
            Action<string>? onTool,
            AiAgentCallbacks? agent = null,
            CancellationToken cancellationToken = default)
        {
            // 三种模式都不限制工具调用与联网查询次数，由模型自行决定何时结束
            bool agentMode = agent is { Mode: not AiChatMode.Qa };

            // Agent 模式的任务完成标志：模型调用 finish_task 后置位（问答模式视为已完成）
            bool taskFinished = !agentMode;

            // 一轮对话可能包含多次“工具调用 → 再请求”，用量与消耗需要累加
            int totalPromptTokens = 0;
            int totalCacheHitTokens = 0;
            int totalCacheMissTokens = 0;
            int totalCompletionTokens = 0;

            for (int round = 0; ; round++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var payload = new JsonObject
                {
                    ["model"] = model,
                    ["messages"] = messages.DeepClone(),
                    ["temperature"] = 0.2,
                    ["stream"] = true,
                    // 让流末尾带回 usage（token 用量），用于显示输出统计
                    ["stream_options"] = new JsonObject { ["include_usage"] = true },
                };

                ApplyThinking(payload);

                if (useTools)
                {
                    JsonArray tools = BuildTools(agentMode);
                    if (tools.Count > 0)
                    {
                        payload["tools"] = tools;
                        payload["tool_choice"] = "auto";
                    }
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, ChatEndpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

                // 调试日志：完整记录本轮发给模型的全部消息（含历史、系统提示、工具结果）
                if (AppSettings.IsDebugLogging)
                {
                    AppLog.Debug($"AI 请求（第 {round + 1} 轮，model={model}）：{messages.ToJsonString()}");
                }

                using HttpResponseMessage response = await Http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    string errorBody = await response.Content.ReadAsStringAsync();
                    throw new InvalidOperationException($"HTTP {(int)response.StatusCode}: {Truncate(errorBody, 200)}");
                }

                var content = new StringBuilder();
                var reasoningText = new StringBuilder();
                var toolCalls = new SortedDictionary<int, ToolCallBuffer>();

                // 只统计「正文输出」这段时间，工具调用 / 排队等待不计入速度
                var generation = new Stopwatch();
                bool firstDelta = false;
                int promptTokens = 0;
                int promptCacheHitTokens = 0;
                int promptCacheMissTokens = 0;
                int completionTokens = 0;

                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var reader = new StreamReader(stream);

                while (await reader.ReadLineAsync(cancellationToken) is { } line)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string data = line[5..].Trim();
                    if (data.Length == 0)
                    {
                        continue;
                    }

                    if (data == "[DONE]")
                    {
                        break;
                    }

                    JsonNode? node;
                    try
                    {
                        node = JsonNode.Parse(data);
                    }
                    catch
                    {
                        continue;
                    }

                    // usage 出现在 choices 为空的那个尾部片段里，必须在读取 delta 之前解析
                    if (node?["usage"] is JsonNode usage)
                    {
                        promptTokens = usage["prompt_tokens"]?.GetValue<int>() ?? promptTokens;
                        promptCacheHitTokens = usage["prompt_cache_hit_tokens"]?.GetValue<int>()
                            ?? promptCacheHitTokens;
                        promptCacheMissTokens = usage["prompt_cache_miss_tokens"]?.GetValue<int>()
                            ?? promptCacheMissTokens;
                        completionTokens = usage["completion_tokens"]?.GetValue<int>() ?? completionTokens;
                    }

                    // 部分服务会在结尾发送 choices 为空数组的片段，直接取 [0] 会抛越界
                    JsonNode? delta = node?["choices"] is JsonArray { Count: > 0 } choices
                        ? choices[0]?["delta"]
                        : null;
                    if (delta is null)
                    {
                        continue;
                    }

                    string piece = GetNodeText(delta["content"]);
                    if (piece.Length > 0)
                    {
                        if (!firstDelta)
                        {
                            firstDelta = true;
                            generation.Start();
                        }

                        content.Append(piece);
                        onDelta?.Invoke(piece);
                    }

                    // DeepSeek 推理模型把思考过程放在 reasoning_content 里，单独回调给界面
                    string reasoningPiece = GetNodeText(delta["reasoning_content"]);
                    if (reasoningPiece.Length == 0)
                    {
                        reasoningPiece = GetNodeText(delta["reasoning"]);
                    }

                    if (reasoningPiece.Length > 0)
                    {
                        reasoningText.Append(reasoningPiece);
                        onReasoning?.Invoke(reasoningPiece);
                    }

                    if (delta["tool_calls"] is JsonArray calls)
                    {
                        foreach (JsonNode? call in calls)
                        {
                            if (call is null)
                            {
                                continue;
                            }

                            int index = call["index"]?.GetValue<int>() ?? 0;
                            if (!toolCalls.TryGetValue(index, out ToolCallBuffer? buffer))
                            {
                                buffer = new ToolCallBuffer();
                                toolCalls[index] = buffer;
                            }

                            buffer.Id ??= call["id"]?.GetValue<string>();
                            buffer.Name ??= call["function"]?["name"]?.GetValue<string>();
                            buffer.Arguments.Append(call["function"]?["arguments"]?.GetValue<string>() ?? string.Empty);
                        }
                    }
                }

                generation.Stop();

                totalPromptTokens += promptTokens;
                totalCacheHitTokens += promptCacheHitTokens;
                totalCacheMissTokens += promptCacheMissTokens;
                totalCompletionTokens += completionTokens;

                // 调试日志：记录本轮模型的推理过程与输出全文
                if (AppSettings.IsDebugLogging)
                {
                    if (reasoningText.Length > 0)
                    {
                        AppLog.Debug($"AI 推理过程（第 {round + 1} 轮）：{reasoningText}");
                    }

                    if (content.Length > 0)
                    {
                        AppLog.Debug($"AI 输出（第 {round + 1} 轮）：{content}");
                    }
                }

                // 模型想调用联网工具：把这一轮的工具调用拼完整，执行后继续下一轮
                if (useTools && toolCalls.Count > 0)
                {
                    var assistant = Message("assistant", content.ToString());
                    var callsArray = new JsonArray();

                    foreach (ToolCallBuffer buffer in toolCalls.Values)
                    {
                        callsArray.Add(new JsonObject
                        {
                            ["id"] = buffer.Id ?? string.Empty,
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = buffer.Name ?? string.Empty,
                                ["arguments"] = buffer.Arguments.ToString(),
                            },
                        });
                    }

                    assistant["tool_calls"] = callsArray;
                    messages.Add(assistant);

                    foreach (ToolCallBuffer buffer in toolCalls.Values)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string toolArgs = buffer.Arguments.ToString();
                        string toolName = buffer.Name ?? string.Empty;
                        string callId = string.IsNullOrEmpty(buffer.Id)
                            ? Guid.NewGuid().ToString("N")
                            : buffer.Id;
                        bool isAgentTool = agentMode && IsAgentTool(toolName);

                        if (!isAgentTool)
                        {
                            onTool?.Invoke(BuildToolHint(toolName, toolArgs));
                        }

                        if (AppSettings.IsDebugLogging)
                        {
                            AppLog.Debug($"AI 工具调用（{toolName}）：{toolArgs}");
                        }

                        string toolResult;
                        if (isAgentTool)
                        {
                            toolResult = await RunAgentToolAsync(toolName, toolArgs, callId, agent!);
                            if (toolName == "finish_task")
                            {
                                taskFinished = true;
                            }
                        }
                        else
                        {
                            toolResult = await RunToolAsync(key, toolName, toolArgs);
                        }

                        messages.Add(new JsonObject
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = buffer.Id ?? string.Empty,
                            ["content"] = toolResult,
                        });

                        if (AppSettings.IsDebugLogging)
                        {
                            AppLog.Debug($"AI 工具结果（{toolName}）：{toolResult}");
                        }
                    }

                    continue;
                }

                string answer = content.ToString();
                messages.Add(Message("assistant", answer));

                // 接口没给 usage 时按字符粗略估算，保证统计信息可用
                int tokens = totalCompletionTokens > 0
                    ? totalCompletionTokens
                    : EstimateTokens(answer);
                double seconds = generation.Elapsed.TotalSeconds;
                double speed = seconds > 0.2 ? tokens / seconds : 0;

                if (AppSettings.IsDebugLogging)
                {
                    AppLog.Debug($"AI 用量：prompt={promptTokens}, completion={tokens}, 输出用时={seconds:0.00}s, 速度={speed:0.0} tok/s");
                }

                return new StreamOutcome(
                    answer,
                    totalPromptTokens,
                    totalCacheHitTokens,
                    totalCacheMissTokens,
                    tokens,
                    speed,
                    taskFinished);
            }
        }

        /// <summary>按字符估算 token 数（中文约 0.6 token/字，其余约 4 字符 1 token）。</summary>
        private static int EstimateTokens(string text)
        {
            int cjk = 0;
            int other = 0;
            foreach (char c in text)
            {
                if (c >= 0x2E80)
                {
                    cjk++;
                }
                else
                {
                    other++;
                }
            }

            return (int)Math.Round(cjk * 0.6 + other / 4.0);
        }

        /// <summary>流式返回中按 index 累积的工具调用。</summary>
        private sealed class ToolCallBuffer
        {
            public string? Id { get; set; }

            public string? Name { get; set; }

            public StringBuilder Arguments { get; } = new();
        }

        /// <summary>联网工具调用前的小字提示文案。</summary>
        private static string BuildToolHint(string name, string arguments)
        {
            string target = string.Empty;
            try
            {
                JsonNode? args = JsonNode.Parse(arguments);
                target = name == "web_search"
                    ? args?["query"]?.GetValue<string>() ?? string.Empty
                    : args?["url"]?.GetValue<string>() ?? string.Empty;
            }
            catch
            {
                // 参数解析失败时退回通用文案
            }

            string template = Localization.T(name == "web_search" ? "AiWebSearching" : "AiWebFetching");
            return target.Length == 0 ? template.Replace("{0}", "…") : string.Format(template, target);
        }

        /// <summary>安全读取节点文本（模型可能返回 null 或非字符串）。</summary>
        private static string GetNodeText(JsonNode? node)
        {
            if (node is null)
            {
                return string.Empty;
            }

            try
            {
                return node.GetValue<string>() ?? string.Empty;
            }
            catch
            {
                return node.ToString();
            }
        }

        private static JsonNode? ParseMessage(string body)
        {
            try
            {
                return JsonNode.Parse(body)?["choices"] is JsonArray { Count: > 0 } choices
                    ? choices[0]?["message"]
                    : null;
            }
            catch
            {
                return null;
            }
        }

        // ------------------------------------------------------------------
        // Agent 本地工具
        // ------------------------------------------------------------------

        private const int AgentOutputLimit = 20000;

        private static bool IsAgentTool(string name) =>
            name is "run_powershell" or "read_file" or "write_file" or "show_user" or "finish_task"
                or "file_list" or "file_create" or "file_copy" or "file_delete"
                or "file_rename" or "file_compress" or "file_extract"
                or "file_unlock" or "file_protect" or "file_list_streams"
                or "driver_terminate_process" or "driver_set_frozen" or "driver_set_protected"
                or "driver_query_handles" or "driver_close_handle"
                or "memory_read" or "memory_write" or "memory_search" or "memory_regions"
                or "driver_call";

        private static async Task<string> RunAgentToolAsync(
            string name, string arguments, string callId, AiAgentCallbacks agent)
        {
            JsonNode? args;
            try
            {
                args = string.IsNullOrWhiteSpace(arguments) ? null : JsonNode.Parse(arguments);
            }
            catch (Exception ex)
            {
                return "工具参数不是合法 JSON：" + ex.Message;
            }

            try
            {
                switch (name)
                {
                    case "show_user":
                    {
                        string message = GetNodeText(args?["message"]).Trim();
                        if (message.Length == 0)
                        {
                            return "message 不能为空";
                        }

                        agent.ShowUser?.Invoke(message);
                        return "已向用户展示该进度。";
                    }

                    case "finish_task":
                    {
                        string summary = GetNodeText(args?["summary"]).Trim();
                        if (summary.Length > 0)
                        {
                            agent.ShowUser?.Invoke(summary);
                        }

                        return "任务完成标志已记录。";
                    }

                    case "read_file":
                        return await RunReadFileAsync(callId, GetNodeText(args?["path"]).Trim(), agent);

                    case "write_file":
                        return await RunWriteFileAsync(
                            callId,
                            GetNodeText(args?["path"]).Trim(),
                            GetNodeText(args?["content"]),
                            agent);

                    case "run_powershell":
                        return await RunPowerShellAsync(
                            callId,
                            GetNodeText(args?["command"]),
                            ParseTimeout(args),
                            agent);

                    case "file_list":
                        return await RunFileListAsync(
                            callId, GetNodeText(args?["path"]).Trim(), agent);

                    case "file_create":
                        return await RunFileCreateAsync(
                            callId,
                            GetNodeText(args?["path"]).Trim(),
                            ParseBool(args, "directory", false),
                            ParseBool(args, "use_kernel", false),
                            agent);

                    case "file_copy":
                        return await RunFileCopyAsync(
                            callId,
                            ParseStringList(args?["sources"]),
                            GetNodeText(args?["destination"]).Trim(),
                            ParseBool(args, "move", false),
                            ParseBool(args, "overwrite", false),
                            ParseBool(args, "use_kernel", false),
                            agent);

                    case "file_delete":
                        return await RunFileDeleteAsync(
                            callId,
                            ParseStringList(args?["paths"]),
                            ParseBool(args, "use_kernel", false),
                            agent);

                    case "file_rename":
                        return await RunFileRenameAsync(
                            callId,
                            GetNodeText(args?["path"]).Trim(),
                            GetNodeText(args?["new_name"]).Trim(),
                            agent);

                    case "file_compress":
                        return await RunFileCompressAsync(
                            callId,
                            ParseStringList(args?["sources"]),
                            GetNodeText(args?["archive_path"]).Trim(),
                            GetNodeText(args?["format"]).Trim(),
                            ParseInt(args, "level", 5),
                            GetNodeText(args?["method"]).Trim(),
                            agent);

                    case "file_extract":
                        return await RunFileExtractAsync(
                            callId,
                            GetNodeText(args?["archive_path"]).Trim(),
                            GetNodeText(args?["destination"]).Trim(),
                            agent);

                    case "file_unlock":
                        return await RunFileUnlockAsync(
                            callId, GetNodeText(args?["path"]).Trim(), agent);

                    case "file_protect":
                        return await RunFileProtectAsync(
                            callId,
                            GetNodeText(args?["path"]).Trim(),
                            ParseBool(args, "protect", true),
                            agent);

                    case "file_list_streams":
                        return await RunFileListStreamsAsync(
                            callId, GetNodeText(args?["path"]).Trim(), agent);

                    case "driver_terminate_process":
                        return await RunDriverTerminateAsync(callId, args, agent);

                    case "driver_set_frozen":
                        return await RunDriverSetFrozenAsync(callId, args, agent);

                    case "driver_set_protected":
                        return await RunDriverSetProtectedAsync(callId, args, agent);

                    case "driver_query_handles":
                        return await RunDriverQueryHandlesAsync(callId, args, agent);

                    case "driver_close_handle":
                        return await RunDriverCloseHandleAsync(callId, args, agent);

                    case "memory_read":
                        return await RunMemoryReadAsync(callId, args, agent);

                    case "memory_write":
                        return await RunMemoryWriteAsync(callId, args, agent);

                    case "memory_search":
                        return await RunMemorySearchAsync(callId, args, agent);

                    case "memory_regions":
                        return await RunMemoryRegionsAsync(callId, args, agent);

                    case "driver_call":
                        return await RunDriverCallAsync(callId, args, agent);

                    default:
                        return "未知工具：" + name;
                }
            }
            catch (Exception ex)
            {
                AppLog.Error($"Agent 工具执行失败：{name}", ex);
                SafeStepFinished(agent, callId, false);
                return $"工具执行失败：{ex.Message}";
            }
        }

        private static int ParseTimeout(JsonNode? args)
        {
            int timeout = 5000;
            try
            {
                if (args?["timeout_ms"] is JsonValue value && value.TryGetValue(out int parsed))
                {
                    timeout = parsed;
                }
            }
            catch
            {
                // 参数类型不对时使用默认超时
            }

            return Math.Clamp(timeout, 1000, 120000);
        }

        // ------------------------------------------------------------------
        // 内核驱动工具（仅高级模式可用）
        // ------------------------------------------------------------------

        /// <summary>解析进程 ID，非法时返回 0。</summary>
        private static uint ParseProcessId(JsonNode? args)
        {
            string raw = GetNodeText(args?["pid"]).Trim();
            return uint.TryParse(raw, out uint pid) ? pid : 0;
        }

        private static bool ParseBool(JsonNode? args, string name, bool fallback)
        {
            if (args?[name] is not JsonValue value)
            {
                return fallback;
            }

            if (value.TryGetValue(out bool parsed))
            {
                return parsed;
            }

            return bool.TryParse(GetNodeText(value).Trim(), out bool text) ? text : fallback;
        }

        private static int ParseInt(JsonNode? args, string name, int fallback)
        {
            if (args?[name] is not JsonValue value)
            {
                return fallback;
            }

            if (value.TryGetValue(out int parsed))
            {
                return parsed;
            }

            return int.TryParse(GetNodeText(value).Trim(), out int text) ? text : fallback;
        }

        private static List<string> ParseStringList(JsonNode? node)
        {
            var result = new List<string>();
            if (node is JsonArray array)
            {
                foreach (JsonNode? item in array)
                {
                    string text = GetNodeText(item).Trim();
                    if (text.Length > 0)
                    {
                        result.Add(text);
                    }
                }
            }
            else
            {
                string text = GetNodeText(node).Trim();
                if (text.Length > 0)
                {
                    result.Add(text);
                }
            }

            return result;
        }

        private static ulong ParseHandle(JsonNode? node)
        {
            string raw = GetNodeText(node).Trim();
            if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return ulong.TryParse(
                    raw[2..],
                    System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out ulong hex)
                    ? hex
                    : 0;
            }

            return ulong.TryParse(raw, out ulong value) ? value : 0;
        }

        private static ProcessKillMethod ParseKillMethod(JsonNode? args)
        {
            int method = 0;
            if (args?["method"] is JsonValue value && !value.TryGetValue(out method))
            {
                int.TryParse(GetNodeText(value), out method);
            }

            return method switch
            {
                1 => ProcessKillMethod.PsTerminateProcess,
                2 => ProcessKillMethod.PspTerminateProcess,
                _ => ProcessKillMethod.ZwTerminateProcess,
            };
        }

        /// <summary>驱动前置检查：高级模式 + 驱动运行中；未加载时请界面提示用户加载。</summary>
        private static async Task<string?> PrepareDriverAsync(AiAgentCallbacks agent)
        {
            if (!AppSettings.AdvancedMode)
            {
                return Localization.T("AiDriverAdvancedRequired");
            }

            if (DriverClient.IsDriverRunning())
            {
                return null;
            }

            // 绝不自动加载驱动：必须由用户在界面上确认
            if (agent.EnsureDriverAsync is null)
            {
                return Localization.T("AiDriverNotLoaded");
            }

            return await agent.EnsureDriverAsync()
                ? null
                : Localization.T("AiDriverLoadDeclined");
        }

        /// <summary>询问批准模式下，执行驱动操作前请用户确认。</summary>
        private static async Task<bool> ConfirmDriverActionAsync(
            AiAgentCallbacks agent, string title, string message, string detail)
        {
            if (agent.Mode != AiChatMode.AgentAsk || agent.ConfirmAsync is null)
            {
                return true;
            }

            return await agent.ConfirmAsync(title, message, detail);
        }

        private static string DriverFailureText(string action, DriverCallState state, int status)
        {
            return state == DriverCallState.NotLoaded
                ? Localization.T("AiDriverNotLoaded")
                : string.Format(Localization.T("AiDriverFailed"), action, status);
        }

        /// <summary>输出结果并结束步骤，返回给模型的文本。</summary>
        private static string FinishDriverStep(
            AiAgentCallbacks agent, string callId, string action, DriverCallState state, int status)
        {
            if (state == DriverCallState.Success)
            {
                string done = string.Format(Localization.T("AiDriverDone"), action);
                SafeStepOutput(agent, callId, done);
                SafeStepFinished(agent, callId, true);
                return done;
            }

            string failed = DriverFailureText(action, state, status);
            SafeStepOutput(agent, callId, failed);
            SafeStepFinished(agent, callId, false);
            return failed;
        }

        private static async Task<string> RunDriverTerminateAsync(
            string callId, JsonNode? args, AiAgentCallbacks agent)
        {
            uint pid = ParseProcessId(args);
            if (pid == 0)
            {
                return "缺少或非法的进程 ID（pid）";
            }

            ProcessKillMethod method = ParseKillMethod(args);
            string action = $"PID {pid}（{method}）";
            SafeStepStarted(
                agent,
                callId,
                "driver",
                string.Format(Localization.T("AiDriverTerminateHeader"), pid, method));

            string? error = await PrepareDriverAsync(agent);
            if (error is not null)
            {
                SafeStepOutput(agent, callId, error);
                SafeStepFinished(agent, callId, false);
                return error;
            }

            if (!await ConfirmDriverActionAsync(
                    agent,
                    Localization.T("AiDriverConfirmTerminateTitle"),
                    string.Format(Localization.T("AiDriverConfirmTerminateMessage"), pid, method),
                    string.Empty))
            {
                SafeStepFinished(agent, callId, false);
                return Localization.T("AiAgentRejected");
            }

            (DriverCallState state, int status) = await Task.Run(() =>
            {
                DriverCallState callState = DriverClient.TerminateProcess(pid, method, out int result);
                return (callState, result);
            });

            AppLog.Operation(state == DriverCallState.Success
                ? $"AI 内核结束进程：PID {pid}（{method}）"
                : $"AI 内核结束进程失败：PID {pid}（{method}），状态 0x{status:X8}");

            return FinishDriverStep(agent, callId, action, state, status);
        }

        private static async Task<string> RunDriverSetFrozenAsync(
            string callId, JsonNode? args, AiAgentCallbacks agent)
        {
            uint pid = ParseProcessId(args);
            if (pid == 0)
            {
                return "缺少或非法的进程 ID（pid）";
            }

            bool freeze = ParseBool(args, "freeze", true);
            string action = Localization.T(freeze ? "AiDriverActionFreeze" : "AiDriverActionThaw");
            SafeStepStarted(
                agent,
                callId,
                "driver",
                string.Format(Localization.T("AiDriverFreezeHeader"), action, pid));

            string? error = await PrepareDriverAsync(agent);
            if (error is not null)
            {
                SafeStepOutput(agent, callId, error);
                SafeStepFinished(agent, callId, false);
                return error;
            }

            if (!await ConfirmDriverActionAsync(
                    agent,
                    string.Format(Localization.T("AiDriverConfirmFreezeTitle"), action),
                    string.Format(Localization.T("AiDriverConfirmFreezeMessage"), action, pid),
                    string.Empty))
            {
                SafeStepFinished(agent, callId, false);
                return Localization.T("AiAgentRejected");
            }

            (DriverCallState state, int status) = await Task.Run(() =>
            {
                DriverCallState callState = DriverClient.SetFrozen(pid, freeze, out int result);
                return (callState, result);
            });

            AppLog.Operation(state == DriverCallState.Success
                ? $"AI 内核{(freeze ? "冻结" : "解冻")}进程：PID {pid}"
                : $"AI 内核{(freeze ? "冻结" : "解冻")}进程失败：PID {pid}，状态 0x{status:X8}");

            return FinishDriverStep(agent, callId, $"{action} PID {pid}", state, status);
        }

        private static async Task<string> RunDriverSetProtectedAsync(
            string callId, JsonNode? args, AiAgentCallbacks agent)
        {
            uint pid = ParseProcessId(args);
            if (pid == 0)
            {
                return "缺少或非法的进程 ID（pid）";
            }

            bool protect = ParseBool(args, "protect", true);
            string action = Localization.T(protect ? "AiDriverActionProtect" : "AiDriverActionUnprotect");
            SafeStepStarted(
                agent,
                callId,
                "driver",
                string.Format(Localization.T("AiDriverProtectHeader"), action, pid));

            string? error = await PrepareDriverAsync(agent);
            if (error is not null)
            {
                SafeStepOutput(agent, callId, error);
                SafeStepFinished(agent, callId, false);
                return error;
            }

            if (!await ConfirmDriverActionAsync(
                    agent,
                    string.Format(Localization.T("AiDriverConfirmProtectTitle"), action),
                    string.Format(Localization.T("AiDriverConfirmProtectMessage"), action, pid),
                    string.Empty))
            {
                SafeStepFinished(agent, callId, false);
                return Localization.T("AiAgentRejected");
            }

            (DriverCallState state, int status) = await Task.Run(() =>
            {
                DriverCallState callState = DriverClient.SetProtected(pid, protect, out int result);
                return (callState, result);
            });

            AppLog.Operation(state == DriverCallState.Success
                ? $"AI {action}进程：PID {pid}"
                : $"AI {action}进程失败：PID {pid}，状态 0x{status:X8}");

            return FinishDriverStep(agent, callId, $"{action} PID {pid}", state, status);
        }

        private static async Task<string> RunDriverQueryHandlesAsync(
            string callId, JsonNode? args, AiAgentCallbacks agent)
        {
            uint pid = ParseProcessId(args);
            if (pid == 0)
            {
                return "缺少或非法的进程 ID（pid）";
            }

            bool heldByProcess = ParseBool(args, "held_by_process", true);
            SafeStepStarted(
                agent,
                callId,
                "driver",
                string.Format(Localization.T("AiDriverQueryHandlesHeader"), pid));

            string? error = await PrepareDriverAsync(agent);
            if (error is not null)
            {
                SafeStepOutput(agent, callId, error);
                SafeStepFinished(agent, callId, false);
                return error;
            }

            (DriverCallState state, List<ProcessHandleEntry> entries, uint total, int status) =
                await Task.Run(() =>
                {
                    DriverCallState callState = DriverClient.QueryHandles(
                        pid, heldByProcess, out List<ProcessHandleEntry> list, out uint count, out int result);
                    return (callState, list, count, result);
                });

            if (state != DriverCallState.Success)
            {
                string failed = DriverFailureText("查询句柄", state, status);
                SafeStepOutput(agent, callId, failed);
                SafeStepFinished(agent, callId, false);
                return failed;
            }

            var builder = new StringBuilder();
            builder.AppendLine(heldByProcess
                ? $"PID {pid} 持有的句柄共 {total} 个："
                : $"指向 PID {pid} 的句柄共 {total} 个：");

            int shown = Math.Min(entries.Count, 100);
            for (int index = 0; index < shown; index++)
            {
                ProcessHandleEntry entry = entries[index];
                builder.AppendLine(
                    $"{index + 1}. 句柄 0x{entry.HandleValue:X} | 类型 {entry.TypeName} | " +
                    $"对象 {entry.ObjectText} | 持有者 PID {entry.OwnerProcessId}（{entry.ProcessName}）");
            }

            if (entries.Count > shown)
            {
                builder.AppendLine($"…（仅显示前 {shown} 个）");
            }

            string result = Truncate(builder.ToString().TrimEnd(), AgentOutputLimit);
            SafeStepOutput(agent, callId, result);
            SafeStepFinished(agent, callId, true);
            return result;
        }

        private static async Task<string> RunDriverCloseHandleAsync(
            string callId, JsonNode? args, AiAgentCallbacks agent)
        {
            uint pid = ParseProcessId(args);
            ulong handle = ParseHandle(args?["handle"]);
            if (pid == 0 || handle == 0)
            {
                return "缺少或非法的 pid / handle";
            }

            SafeStepStarted(
                agent,
                callId,
                "driver",
                string.Format(Localization.T("AiDriverCloseHandleHeader"), pid, handle));

            string? error = await PrepareDriverAsync(agent);
            if (error is not null)
            {
                SafeStepOutput(agent, callId, error);
                SafeStepFinished(agent, callId, false);
                return error;
            }

            if (!await ConfirmDriverActionAsync(
                    agent,
                    Localization.T("AiDriverConfirmCloseHandleTitle"),
                    string.Format(Localization.T("AiDriverConfirmCloseHandleMessage"), pid, handle),
                    string.Empty))
            {
                SafeStepFinished(agent, callId, false);
                return Localization.T("AiAgentRejected");
            }

            (DriverCallState state, int status) = await Task.Run(() =>
            {
                DriverCallState callState = DriverClient.CloseHandle(pid, handle, out int result);
                return (callState, result);
            });

            AppLog.Operation(state == DriverCallState.Success
                ? $"AI 废除句柄：PID {pid}，句柄 0x{handle:X}"
                : $"AI 废除句柄失败：PID {pid}，句柄 0x{handle:X}，状态 0x{status:X8}");

            return FinishDriverStep(agent, callId, $"PID {pid} 的句柄 0x{handle:X}", state, status);
        }

        // ------------------------------------------------------------------
        // 内存工具：读取 / 写入 / 搜索 / 枚举区域（需要内核驱动）
        // ------------------------------------------------------------------

        /// <summary>解析地址参数：支持 0x 开头的十六进制或十进制。</summary>
        private static ulong ParseAddress(JsonNode? args)
        {
            string text = GetNodeText(args?["address"]).Trim();
            if (text.Length == 0)
            {
                return 0;
            }

            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return ulong.TryParse(
                    text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hex)
                    ? hex
                    : 0;
            }

            return ulong.TryParse(
                text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong value)
                ? value
                : 0;
        }

        /// <summary>解析十六进制字节串（允许空格、逗号、0x 前缀，长度必须为偶数）。</summary>
        internal static bool TryParseHexBytes(string? text, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            var digits = new StringBuilder(text.Length);
            foreach (char value in text)
            {
                if (char.IsWhiteSpace(value) || value == ',' || value == '-')
                {
                    continue;
                }

                if (!Uri.IsHexDigit(value))
                {
                    return false;
                }

                digits.Append(value);
            }

            if (digits.Length == 0 || digits.Length % 2 != 0)
            {
                return false;
            }

            bytes = new byte[digits.Length / 2];
            for (int index = 0; index < bytes.Length; index++)
            {
                bytes[index] = Convert.ToByte(digits.ToString(index * 2, 2), 16);
            }

            return true;
        }

        /// <summary>格式化为十六进制转储（每行 16 字节，带 ASCII 预览）。</summary>
        private static string FormatMemoryDump(ulong address, byte[] buffer, int length)
        {
            var builder = new StringBuilder();

            for (int offset = 0; offset < length; offset += 16)
            {
                int count = Math.Min(16, length - offset);
                builder.Append("0x").Append((address + (ulong)offset).ToString("X16")).Append("  ");

                for (int index = 0; index < 16; index++)
                {
                    builder.Append(index < count
                        ? buffer[offset + index].ToString("X2")
                        : "  ");
                    builder.Append(index == 7 ? "  " : " ");
                }

                builder.Append(" |");
                for (int index = 0; index < count; index++)
                {
                    byte value = buffer[offset + index];
                    builder.Append(value is >= 0x20 and <= 0x7E ? (char)value : '.');
                }

                builder.Append("|\n");
            }

            return builder.ToString().TrimEnd('\n');
        }

        private static string FormatHexPreview(byte[] data, int limit)
        {
            int count = Math.Min(data.Length, limit);
            var builder = new StringBuilder(count * 3 + 8);

            for (int index = 0; index < count; index++)
            {
                if (index > 0)
                {
                    builder.Append(' ');
                }

                builder.Append(data[index].ToString("X2"));
            }

            if (data.Length > count)
            {
                builder.Append(" …");
            }

            return builder.ToString();
        }

        /// <summary>把字节数换算成可读单位。</summary>
        private static string FormatMemorySize(ulong bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double value = bytes;
            int unit = 0;

            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }

            return unit == 0
                ? $"{bytes} B"
                : string.Format(CultureInfo.InvariantCulture, "{0:0.#} {1}", value, units[unit]);
        }

        /// <summary>通用驱动调用：op 为 DriverClient 的公开静态方法名，params 为参数对象。</summary>
        private static async Task<string> RunDriverCallAsync(
            string callId, JsonNode? args, AiAgentCallbacks agent)
        {
            string operation = GetNodeText(args?["op"]).Trim();
            if (operation.Length == 0)
            {
                return Localization.T("AiDriverCallOpMissing");
            }

            SafeStepStarted(
                agent,
                callId,
                "driver",
                string.Format(Localization.T("AiDriverCallHeader"), operation));

            string? error = await PrepareDriverAsync(agent);
            if (error is not null)
            {
                SafeStepOutput(agent, callId, error);
                SafeStepFinished(agent, callId, false);
                return error;
            }

            JsonObject? parameters = args?["params"] as JsonObject;
            string preview = parameters?.ToJsonString() ?? "{}";

            if (!await ConfirmDriverActionAsync(
                    agent,
                    Localization.T("AiDriverCallConfirmTitle"),
                    string.Format(Localization.T("AiDriverCallConfirmMessage"), operation),
                    preview))
            {
                SafeStepFinished(agent, callId, false);
                return Localization.T("AiAgentRejected");
            }

            (bool success, string text) = await DriverToolCatalog.InvokeAsync(
                operation, parameters);

            AppLog.Operation($"AI 驱动调用：{operation}，{(success ? "成功" : "失败")}");
            SafeStepOutput(agent, callId, Truncate(text, AgentOutputLimit));
            SafeStepFinished(agent, callId, success);
            return text;
        }

        private static async Task<string> RunMemoryReadAsync(
            string callId, JsonNode? args, AiAgentCallbacks agent)
        {
            uint pid = ParseProcessId(args);
            if (pid == 0)
            {
                return "缺少或非法的进程 ID（pid）";
            }

            ulong address = ParseAddress(args);
            if (address == 0)
            {
                return Localization.T("AiMemoryAddressInvalid");
            }

            int length = Math.Clamp(ParseInt(args, "length", 256), 1, 4096);

            SafeStepStarted(
                agent,
                callId,
                "read",
                string.Format(Localization.T("AiMemoryReadHeader"), pid, address, length));

            string? error = await PrepareDriverAsync(agent);
            if (error is not null)
            {
                SafeStepOutput(agent, callId, error);
                SafeStepFinished(agent, callId, false);
                return error;
            }

            (DriverCallState state, byte[] buffer, int read, int status) = await Task.Run(() =>
            {
                DriverCallState callState = DriverClient.ReadMemory(
                    pid, address, length, out byte[] data, out int count, out int result);
                return (callState, data, count, result);
            });

            if (state != DriverCallState.Success)
            {
                string failed = DriverFailureText(
                    string.Format(Localization.T("AiMemoryReadAction"), pid, address), state, status);
                SafeStepOutput(agent, callId, failed);
                SafeStepFinished(agent, callId, false);
                return failed;
            }

            string text = FormatMemoryDump(address, buffer, length) + "\n" +
                string.Format(Localization.T("AiMemoryReadSummary"), read, length);
            SafeStepOutput(agent, callId, Truncate(text, AgentOutputLimit));
            SafeStepFinished(agent, callId, true);
            return text;
        }

        private static async Task<string> RunMemoryWriteAsync(
            string callId, JsonNode? args, AiAgentCallbacks agent)
        {
            uint pid = ParseProcessId(args);
            if (pid == 0)
            {
                return "缺少或非法的进程 ID（pid）";
            }

            ulong address = ParseAddress(args);
            if (address == 0)
            {
                return Localization.T("AiMemoryAddressInvalid");
            }

            if (!TryParseHexBytes(GetNodeText(args?["data"]), out byte[] data)
                || data.Length > 4096)
            {
                return Localization.T("AiMemoryDataInvalid");
            }

            SafeStepStarted(
                agent,
                callId,
                "write",
                string.Format(Localization.T("AiMemoryWriteHeader"), pid, address, data.Length));

            string? error = await PrepareDriverAsync(agent);
            if (error is not null)
            {
                SafeStepOutput(agent, callId, error);
                SafeStepFinished(agent, callId, false);
                return error;
            }

            if (!await ConfirmDriverActionAsync(
                    agent,
                    Localization.T("AiMemoryConfirmWriteTitle"),
                    string.Format(
                        Localization.T("AiMemoryConfirmWriteMessage"), pid, address, data.Length),
                    $"0x{address:X16}\n{FormatHexPreview(data, 64)}"))
            {
                SafeStepFinished(agent, callId, false);
                return Localization.T("AiAgentRejected");
            }

            (DriverCallState state, int written, int status) = await Task.Run(() =>
            {
                DriverCallState callState = DriverClient.WriteMemory(
                    pid, address, data, out int count, out int result);
                return (callState, count, result);
            });

            if (state != DriverCallState.Success || written != data.Length)
            {
                string failed = DriverFailureText(
                    string.Format(Localization.T("AiMemoryWriteAction"), pid, address), state, status);
                SafeStepOutput(agent, callId, failed);
                SafeStepFinished(agent, callId, false);
                return failed;
            }

            // 写后读回校验，确认目标内存确实被修改
            byte[] readBack = await Task.Run(() =>
            {
                DriverClient.ReadMemory(pid, address, data.Length, out byte[] buffer, out _, out _);
                return buffer;
            });

            bool verified = readBack.Length >= data.Length
                && readBack.AsSpan(0, data.Length).SequenceEqual(data);
            string done = verified
                ? string.Format(Localization.T("AiMemoryWriteDone"), written)
                : string.Format(Localization.T("AiMemoryWriteMismatch"), written);

            AppLog.Operation(
                $"AI 写入内存：PID {pid} 0x{address:X16}，{written} 字节，校验{(verified ? "通过" : "失败")}");
            SafeStepOutput(agent, callId, done);
            SafeStepFinished(agent, callId, verified);
            return done;
        }

        private static async Task<string> RunMemorySearchAsync(
            string callId, JsonNode? args, AiAgentCallbacks agent)
        {
            uint pid = ParseProcessId(args);
            if (pid == 0)
            {
                return "缺少或非法的进程 ID（pid）";
            }

            MemorySearchType type = GetNodeText(args?["type"]).Trim().ToLowerInvariant() switch
            {
                "hex" => MemorySearchType.Hex,
                "utf16" => MemorySearchType.Utf16,
                _ => MemorySearchType.Utf8,
            };

            string query = GetNodeText(args?["pattern"]).Trim();
            if (!ProcessMemorySearchService.TryBuildPattern(
                    query, type, out byte[] pattern, out bool[] wildcard))
            {
                return Localization.T("AiMemoryPatternInvalid");
            }

            int limit = Math.Clamp(ParseInt(args, "limit", 20), 1, 200);

            SafeStepStarted(
                agent,
                callId,
                "read",
                string.Format(Localization.T("AiMemorySearchHeader"), pid, query));

            string? error = await PrepareDriverAsync(agent);
            if (error is not null)
            {
                SafeStepOutput(agent, callId, error);
                SafeStepFinished(agent, callId, false);
                return error;
            }

            var results = new List<MemorySearchResult>();
            MemorySearchOutcome outcome = await Task.Run(() =>
                ProcessMemorySearchService.Search(
                    pid, pattern, wildcard, null, CancellationToken.None, results));

            if (outcome.DriverMissing)
            {
                SafeStepOutput(agent, callId, Localization.T("AiDriverNotLoaded"));
                SafeStepFinished(agent, callId, false);
                return Localization.T("AiDriverNotLoaded");
            }

            if (outcome.OpenFailed)
            {
                string failed = string.Format(
                    Localization.T("AiMemoryRegionsFailed"), outcome.OpenError);
                SafeStepOutput(agent, callId, failed);
                SafeStepFinished(agent, callId, false);
                return failed;
            }

            var builder = new StringBuilder();
            builder.AppendLine(string.Format(
                Localization.T("AiMemorySearchSummary"),
                results.Count,
                FormatMemorySize(outcome.Scanned)));

            int shown = Math.Min(results.Count, limit);
            for (int index = 0; index < shown; index++)
            {
                MemorySearchResult result = results[index];
                builder.AppendLine($"0x{result.Address:X16}  {result.Preview}");
            }

            if (results.Count > shown)
            {
                builder.AppendLine(string.Format(Localization.T("AiMemoryTruncated"), shown));
            }

            if (results.Count == 0)
            {
                builder.AppendLine(Localization.T("AiMemoryNoResult"));
            }

            string text = builder.ToString().TrimEnd();
            SafeStepOutput(agent, callId, Truncate(text, AgentOutputLimit));
            SafeStepFinished(agent, callId, true);
            return text;
        }

        private static async Task<string> RunMemoryRegionsAsync(
            string callId, JsonNode? args, AiAgentCallbacks agent)
        {
            uint pid = ParseProcessId(args);
            if (pid == 0)
            {
                return "缺少或非法的进程 ID（pid）";
            }

            int limit = Math.Clamp(ParseInt(args, "limit", 100), 1, 500);

            SafeStepStarted(
                agent,
                callId,
                "read",
                string.Format(Localization.T("AiMemoryRegionsHeader"), pid));

            (bool success, List<MemoryRegion> regions, int code) = await Task.Run(() =>
            {
                bool ok = ProcessMemoryService.Enumerate(
                    pid, out List<MemoryRegion> list, out int result);
                return (ok, list, result);
            });

            if (!success)
            {
                string failed = string.Format(Localization.T("AiMemoryRegionsFailed"), code);
                SafeStepOutput(agent, callId, failed);
                SafeStepFinished(agent, callId, false);
                return failed;
            }

            var builder = new StringBuilder();
            builder.AppendLine(string.Format(
                Localization.T("AiMemoryRegionsSummary"), regions.Count));

            int shown = Math.Min(regions.Count, limit);
            for (int index = 0; index < shown; index++)
            {
                MemoryRegion region = regions[index];
                string module = string.IsNullOrEmpty(region.ModulePath)
                    ? string.Empty
                    : "  " + region.ModulePath;
                builder.AppendLine(
                    $"0x{region.BaseAddress:X16}-0x{region.BaseAddress + region.Size:X16}  " +
                    $"0x{region.Protect:X}{module}");
            }

            if (regions.Count > shown)
            {
                builder.AppendLine(string.Format(Localization.T("AiMemoryTruncated"), shown));
            }

            string text = builder.ToString().TrimEnd();
            SafeStepOutput(agent, callId, Truncate(text, AgentOutputLimit));
            SafeStepFinished(agent, callId, true);
            return text;
        }

        // ------------------------------------------------------------------
        // 文件工具：普通 / 内核模式由工具参数显式选择，失败不自动升级
        // ------------------------------------------------------------------

        private static string FinishFileStep(
            AiAgentCallbacks agent, string callId, string message, bool ok)
        {
            SafeStepOutput(agent, callId, Truncate(message, AgentOutputLimit));
            SafeStepFinished(agent, callId, ok);
            return message;
        }

        private static async Task<string> RunFileListAsync(
            string callId, string path, AiAgentCallbacks agent)
        {
            SafeStepStarted(agent, callId, "file", $"列出目录：{path}");
            if (string.IsNullOrWhiteSpace(path))
            {
                return FinishFileStep(
                    agent, callId, Localization.T("AiAgentPathRequired"), false);
            }

            try
            {
                string result = await Task.Run(() => AiFileToolService.List(path));
                return FinishFileStep(agent, callId, result, !result.StartsWith("目录不存在"));
            }
            catch (Exception ex)
            {
                AppLog.Error($"AI 列出目录失败：{path}", ex);
                return FinishFileStep(agent, callId, $"列目录失败：{ex.Message}", false);
            }
        }

        private static async Task<string> RunFileCreateAsync(
            string callId, string path, bool directory, bool useKernel, AiAgentCallbacks agent)
        {
            SafeStepStarted(
                agent, callId, "file",
                $"新建{(directory ? "文件夹" : "文件")}：{path}");
            if (string.IsNullOrWhiteSpace(path))
            {
                return FinishFileStep(
                    agent, callId, Localization.T("AiAgentPathRequired"), false);
            }

            if (!await ConfirmAgentActionAsync(
                    agent,
                    "批准文件操作",
                    $"将在以下位置新建{(directory ? "文件夹" : "文件")}：",
                    path))
            {
                return Localization.T("AiAgentRejected");
            }

            if (useKernel)
            {
                string? error = await PrepareDriverAsync(agent);
                if (error is not null)
                {
                    return FinishFileStep(agent, callId, error, false);
                }
            }

            try
            {
                string result = await Task.Run(
                    () => AiFileToolService.Create(path, directory, useKernel));
                AppLog.Operation($"AI 新建：{path}（{(useKernel ? "内核 API" : "普通 API")}）");
                return FinishFileStep(agent, callId, result, result.StartsWith("已创建"));
            }
            catch (Exception ex)
            {
                AppLog.Error($"AI 新建失败：{path}", ex);
                return FinishFileStep(agent, callId, $"新建失败：{ex.Message}", false);
            }
        }

        private static async Task<string> RunFileCopyAsync(
            string callId,
            List<string> sources,
            string destination,
            bool move,
            bool overwrite,
            bool useKernel,
            AiAgentCallbacks agent)
        {
            SafeStepStarted(
                agent, callId, "file",
                $"{(move ? "移动" : "复制")} {sources.Count} 项到：{destination}");
            if (sources.Count == 0 || string.IsNullOrWhiteSpace(destination))
            {
                return FinishFileStep(
                    agent, callId, "需要提供 sources 与 destination", false);
            }

            string detail = string.Join(Environment.NewLine, sources)
                + Environment.NewLine + "→ " + destination;
            if (!await ConfirmAgentActionAsync(
                    agent,
                    "批准文件操作",
                    $"{(move ? "移动" : "复制")}以下项目：",
                    detail))
            {
                return Localization.T("AiAgentRejected");
            }

            if (useKernel)
            {
                string? error = await PrepareDriverAsync(agent);
                if (error is not null)
                {
                    return FinishFileStep(agent, callId, error, false);
                }
            }

            try
            {
                string result = await Task.Run(
                    () => AiFileToolService.Copy(
                        sources, destination, move, overwrite, useKernel));
                AppLog.Operation(
                    $"AI {(move ? "移动" : "复制")}：{sources.Count} 项" +
                    $"（{(useKernel ? "内核 API" : "普通 API")}）");
                return FinishFileStep(
                    agent, callId, result, result.Contains("失败 0"));
            }
            catch (Exception ex)
            {
                AppLog.Error($"AI 复制失败：{destination}", ex);
                return FinishFileStep(agent, callId, $"复制失败：{ex.Message}", false);
            }
        }

        private static async Task<string> RunFileDeleteAsync(
            string callId, List<string> paths, bool useKernel, AiAgentCallbacks agent)
        {
            SafeStepStarted(agent, callId, "file", $"删除 {paths.Count} 项");
            if (paths.Count == 0)
            {
                return FinishFileStep(agent, callId, "需要提供 paths", false);
            }

            if (!await ConfirmAgentActionAsync(
                    agent,
                    "批准文件操作",
                    "将永久删除以下项目（不进入回收站）：",
                    string.Join(Environment.NewLine, paths)))
            {
                return Localization.T("AiAgentRejected");
            }

            if (useKernel)
            {
                string? error = await PrepareDriverAsync(agent);
                if (error is not null)
                {
                    return FinishFileStep(agent, callId, error, false);
                }
            }

            try
            {
                string result = await Task.Run(
                    () => AiFileToolService.Delete(paths, useKernel));
                AppLog.Operation(
                    $"AI 删除：{paths.Count} 项（{(useKernel ? "内核 API" : "普通 API")}）");
                return FinishFileStep(
                    agent, callId, result, result.Contains("失败 0"));
            }
            catch (Exception ex)
            {
                AppLog.Error("AI 删除失败", ex);
                return FinishFileStep(agent, callId, $"删除失败：{ex.Message}", false);
            }
        }

        private static async Task<string> RunFileRenameAsync(
            string callId, string path, string newName, AiAgentCallbacks agent)
        {
            SafeStepStarted(agent, callId, "file", $"重命名：{path} → {newName}");
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(newName))
            {
                return FinishFileStep(
                    agent, callId, "需要提供 path 与 new_name", false);
            }

            if (!await ConfirmAgentActionAsync(
                    agent, "批准文件操作", "将重命名以下项目：", $"{path} → {newName}"))
            {
                return Localization.T("AiAgentRejected");
            }

            try
            {
                string result = await Task.Run(
                    () => AiFileToolService.Rename(path, newName));
                return FinishFileStep(
                    agent, callId, result, result.StartsWith("重命名完成"));
            }
            catch (Exception ex)
            {
                return FinishFileStep(agent, callId, $"重命名失败：{ex.Message}", false);
            }
        }

        private static async Task<string> RunFileCompressAsync(
            string callId,
            List<string> sources,
            string archivePath,
            string format,
            int level,
            string method,
            AiAgentCallbacks agent)
        {
            SafeStepStarted(
                agent, callId, "file",
                $"压缩 {sources.Count} 项到：{archivePath}");
            if (sources.Count == 0 || string.IsNullOrWhiteSpace(archivePath))
            {
                return FinishFileStep(
                    agent, callId, "需要提供 sources 与 archive_path", false);
            }

            if (!await ConfirmAgentActionAsync(
                    agent,
                    "批准文件操作",
                    $"将创建压缩包（{format}）：",
                    string.Join(Environment.NewLine, sources)
                        + Environment.NewLine + "→ " + archivePath))
            {
                return Localization.T("AiAgentRejected");
            }

            try
            {
                string result = await Task.Run(
                    () => AiFileToolService.Compress(
                        sources, archivePath, format, level, method));
                AppLog.Operation($"AI 压缩：{archivePath}");
                return FinishFileStep(
                    agent, callId, result, result.StartsWith("压缩完成"));
            }
            catch (Exception ex)
            {
                AppLog.Error($"AI 压缩失败：{archivePath}", ex);
                return FinishFileStep(agent, callId, $"压缩失败：{ex.Message}", false);
            }
        }

        private static async Task<string> RunFileExtractAsync(
            string callId, string archivePath, string destination, AiAgentCallbacks agent)
        {
            SafeStepStarted(
                agent, callId, "file", $"解压：{archivePath} → {destination}");
            if (string.IsNullOrWhiteSpace(archivePath)
                || string.IsNullOrWhiteSpace(destination))
            {
                return FinishFileStep(
                    agent, callId, "需要提供 archive_path 与 destination", false);
            }

            if (!await ConfirmAgentActionAsync(
                    agent, "批准文件操作", "将解压到以下位置：", destination))
            {
                return Localization.T("AiAgentRejected");
            }

            try
            {
                string result = await Task.Run(
                    () => AiFileToolService.Extract(archivePath, destination));
                AppLog.Operation($"AI 解压：{archivePath} → {destination}");
                return FinishFileStep(
                    agent, callId, result, result.StartsWith("解压完成"));
            }
            catch (Exception ex)
            {
                AppLog.Error($"AI 解压失败：{archivePath}", ex);
                return FinishFileStep(agent, callId, $"解压失败：{ex.Message}", false);
            }
        }

        private static async Task<string> RunFileUnlockAsync(
            string callId, string path, AiAgentCallbacks agent)
        {
            SafeStepStarted(agent, callId, "file", $"解除占用：{path}");
            if (string.IsNullOrWhiteSpace(path))
            {
                return FinishFileStep(
                    agent, callId, Localization.T("AiAgentPathRequired"), false);
            }

            string? error = await PrepareDriverAsync(agent);
            if (error is not null)
            {
                return FinishFileStep(agent, callId, error, false);
            }

            if (!await ConfirmAgentActionAsync(
                    agent,
                    "批准文件操作",
                    "将关闭占用以下文件的用户态句柄：",
                    path))
            {
                return Localization.T("AiAgentRejected");
            }

            try
            {
                string result = await Task.Run(() => AiFileToolService.Unlock(path));
                AppLog.Operation($"AI 解除文件占用：{path}");
                return FinishFileStep(
                    agent, callId, result, result.StartsWith("解除占用完成"));
            }
            catch (Exception ex)
            {
                return FinishFileStep(agent, callId, $"解除占用失败：{ex.Message}", false);
            }
        }

        private static async Task<string> RunFileProtectAsync(
            string callId, string path, bool protect, AiAgentCallbacks agent)
        {
            SafeStepStarted(
                agent, callId, "file", $"{(protect ? "保护" : "取消保护")}：{path}");
            if (string.IsNullOrWhiteSpace(path))
            {
                return FinishFileStep(
                    agent, callId, Localization.T("AiAgentPathRequired"), false);
            }

            string? error = await PrepareDriverAsync(agent);
            if (error is not null)
            {
                return FinishFileStep(agent, callId, error, false);
            }

            if (!await ConfirmAgentActionAsync(
                    agent,
                    "批准文件操作",
                    protect ? "将保护以下路径：" : "将取消保护以下路径：",
                    path))
            {
                return Localization.T("AiAgentRejected");
            }

            try
            {
                string result = await Task.Run(
                    () => AiFileToolService.SetProtected(path, protect));
                AppLog.Operation($"AI {(protect ? "保护" : "取消保护")}文件：{path}");
                return FinishFileStep(
                    agent, callId, result,
                    result.Contains(protect ? "保护完成" : "取消保护完成"));
            }
            catch (Exception ex)
            {
                return FinishFileStep(agent, callId, $"保护操作失败：{ex.Message}", false);
            }
        }

        private static async Task<string> RunFileListStreamsAsync(
            string callId, string path, AiAgentCallbacks agent)
        {
            SafeStepStarted(agent, callId, "file", $"列出数据流：{path}");
            if (string.IsNullOrWhiteSpace(path))
            {
                return FinishFileStep(
                    agent, callId, Localization.T("AiAgentPathRequired"), false);
            }

            try
            {
                string result = await Task.Run(
                    () => AiFileToolService.ListStreams(path));
                return FinishFileStep(
                    agent, callId, result, !result.StartsWith("文件不存在"));
            }
            catch (Exception ex)
            {
                return FinishFileStep(agent, callId, $"枚举数据流失败：{ex.Message}", false);
            }
        }

        private static string ResolveAgentPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            try
            {
                return Path.GetFullPath(path, Environment.CurrentDirectory);
            }
            catch
            {
                return path;
            }
        }

        /// <summary>read_file：读取文本文件并把内容显示在步骤里。</summary>
        private static async Task<string> RunReadFileAsync(string callId, string path, AiAgentCallbacks agent)
        {
            string fullPath = ResolveAgentPath(path);
            SafeStepStarted(
                agent,
                callId,
                "read",
                string.Format(Localization.T("AiAgentReadHeader"), string.IsNullOrEmpty(fullPath) ? "?" : fullPath));

            if (string.IsNullOrEmpty(fullPath))
            {
                SafeStepFinished(agent, callId, false);
                return Localization.T("AiAgentPathRequired");
            }

            if (!File.Exists(fullPath))
            {
                string missing = string.Format(Localization.T("AiAgentFileMissing"), fullPath);
                SafeStepOutput(agent, callId, missing);
                SafeStepFinished(agent, callId, false);
                return missing;
            }

            try
            {
                var info = new FileInfo(fullPath);
                if (info.Length > 4L * 1024 * 1024)
                {
                    string tooLarge = $"文件过大（{info.Length / 1024 / 1024} MiB），无法读取";
                    SafeStepOutput(agent, callId, tooLarge);
                    SafeStepFinished(agent, callId, false);
                    return tooLarge;
                }

                string text = await File.ReadAllTextAsync(fullPath);
                if (text.IndexOf('\0') >= 0)
                {
                    const string binary = "该文件不是文本文件，无法读取";
                    SafeStepOutput(agent, callId, binary);
                    SafeStepFinished(agent, callId, false);
                    return binary;
                }

                string display = Truncate(text, AgentOutputLimit);
                if (text.Length > AgentOutputLimit)
                {
                    display += "\n" + string.Format(Localization.T("AiAgentTruncated"), AgentOutputLimit);
                }

                SafeStepOutput(agent, callId, string.IsNullOrEmpty(display)
                    ? Localization.T("AiAgentNoOutput")
                    : display);
                SafeStepFinished(agent, callId, true);

                return $"文件 {fullPath} 的内容：\n```\n{Truncate(text, AgentOutputLimit)}\n```";
            }
            catch (Exception ex)
            {
                string failed = string.Format(Localization.T("AiAgentReadFailed"), ex.Message);
                SafeStepOutput(agent, callId, failed);
                SafeStepFinished(agent, callId, false);
                return failed;
            }
        }

        /// <summary>write_file：先算 Diff 展示，再按模式审批并写入完整内容。</summary>
        private static async Task<string> RunWriteFileAsync(
            string callId, string path, string content, AiAgentCallbacks agent)
        {
            string fullPath = ResolveAgentPath(path);
            SafeStepStarted(
                agent,
                callId,
                "write",
                string.Format(Localization.T("AiAgentWriteHeader"), string.IsNullOrEmpty(fullPath) ? "?" : fullPath));

            if (string.IsNullOrEmpty(fullPath))
            {
                SafeStepFinished(agent, callId, false);
                return Localization.T("AiAgentPathRequired");
            }

            content ??= string.Empty;
            bool exists = File.Exists(fullPath);
            string oldText = string.Empty;

            try
            {
                if (exists)
                {
                    oldText = await File.ReadAllTextAsync(fullPath);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error($"读取待写文件失败：{fullPath}", ex);
            }

            List<AiDiffLine> diff = BuildDiff(oldText, content);
            SafeStepDiff(agent, callId, diff);
            int added = diff.Count(line => line.Kind > 0);
            int removed = diff.Count(line => line.Kind < 0);

            string message = string.Format(Localization.T("AiAgentApproveWriteMessage"), fullPath)
                + (exists ? string.Empty : "\n" + Localization.T("AiAgentApproveWriteNew"));

            if (!await ConfirmAgentActionAsync(
                    agent,
                    Localization.T("AiAgentApproveWriteTitle"),
                    message,
                    BuildDiffPreview(diff)))
            {
                SafeStepFinished(agent, callId, false);
                return Localization.T("AiAgentRejected");
            }

            try
            {
                string? directory = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                await File.WriteAllTextAsync(fullPath, content, new UTF8Encoding(false));
                SafeStepFinished(agent, callId, true);
                AppLog.Operation($"Agent 写入文件：{fullPath}（+{added} / -{removed}）");
                return string.Format(Localization.T("AiAgentWriteDone"), fullPath, added, removed);
            }
            catch (Exception ex)
            {
                string failed = string.Format(Localization.T("AiAgentWriteFailed"), ex.Message);
                SafeStepOutput(agent, callId, failed);
                SafeStepFinished(agent, callId, false);
                return failed;
            }
        }

        /// <summary>run_powershell：实时合并 stdout / stderr、支持停止按钮与 AI 指定超时。</summary>
        private static async Task<string> RunPowerShellAsync(
            string callId, string command, int timeoutMs, AiAgentCallbacks agent)
        {
            command ??= string.Empty;
            SafeStepStarted(
                agent,
                callId,
                "command",
                string.Format(Localization.T("AiAgentRunHeader"), command.Trim()));

            if (string.IsNullOrWhiteSpace(command))
            {
                SafeStepFinished(agent, callId, false);
                return Localization.T("AiAgentCommandRequired");
            }

            if (!await ConfirmAgentActionAsync(
                    agent,
                    Localization.T("AiAgentApproveRunTitle"),
                    Localization.T("AiAgentApproveRunMessage"),
                    command))
            {
                SafeStepFinished(agent, callId, false);
                return Localization.T("AiAgentRejected");
            }

            string scriptPath = Path.Combine(Path.GetTempPath(), $"wpt-agent-{Guid.NewGuid():N}.ps1");
            var output = new StringBuilder();
            var gate = new object();
            bool timedOut = false;
            bool stopped = false;

            void Append(string? line)
            {
                if (line is null)
                {
                    return;
                }

                lock (gate)
                {
                    output.AppendLine(line);
                }

                SafeStepOutput(agent, callId, line + Environment.NewLine);
            }

            try
            {
                // 用临时脚本执行，避免命令里的引号 / 换行导致参数拼接错误；UTF-8 BOM 让中文正常输出
                await File.WriteAllTextAsync(
                    scriptPath,
                    "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8\n" + command,
                    new UTF8Encoding(true));

                var startInfo = new ProcessStartInfo("powershell.exe")
                {
                    Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WorkingDirectory = Environment.CurrentDirectory,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };

                using var process = new Process { StartInfo = startInfo };
                process.OutputDataReceived += (_, e) => Append(e.Data);
                process.ErrorDataReceived += (_, e) => Append(e.Data);
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                SafeStepStopHandler(agent, callId, () =>
                {
                    stopped = true;
                    KillProcessTree(process);
                });

                bool exited = await Task.Run(() => process.WaitForExit(timeoutMs));
                if (!exited)
                {
                    timedOut = true;
                    KillProcessTree(process);
                    process.WaitForExit(3000);
                }
                else
                {
                    // 无参 WaitForExit 会等待异步输出读取完毕，保证步骤里拿到完整输出
                    process.WaitForExit();
                }

                int exitCode = -1;
                try
                {
                    exitCode = process.ExitCode;
                }
                catch
                {
                    // 进程被强杀后可能拿不到退出码
                }

                string final;
                bool success;
                if (timedOut)
                {
                    final = string.Format(Localization.T("AiAgentTimeout"), timeoutMs / 1000.0);
                    success = false;
                }
                else if (stopped)
                {
                    final = Localization.T("AiAgentStopped");
                    success = false;
                }
                else
                {
                    final = string.Format(Localization.T("AiAgentExitCode"), exitCode);
                    success = exitCode == 0;
                }

                SafeStepOutput(agent, callId, final + Environment.NewLine);
                SafeStepFinished(agent, callId, success);

                string body;
                lock (gate)
                {
                    body = output.Length == 0
                        ? Localization.T("AiAgentNoOutput")
                        : Truncate(output.ToString(), AgentOutputLimit);
                }

                return $"命令：{command}\n{final}\n输出：\n{body}";
            }
            catch (Exception ex)
            {
                SafeStepOutput(agent, callId, ex.Message);
                SafeStepFinished(agent, callId, false);
                return $"执行命令失败：{ex.Message}";
            }
            finally
            {
                try
                {
                    File.Delete(scriptPath);
                }
                catch
                {
                    // 临时脚本删除失败不影响结果
                }
            }
        }

        private static void KillProcessTree(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("终止 PowerShell 命令失败", ex);
            }
        }

        private static async Task<bool> ConfirmAgentActionAsync(
            AiAgentCallbacks agent, string title, string message, string detail)
        {
            if (agent.Mode != AiChatMode.AgentAsk || agent.ConfirmAsync is null)
            {
                return true;
            }

            try
            {
                return await agent.ConfirmAsync(title, message, detail);
            }
            catch (Exception ex)
            {
                AppLog.Error("Agent 审批对话框失败", ex);
                return false;
            }
        }

        private static void SafeStepStarted(AiAgentCallbacks agent, string id, string kind, string header)
        {
            try
            {
                agent.StepStarted?.Invoke(id, kind, header);
            }
            catch (Exception ex)
            {
                AppLog.Error("Agent 步骤开始回调失败", ex);
            }
        }

        private static void SafeStepOutput(AiAgentCallbacks agent, string id, string chunk)
        {
            try
            {
                agent.StepOutput?.Invoke(id, chunk);
            }
            catch (Exception ex)
            {
                AppLog.Error("Agent 步骤输出回调失败", ex);
            }
        }

        private static void SafeStepDiff(AiAgentCallbacks agent, string id, IReadOnlyList<AiDiffLine> diff)
        {
            try
            {
                agent.StepDiff?.Invoke(id, diff);
            }
            catch (Exception ex)
            {
                AppLog.Error("Agent Diff 回调失败", ex);
            }
        }

        private static void SafeStepStopHandler(AiAgentCallbacks agent, string id, Action stop)
        {
            try
            {
                agent.StepStopHandler?.Invoke(id, stop);
            }
            catch (Exception ex)
            {
                AppLog.Error("Agent 停止回调失败", ex);
            }
        }

        private static void SafeStepFinished(AiAgentCallbacks agent, string id, bool success)
        {
            try
            {
                agent.StepFinished?.Invoke(id, success);
            }
            catch (Exception ex)
            {
                AppLog.Error("Agent 步骤结束回调失败", ex);
            }
        }

        /// <summary>按行做 LCS Diff，行数过多时退化为「整段删除 + 整段新增」。</summary>
        private static List<AiDiffLine> BuildDiff(string oldText, string newText)
        {
            string[] before = SplitDiffLines(oldText);
            string[] after = SplitDiffLines(newText);
            var result = new List<AiDiffLine>(before.Length + after.Length);

            if (before.Length + after.Length > 2400)
            {
                foreach (string line in before)
                {
                    result.Add(new AiDiffLine(line, -1));
                }

                foreach (string line in after)
                {
                    result.Add(new AiDiffLine(line, 1));
                }

                return result;
            }

            var lcs = new int[before.Length + 1, after.Length + 1];
            for (int i = before.Length - 1; i >= 0; i--)
            {
                for (int j = after.Length - 1; j >= 0; j--)
                {
                    lcs[i, j] = before[i] == after[j]
                        ? lcs[i + 1, j + 1] + 1
                        : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
                }
            }

            int x = 0;
            int y = 0;
            while (x < before.Length && y < after.Length)
            {
                if (before[x] == after[y])
                {
                    result.Add(new AiDiffLine(before[x], 0));
                    x++;
                    y++;
                }
                else if (lcs[x + 1, y] >= lcs[x, y + 1])
                {
                    result.Add(new AiDiffLine(before[x], -1));
                    x++;
                }
                else
                {
                    result.Add(new AiDiffLine(after[y], 1));
                    y++;
                }
            }

            while (x < before.Length)
            {
                result.Add(new AiDiffLine(before[x++], -1));
            }

            while (y < after.Length)
            {
                result.Add(new AiDiffLine(after[y++], 1));
            }

            return result;
        }

        private static string[] SplitDiffLines(string text) =>
            (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        private static string BuildDiffPreview(IReadOnlyList<AiDiffLine> diff)
        {
            var builder = new StringBuilder();
            int shown = 0;
            foreach (AiDiffLine line in diff)
            {
                if (shown >= 200)
                {
                    builder.AppendLine("…");
                    break;
                }

                builder.Append(line.Kind switch
                {
                    1 => "+ ",
                    -1 => "- ",
                    _ => "  ",
                }).AppendLine(line.Text);
                shown++;
            }

            return builder.ToString();
        }

        /// <summary>声明给模型的工具：联网工具始终可用，Agent 模式下追加本地工具。</summary>
        private static JsonArray BuildTools(bool agentMode)
        {
            var tools = new JsonArray();

            // 联网工具依赖 DeepSeek 官方接口，使用自定义请求地址时不提供
            if (IsDeepSeekProvider)
            {
                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = "web_search",
                        ["description"] = "用搜索引擎检索互联网上的最新信息，返回若干条结果的标题、链接与摘要。",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["query"] = new JsonObject
                                {
                                    ["type"] = "string",
                                    ["description"] = "搜索关键词",
                                },
                            },
                            ["required"] = new JsonArray { "query" },
                        },
                    },
                });

                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = "web_fetch",
                        ["description"] = "抓取指定网址的正文内容并返回纯文本。",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["url"] = new JsonObject
                                {
                                    ["type"] = "string",
                                    ["description"] = "要抓取的完整网址（http / https）",
                                },
                            },
                            ["required"] = new JsonArray { "url" },
                        },
                    },
                });
            }

            if (!agentMode)
            {
                return tools;
            }

            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "show_user",
                    ["description"] = "向用户展示一条中间关键步骤或结果（1~2 句话）。" +
                        "每完成关键阶段、得到重要结果或即将执行耗时操作时调用。",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["message"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] = "要告知用户的简短内容",
                            },
                        },
                        ["required"] = new JsonArray { "message" },
                    },
                },
            });

            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "finish_task",
                    ["description"] = "任务全部完成时调用，标记本次 Agent 任务正常结束（这是任务结束的唯一标志）。" +
                        "目标已达成、或确实无法继续并已向用户说明原因时调用；未调用视为任务尚未结束。",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["summary"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] = "1~2 句话说明任务完成情况",
                            },
                        },
                        ["required"] = new JsonArray { "summary" },
                    },
                },
            });

            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "run_powershell",
                    ["description"] = "在本地执行一段 Windows PowerShell 命令，实时返回标准输出与错误输出。" +
                        "命令默认 5 秒超时；预计耗时更长时用 timeout_ms 指定（1000-120000 毫秒）。",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["command"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] = "要执行的 PowerShell 命令（可多行）",
                            },
                            ["timeout_ms"] = new JsonObject
                            {
                                ["type"] = "integer",
                                ["description"] = "超时时间（毫秒），默认 5000，范围 1000-120000",
                            },
                        },
                        ["required"] = new JsonArray { "command" },
                    },
                },
            });

            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "read_file",
                    ["description"] = "读取本地文本文件的完整内容。相对路径以当前工作目录为基准。",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["path"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] = "文件路径（绝对路径或相对当前目录）",
                            },
                        },
                        ["required"] = new JsonArray { "path" },
                    },
                },
            });

            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "write_file",
                    ["description"] = "写入本地文本文件，必须提供完整文件内容（不是补丁）。相对路径以当前工作目录为基准。",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["path"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] = "文件路径（绝对路径或相对当前目录）",
                            },
                            ["content"] = new JsonObject
                            {
                                ["type"] = "string",
                                ["description"] = "完整的新文件内容",
                            },
                        },
                        ["required"] = new JsonArray { "path", "content" },
                    },
                },
            });

            void AddFileTool(
                string name, string description, JsonObject properties, JsonArray required)
            {
                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = name,
                        ["description"] = description,
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = properties,
                            ["required"] = required,
                        },
                    },
                });
            }

            AddFileTool(
                "file_list",
                "列出目录中的文件与子目录（名称、大小、修改时间）。",
                new JsonObject
                {
                    ["path"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "目录路径",
                    },
                },
                new JsonArray { "path" });

            AddFileTool(
                "file_create",
                "新建空文件或文件夹。use_kernel=true 时直接走内核模式；普通模式失败不会自动切换内核模式。",
                new JsonObject
                {
                    ["path"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "要创建的完整路径",
                    },
                    ["directory"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "true 创建文件夹，false 创建空文件，默认 false",
                    },
                    ["use_kernel"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "是否直接使用内核模式，默认 false",
                    },
                },
                new JsonArray { "path" });

            AddFileTool(
                "file_copy",
                "复制或移动文件 / 文件夹到目标目录。use_kernel=true 时直接走内核模式；普通模式失败不会自动切换。",
                new JsonObject
                {
                    ["sources"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "源路径列表",
                    },
                    ["destination"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "目标目录",
                    },
                    ["move"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "true 表示移动，默认复制",
                    },
                    ["overwrite"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "目标同名时是否覆盖，默认 false（自动生成不重复名称）",
                    },
                    ["use_kernel"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "是否直接使用内核模式，默认 false",
                    },
                },
                new JsonArray { "sources", "destination" });

            AddFileTool(
                "file_delete",
                "永久删除文件或文件夹（不进入回收站）。use_kernel=true 时对文件走内核强制删除；普通模式失败不会自动切换。",
                new JsonObject
                {
                    ["paths"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "要删除的路径列表",
                    },
                    ["use_kernel"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "是否直接使用内核模式，默认 false",
                    },
                },
                new JsonArray { "paths" });

            AddFileTool(
                "file_rename",
                "重命名文件或文件夹（仅修改名称，不移动目录）。",
                new JsonObject
                {
                    ["path"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "原路径",
                    },
                    ["new_name"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "新名称（不能包含路径分隔符）",
                    },
                },
                new JsonArray { "path", "new_name" });

            AddFileTool(
                "file_compress",
                "把文件 / 文件夹压缩为 7z 或 ZIP，支持等级 0-9 与算法。",
                new JsonObject
                {
                    ["sources"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "要压缩的路径列表",
                    },
                    ["archive_path"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "压缩包完整路径（必须不存在）",
                    },
                    ["format"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "7z 或 zip，默认 7z",
                    },
                    ["level"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["description"] = "压缩等级 0-9，默认 5",
                    },
                    ["method"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "算法 Key，默认 default；可选 lzma2/lzma/ppmd/bzip2/deflate/copy",
                    },
                },
                new JsonArray { "sources", "archive_path" });

            AddFileTool(
                "file_extract",
                "把压缩包完整解压到指定目录。",
                new JsonObject
                {
                    ["archive_path"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "压缩包路径",
                    },
                    ["destination"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "解压目标目录",
                    },
                },
                new JsonArray { "archive_path", "destination" });

            AddFileTool(
                "file_unlock",
                "解除文件占用：关闭所有指向该文件的用户态句柄（需要内核驱动）。",
                new JsonObject
                {
                    ["path"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "被占用的文件路径",
                    },
                },
                new JsonArray { "path" });

            AddFileTool(
                "file_protect",
                "通过内核驱动保护或取消保护文件 / 文件夹。",
                new JsonObject
                {
                    ["path"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "文件或文件夹路径",
                    },
                    ["protect"] = new JsonObject
                    {
                        ["type"] = "boolean",
                        ["description"] = "true 保护，false 取消保护，默认 true",
                    },
                },
                new JsonArray { "path" });

            AddFileTool(
                "file_list_streams",
                "列出文件的 NTFS 备用数据流（ADS）。",
                new JsonObject
                {
                    ["path"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "文件路径",
                    },
                },
                new JsonArray { "path" });

            // 高级模式：追加内核驱动工具（由界面负责让用户确认加载驱动）
            if (AppSettings.AdvancedMode)
            {
                void AddFunction(string name, string description, JsonObject properties, JsonArray required)
                {
                    tools.Add(new JsonObject
                    {
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = name,
                            ["description"] = description,
                            ["parameters"] = new JsonObject
                            {
                                ["type"] = "object",
                                ["properties"] = properties,
                                ["required"] = required,
                            },
                        },
                    });
                }

                AddFunction(
                    "driver_terminate_process",
                    "使用内核驱动结束指定进程。仅在用户明确要求时调用。",
                    new JsonObject
                    {
                        ["pid"] = new JsonObject { ["type"] = "integer", ["description"] = "目标进程 ID" },
                        ["method"] = new JsonObject
                        {
                            ["type"] = "integer",
                            ["description"] = "终止方式：0=ZwTerminateProcess，1=PsTerminateProcess，2=PspTerminateProcess，默认 0",
                        },
                    },
                    new JsonArray { "pid" });

                AddFunction(
                    "driver_set_frozen",
                    "使用内核驱动冻结或解冻指定进程。",
                    new JsonObject
                    {
                        ["pid"] = new JsonObject { ["type"] = "integer", ["description"] = "目标进程 ID" },
                        ["freeze"] = new JsonObject
                        {
                            ["type"] = "boolean",
                            ["description"] = "true 冻结，false 解冻",
                        },
                    },
                    new JsonArray { "pid", "freeze" });

                AddFunction(
                    "driver_set_protected",
                    "使用内核驱动保护或取消保护指定进程（Ob 回调）。",
                    new JsonObject
                    {
                        ["pid"] = new JsonObject { ["type"] = "integer", ["description"] = "目标进程 ID" },
                        ["protect"] = new JsonObject
                        {
                            ["type"] = "boolean",
                            ["description"] = "true 保护，false 取消保护",
                        },
                    },
                    new JsonArray { "pid", "protect" });

                AddFunction(
                    "driver_query_handles",
                    "使用内核驱动枚举指定进程的句柄，返回句柄值、类型、对象与持有者。",
                    new JsonObject
                    {
                        ["pid"] = new JsonObject { ["type"] = "integer", ["description"] = "目标进程 ID" },
                        ["held_by_process"] = new JsonObject
                        {
                            ["type"] = "boolean",
                            ["description"] = "true 表示该进程持有的句柄，false 表示指向该进程的句柄，默认 true",
                        },
                    },
                    new JsonArray { "pid" });

                AddFunction(
                    "driver_close_handle",
                    "使用内核驱动废除（关闭）指定进程持有的一个句柄。",
                    new JsonObject
                    {
                        ["pid"] = new JsonObject
                        {
                            ["type"] = "integer",
                            ["description"] = "句柄持有者进程 ID",
                        },
                        ["handle"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "句柄值，十进制或 0x 开头的十六进制",
                        },
                    },
                    new JsonArray { "pid", "handle" });

                AddFunction(
                    "memory_regions",
                    "枚举指定进程已提交的内存区域（起始地址、结束地址、保护属性、所属模块）。" +
                    "读取或写入内存前可先用它确认地址范围。",
                    new JsonObject
                    {
                        ["pid"] = new JsonObject { ["type"] = "integer", ["description"] = "目标进程 ID" },
                        ["limit"] = new JsonObject
                        {
                            ["type"] = "integer",
                            ["description"] = "最多返回的区域数，默认 100，范围 1-500",
                        },
                    },
                    new JsonArray { "pid" });

                AddFunction(
                    "memory_read",
                    "通过内核驱动读取指定进程的一段内存，返回十六进制转储和 ASCII 预览；不可读的字节显示为 00。" +
                    "修改内存前应先用本工具读取原值并向用户确认；address 建议来自 memory_regions 或 memory_search 的结果。",
                    new JsonObject
                    {
                        ["pid"] = new JsonObject
                        {
                            ["type"] = "integer",
                            ["description"] = "目标进程 ID（十进制）。",
                        },
                        ["address"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] =
                                "起始地址，0x 开头的十六进制（如 0x7FF612340000）或十进制。",
                        },
                        ["length"] = new JsonObject
                        {
                            ["type"] = "integer",
                            ["description"] = "读取字节数，默认 256，范围 1-4096。",
                        },
                    },
                    new JsonArray { "pid", "address" });

                AddFunction(
                    "memory_write",
                    "通过内核驱动把十六进制字节写入指定进程的虚拟内存，写入后自动读回校验。\n" +
                    "使用步骤：\n" +
                    "1. 确认目标进程 PID：从进程列表或用户描述中得到，不要凭空猜测。\n" +
                    "2. 核实地址：先用 memory_regions 确认地址位于已提交区域，再用 memory_read 读取原字节，向用户说明将要修改的内容。\n" +
                    "3. 调用本工具：address 用 0x 开头的十六进制（如 0x7FF612340000）；data 为十六进制字节串，" +
                    "支持空格分隔、大小写均可、不需要 0x 前缀，位数必须为偶数，如 \"90 90 CC\" 或 \"488B05\"；" +
                    "写入长度由 data 决定（1-4096 字节），只覆盖这段连续地址，其余字节不变。\n" +
                    "4. 如实转告结果：返回「校验通过」表示已生效，「校验不一致」表示目标可能不可写或已被程序改写；失败时附上状态码，不要假设写入成功。\n" +
                    "仅在用户明确要求修改内存时调用；不要写入系统关键进程的关键结构。",
                    new JsonObject
                    {
                        ["pid"] = new JsonObject
                        {
                            ["type"] = "integer",
                            ["description"] = "目标进程 ID（十进制）。",
                        },
                        ["address"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] =
                                "目标进程内的虚拟地址，0x 开头的十六进制（如 0x7FF612340000）或十进制。" +
                                "应来自 memory_regions / memory_read / memory_search 的结果或用户提供，不要猜测。",
                        },
                        ["data"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] =
                                "要写入的十六进制字节串：可带空格、大小写均可、不加 0x 前缀，位数必须为偶数。" +
                                "例如 \"90 90 CC\"、“488B05”；1-4096 字节，长度即写入长度。" +
                                "如需写文本，先按目标编码换算字节（ASCII / UTF-8 / UTF-16 小端）。",
                        },
                    },
                    new JsonArray { "pid", "address", "data" });

                AddFunction(
                    "memory_search",
                    "在指定进程的整个内存中搜索十六进制字节、UTF-8 或 UTF-16 文本，返回命中地址与内容预览；" +
                    "命中地址可直接用于 memory_read 查看上下文或 memory_write 修改。",
                    new JsonObject
                    {
                        ["pid"] = new JsonObject
                        {
                            ["type"] = "integer",
                            ["description"] = "目标进程 ID（十进制）。",
                        },
                        ["pattern"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] = "搜索内容；hex 类型支持 ?? 通配，如 \"48 8B ?? 05\"",
                        },
                        ["type"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray { "hex", "utf8", "utf16" },
                            ["description"] = "搜索类型，默认 utf8",
                        },
                        ["limit"] = new JsonObject
                        {
                            ["type"] = "integer",
                            ["description"] = "最多返回的命中数，默认 20，范围 1-200",
                        },
                    },
                    new JsonArray { "pid", "pattern" });

                AddFunction(
                    "driver_call",
                    DriverToolCatalog.BuildDescription(),
                    new JsonObject
                    {
                        ["op"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray(DriverToolCatalog.GetOperationNames()
                                .Select(name => (JsonNode?)JsonValue.Create(name))
                                .ToArray()),
                            ["description"] = "驱动操作名（DriverClient 的公开静态方法名）",
                        },
                        ["params"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["description"] =
                                "操作参数对象，键为参数名；byte[] 用十六进制字符串，nint 用地址数值",
                        },
                    },
                    new JsonArray { "op" });
            }

            return tools;
        }

        private static async Task<string> RunToolAsync(string key, string name, string arguments)
        {
            try
            {
                JsonNode? args = string.IsNullOrWhiteSpace(arguments) ? null : JsonNode.Parse(arguments);
                switch (name)
                {
                    case "web_search":
                        return await WebSearchAsync(key, args?["query"]?.GetValue<string>() ?? string.Empty);
                    case "web_fetch":
                        return await WebFetchAsync(key, args?["url"]?.GetValue<string>() ?? string.Empty);
                    default:
                        return "未知工具：" + name;
                }
            }
            catch (Exception ex)
            {
                AppLog.Error($"AI 联网工具 {name} 失败", ex);
                return string.Format(Localization.T("AiNetworkFailed"), ex.Message);
            }
        }

        /// <summary>联网工具单次请求超时时间：5 秒，超时重试一次。</summary>
        private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(5);

        /// <summary>构造联网工具请求（POST JSON + Bearer）。</summary>
        private static HttpRequestMessage CreateToolRequest(string endpoint, string key, JsonObject payload)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            return request;
        }

        /// <summary>
        /// 发送联网工具请求：5 秒超时，超时后重试一次；两次都超时返回 null（调用方回「本次网络超时」）。
        /// </summary>
        private static async Task<HttpResponseMessage?> SendToolRequestAsync(Func<HttpRequestMessage> requestFactory)
        {
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                using var cts = new CancellationTokenSource(ToolTimeout);
                try
                {
                    using HttpRequestMessage request = requestFactory();
                    return await Http.SendAsync(request, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    // HttpClient 超时表现为 TaskCanceledException
                    AppLog.Debug($"联网工具请求超时（第 {attempt} 次，上限 {ToolTimeout.TotalSeconds:0} 秒）");
                }
            }

            return null;
        }

        /// <summary>DeepSeek 官方网页搜索：POST /v1/tools/search，返回结构化结果（标题 / 链接 / 摘要 / 发布时间）。</summary>
        private static async Task<string> WebSearchAsync(string key, string query)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return "缺少搜索关键词";
            }

            try
            {
                var payload = new JsonObject
                {
                    ["query"] = Truncate(query.Trim(), 128),
                    ["count"] = 10,
                    // 正文留给 web_fetch 按需抓取，避免一次返回过多内容
                    ["need_content"] = false,
                };

                using HttpResponseMessage? response =
                    await SendToolRequestAsync(() => CreateToolRequest(SearchEndpoint, key, payload));
                if (response is null)
                {
                    return "本次网络超时";
                }

                string body = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    AppLog.Error($"联网搜索失败：HTTP {(int)response.StatusCode}：{Truncate(body, 300)}");
                    return string.Format(Localization.T("AiSearchFailedHttp"), (int)response.StatusCode);
                }

                JsonNode? root = JsonNode.Parse(body);
                if (root?["results"] is not JsonArray results || results.Count == 0)
                {
                    return "未找到搜索结果";
                }

                var builder = new StringBuilder();
                builder.Append("共 ").Append(results.Count).AppendLine(" 条结果：");

                int index = 0;
                foreach (JsonNode? item in results)
                {
                    if (item is null)
                    {
                        continue;
                    }

                    index++;
                    builder.Append(index).Append(". ").Append(GetNodeText(item["title"])).Append('\n')
                        .Append(GetNodeText(item["url"])).Append('\n');

                    string date = GetNodeText(item["date"]);
                    if (date.Length > 0)
                    {
                        builder.Append("发布时间：").Append(date).Append('\n');
                    }

                    // summary 比 snippet 更详细，优先给模型读；两者都没有时跳过
                    string summary = GetNodeText(item["summary"]);
                    if (summary.Length == 0)
                    {
                        summary = GetNodeText(item["snippet"]);
                    }

                    if (summary.Length > 0)
                    {
                        builder.Append(summary).Append('\n');
                    }

                    builder.Append('\n');
                }

                return Truncate(builder.ToString(), 8000);
            }
            catch (Exception ex)
            {
                AppLog.Error("联网搜索失败", ex);
                return string.Format(Localization.T("AiSearchFailed"), ex.Message);
            }
        }

        /// <summary>DeepSeek 官方网页抓取：POST /v1/tools/fetch，返回页面标题与 Markdown 正文。</summary>
        private static async Task<string> WebFetchAsync(string key, string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return "网址无效";
            }

            try
            {
                var payload = new JsonObject { ["url"] = url };

                using HttpResponseMessage? response =
                    await SendToolRequestAsync(() => CreateToolRequest(FetchEndpoint, key, payload));
                if (response is null)
                {
                    return "本次网络超时";
                }

                string body = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    AppLog.Error($"网页抓取失败：HTTP {(int)response.StatusCode}：{Truncate(body, 300)}");
                    return string.Format(Localization.T("AiFetchFailedHttp"), (int)response.StatusCode);
                }

                JsonNode? root = JsonNode.Parse(body);
                string title = GetNodeText(root?["title"]);
                string content = GetNodeText(root?["content"]);

                if (content.Length == 0)
                {
                    return "页面没有可读内容";
                }

                var builder = new StringBuilder();
                if (title.Length > 0)
                {
                    builder.Append("标题：").AppendLine(title);
                }

                builder.Append("网址：").AppendLine(url);
                builder.AppendLine();
                builder.Append(Truncate(content, 12000));
                return builder.ToString();
            }
            catch (Exception ex)
            {
                AppLog.Error("网页抓取失败", ex);
                return string.Format(Localization.T("AiFetchFailed"), ex.Message);
            }
        }

        private static string Truncate(string text, int maxLength) =>
            text.Length <= maxLength ? text : text[..maxLength] + "…";

        /// <summary>解析单词查询的 JSON；格式不符时返回 false。</summary>
        private static bool TryParseWord(string raw, out AiWordResult result)
        {
            result = new AiWordResult();

            try
            {
                string json = ExtractJson(raw);
                using JsonDocument document = JsonDocument.Parse(json);
                JsonElement root = document.RootElement;

                if (root.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                result.TargetLanguage = GetString(root, "target language") ?? GetString(root, "targetLanguage") ?? "cn";

                // 输入词本身：读音与词性（模型未给出时留空，由调用方兜底补词）
                if (TryGetProperty(root, "source", out JsonElement source) && source.ValueKind == JsonValueKind.Object)
                {
                    result.SourceWord = GetString(source, "word") ?? GetString(source, "Word") ?? string.Empty;
                    result.SourcePhonetic = GetString(source, "Phonetic")
                        ?? GetString(source, "phonetic")
                        ?? GetString(source, "IPA")
                        ?? string.Empty;
                    result.SourcePos = GetString(source, "POS") ?? GetString(source, "pos") ?? string.Empty;
                }

                if (TryGetProperty(root, "translate", out JsonElement translate) && translate.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty word in translate.EnumerateObject())
                    {
                        if (word.Value.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        string? pos = GetString(word.Value, "POS") ?? GetString(word.Value, "pos");
                        string? phonetic = GetString(word.Value, "Phonetic")
                            ?? GetString(word.Value, "phonetic")
                            ?? GetString(word.Value, "IPA");

                        if (pos is null && phonetic is null)
                        {
                            // 兼容旧结构 {"词性":"释义"}：取第一个属性名作为词性
                            foreach (JsonProperty legacy in word.Value.EnumerateObject())
                            {
                                pos = legacy.Name;
                                break;
                            }
                        }

                        result.Translations.Add((word.Name, pos ?? string.Empty, phonetic ?? string.Empty));
                    }
                }

                if (TryGetProperty(root, "common usage", out JsonElement usage)
                    && usage.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in usage.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string? text = item.GetString();
                            if (!string.IsNullOrWhiteSpace(text))
                            {
                                result.CommonUsage.Add(text!);
                            }
                        }
                    }
                }

                return result.Translations.Count > 0 || result.CommonUsage.Count > 0;
            }
            catch
            {
                return false;
            }
        }

        private static string? GetString(JsonElement root, string name) =>
            TryGetProperty(root, name, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        /// <summary>取属性；「target language」这类带空格的键名同时兼容驼峰写法（targetLanguage）。</summary>
        private static bool TryGetProperty(JsonElement root, string name, out JsonElement value)
        {
            if (root.TryGetProperty(name, out value))
            {
                return true;
            }

            if (!name.Contains(' '))
            {
                return false;
            }

            string[] parts = name.Split(' ');
            var builder = new StringBuilder(parts[0]);
            for (int i = 1; i < parts.Length; i++)
            {
                builder.Append(char.ToUpperInvariant(parts[i][0])).Append(parts[i][1..]);
            }

            return root.TryGetProperty(builder.ToString(), out value);
        }

        /// <summary>模型有时会用 ```json 包裹，这里截取最外层花括号之间的内容。</summary>
        private static string ExtractJson(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return raw;
            }

            int start = raw.IndexOf('{');
            int end = raw.LastIndexOf('}');
            return start >= 0 && end > start ? raw[start..(end + 1)] : raw;
        }
    }
}
