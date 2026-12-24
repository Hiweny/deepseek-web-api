using System.Text;

namespace DSWebApi.Desktop.Core;

/// <summary>
/// 把 OpenAI Chat Completions 请求转换为「注入到官网输入框」的文本，并提取附件。
/// 与 APK PromptBuilder.java 对齐（含规则 1-10 的工具调用提示词）。
/// </summary>
public static class PromptBuilder
{
    public const string TOOL_START = "<|tool\u2581calls\u2581begin|>";
    public const string TOOL_END = "<|tool\u2581calls\u2581end|>";
    public const string TOOL_OUT_B = "<\uFF5Ctool\u2581outputs\u2581begin\uFF5C><\uFF5Ctool\u2581output\u2581begin\uFF5C>";
    public const string TOOL_OUT_E = "<\uFF5Ctool\u2581output\u2581end\uFF5C><\uFF5Ctool\u2581outputs\u2581end\uFF5C>";

    public sealed class Attachment
    {
        public readonly string Name, Mime, Base64;
        public Attachment(string name, string mime, string base64) { Name = name; Mime = mime; Base64 = base64; }
    }

    public sealed class Result
    {
        public string text = "";
        public readonly List<Attachment> attachments = new List<Attachment>();
        public bool hasTools = false;
        /// <summary>本次因超长被中段截断（正文里已插省略标记）。</summary>
        public bool truncated = false;
        /// <summary>截断时被省略的字符数。</summary>
        public long omittedChars = 0;
        /// <summary>因超出附件数量上限被略过的图片数。</summary>
        public int omittedImages = 0;
        /// <summary>本次请求声明的工具名（用于甄别「正文里解释标记」的误判）。</summary>
        public readonly List<string> toolNames = new List<string>();
    }

    public static Result Build(JObj req, bool stateless) => Build(req, stateless, 0, 0);

    /// <summary>
    /// 按上限构建 prompt：
    ///   maxChars &gt; 0     → 超长时「中段截断」（保留系统指令/工具协议 + 最近对话）
    ///   maxRefImages &gt; 0 → 图片附件只保留最近 N 张
    /// 目的是避免前端把超长工具结果塞进下一轮，撞上网页端「输入上限 / 附件数量上限」而报调用错误。
    /// </summary>
    public static Result Build(JObj req, bool stateless, int maxChars, int maxRefImages)
    {
        var r = BuildCore(req, stateless);
        Fit(r, maxChars, maxRefImages);
        return r;
    }

    private static Result BuildCore(JObj req, bool stateless)
    {
        var r = new Result();
        var messages = req.Arr("messages");
        if (messages == null || messages.Count == 0) { r.text = ""; return r; }

        var tools = req.Arr("tools");
        r.hasTools = tools != null && tools.Count > 0;
        CollectToolNames(tools, r.toolNames);

        string toolBlock = r.hasTools ? BuildToolBlock(tools, req) : "";
        string formatBlock = ResponseFormatBlock(req.Obj("response_format"));

        if (stateless)
        {
            r.text = BuildStateless(messages, toolBlock, formatBlock, r);
            return r;
        }

        // 会话模式：定位 delta 起点（最后一条 assistant 之后）
        int deltaStart = 0;
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            var m = messages[i] as JObj;
            if (m != null && m.Str("role") == "assistant") { deltaStart = i + 1; break; }
        }

        var sb = new StringBuilder();
        var sysBuf = new StringBuilder();
        var body = new StringBuilder();

        for (int i = deltaStart; i < messages.Count; i++)
        {
            var m = messages[i] as JObj;
            if (m == null) continue;
            string role = m.Str("role");
            if (role == "system")
            {
                string t = ContentToText(m.Get("content"), r, false);
                if (t.Length > 0) { if (sysBuf.Length > 0) sysBuf.Append("\n\n"); sysBuf.Append(t); }
            }
            else if (role == "user")
            {
                string t = ContentToText(m.Get("content"), r, true);
                if (t.Length > 0) { if (body.Length > 0) body.Append("\n\n"); body.Append(t); }
            }
            else if (role == "assistant") AppendAssistant(m, body, r);
            else if (role == "tool" || role == "function")
            {
                string t = ContentToText(m.Get("content"), r, false);
                if (body.Length > 0) body.Append("\n\n");
                body.Append(TOOL_OUT_B).Append(t).Append(TOOL_OUT_E);
            }
        }

        bool hasSysContent = sysBuf.Length > 0;
        if (hasSysContent || toolBlock.Length > 0 || formatBlock.Length > 0)
        {
            sb.Append("【系统指令】\n");
            if (hasSysContent) sb.Append(sysBuf);
            if (toolBlock.Length > 0) { if (hasSysContent) sb.Append("\n\n"); sb.Append(toolBlock); }
            if (formatBlock.Length > 0) sb.Append("\n\n").Append(formatBlock);
            sb.Append("\n\n");
        }
        sb.Append(body);
        r.text = sb.ToString().Trim();
        return r;
    }

    /// <summary>上限保护：附件只留最近 N 张；prompt 超长则中段截断（保留系统指令/工具协议与最近对话）。</summary>
    private static void Fit(Result r, int maxChars, int maxRefImages)
    {
        // ① 附件数量上限：网页端对一批引用的数量有硬上限，越过会让该会话此后每一轮都失败
        if (maxRefImages > 0 && r.attachments.Count > maxRefImages)
        {
            r.omittedImages = r.attachments.Count - maxRefImages;
            r.attachments.RemoveRange(0, r.omittedImages);   // 丢弃最早的，保留最近 N 张
        }
        // ② 字符预算：中段截断
        if (maxChars > 0) FitChars(r, maxChars);
    }

    private static void FitChars(Result r, int maxChars)
    {
        string text = r.text ?? "";
        if (text.Length <= maxChars) return;
        const int RESERVE = 240;                       // 省略标记预留
        long budget = Math.Max(600, maxChars - RESERVE);

        // head = 从「【系统指令】」到第一个空行（系统提示 + 工具协议），尽量完整保留，避免工具 schema 被截半
        string head = "";
        string body = text;
        if (text.StartsWith("【系统指令】"))
        {
            int cut = text.IndexOf("\n\n", 6, StringComparison.Ordinal);
            if (cut > 0) { head = text.Substring(0, cut); body = text.Substring(cut + 2); }
        }
        long headBudget = Math.Min(head.Length, (long)Math.Floor(budget * 0.40));
        long bodyBudget = Math.Max(0, budget - headBudget);
        string headOut = head.Length > headBudget ? head.Substring(0, (int)headBudget) : head;

        long tailBudget = (long)Math.Floor(bodyBudget * 0.60);
        string tailOut;
        string midOut = "";
        if (body.Length <= bodyBudget)
        {
            tailOut = body;
        }
        else
        {
            int tailStart = (int)Math.Max(0, body.Length - tailBudget);
            int nl = body.IndexOf("\n\n", tailStart, StringComparison.Ordinal);
            if (nl >= 0 && nl - tailStart <= 800) tailStart = nl + 2;
            else { int nl2 = body.IndexOf('\n', tailStart); if (nl2 >= 0 && nl2 - tailStart <= 240) tailStart = nl2 + 1; }
            tailStart = Math.Min(tailStart, body.Length);
            tailOut = body.Substring(tailStart);
            string mid = body.Substring(0, tailStart);
            midOut = SampleMiddle(mid, bodyBudget - tailOut.Length);
        }

        long omitted = Math.Max(0, text.Length - headOut.Length - midOut.Length - tailOut.Length);
        var sb = new StringBuilder();
        if (headOut.Length > 0) sb.Append(headOut).Append("\n\n");
        if (midOut.Length > 0)
            sb.Append(midOut).Append("\n[……中间约 ").Append(omitted)
              .Append(" 字符过长，已按行抽样压缩，仅保留各行要点……]\n\n");
        else
            sb.Append("[上下文过长：已自动省略约 ").Append(omitted)
              .Append(" 字符，仅保留系统指令与最近对话]\n\n");
        sb.Append(tailOut);
        r.text = sb.ToString().Trim();
        r.truncated = true;
        r.omittedChars = omitted;
    }

    /// <summary>中段压缩：按行抽样保留骨架，而不是把中间整段丢掉（模型仍能看到每段要点）。</summary>
    private static string SampleMiddle(string mid, long budget)
    {
        if (budget <= 0 || mid.Length == 0) return "";
        if (mid.Length <= budget) return mid;
        string[] lines = mid.Split('\n');
        int n = lines.Length;
        if (n <= 1) return mid.Substring(0, (int)Math.Min(mid.Length, budget));
        int keepLines = (int)Math.Max(1L, budget / 80);          // 每行按 80 字符均摊
        int step = Math.Max(1, n / Math.Max(1, keepLines));
        var sb = new StringBuilder();
        for (int i = 0; i < n; i += step)
        {
            string ln = lines[i];
            if (ln.Length > 200) ln = ln.Substring(0, 200) + "…";
            if (sb.Length + ln.Length + 1 > budget) break;
            sb.Append(ln).Append('\n');
        }
        return sb.ToString();
    }

    private static string BuildStateless(JArr messages, string toolBlock, string formatBlock, Result r)
    {
        var sb = new StringBuilder();
        var sys = new StringBuilder();
        for (int i = 0; i < messages.Count; i++)
        {
            var m = messages[i] as JObj;
            if (m == null) continue;
            if (m.Str("role") == "system")
            {
                string t = ContentToText(m.Get("content"), r, false);
                if (t.Length > 0) { if (sys.Length > 0) sys.Append("\n\n"); sys.Append(t); }
            }
        }
        string sysAll = sys.ToString().Trim();
        var body = new StringBuilder();
        if (sysAll.Length > 0) body.Append("【系统指令】\n").Append(sysAll);
        if (toolBlock.Length > 0) { if (body.Length > 0) body.Append("\n\n"); body.Append(toolBlock); }
        if (formatBlock.Length > 0) { if (body.Length > 0) body.Append("\n\n"); body.Append(formatBlock); }
        if (body.Length > 0) body.Append("\n\n");

        for (int i = 0; i < messages.Count; i++)
        {
            var m = messages[i] as JObj;
            if (m == null) continue;
            string role = m.Str("role");
            if (role == "system") continue;
            if (role == "assistant") AppendAssistant(m, body, r);
            else if (role == "tool" || role == "function")
            {
                string t = ContentToText(m.Get("content"), r, false);
                if (body.Length > 0) body.Append("\n\n");
                body.Append(TOOL_OUT_B).Append(t).Append(TOOL_OUT_E);
            }
            else
            {
                string t = ContentToText(m.Get("content"), r, true);
                if (t.Length > 0) { if (body.Length > 0) body.Append("\n\n"); body.Append(t); }
            }
        }
        return body.ToString().Trim();
    }

    private static void AppendAssistant(JObj m, StringBuilder body, Result r)
    {
        string t = ContentToText(m.Get("content"), r, false);
        var calls = m.Arr("tool_calls");
        var s = new StringBuilder();
        if (t.Length > 0) s.Append(t);
        if (calls != null && calls.Count > 0)
        {
            var arr = new StringBuilder();
            for (int i = 0; i < calls.Count; i++)
            {
                var tc = calls[i] as JObj;
                var fn = tc?.Obj("function");
                if (fn == null) continue;
                if (arr.Length > 0) arr.Append(", ");
                arr.Append("{\"name\": ").Append(Json.Quote(fn.Str("name"))).Append(", \"arguments\": ")
                   .Append(SafeArgs(fn.Str("arguments"))).Append("}");
            }
            if (arr.Length > 0) s.Append(TOOL_START).Append("[").Append(arr).Append("]").Append(TOOL_END);
        }
        if (s.Length > 0)
        {
            if (body.Length > 0) body.Append("\n\n");
            body.Append(s);
        }
    }

    private static string SafeArgs(string args)
    {
        string a = (args ?? "").Trim();
        if (a.Length == 0) return "{}";
        if (Json.TryParse(a) is JObj || Json.TryParse(a) is JArr) return a;
        return Json.Quote(a);
    }

    /// <summary>content 可能是字符串，也可能是 parts 数组；text 部分拼文本，image/file 部分收集为附件。</summary>
    private static string ContentToText(JVal content, Result r, bool collectImages)
    {
        if (content == null) return "";
        if (content is JStr js) return js.V.Trim();
        if (!(content is JArr parts)) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i] as JObj;
            if (p == null) continue;
            string type = p.Str("type");
            if (type == "text" || type == "input_text")
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(p.Str("text"));
            }
            else if (type == "image_url")
            {
                var iu = p.Obj("image_url");
                string url = iu != null ? iu.Str("url") : p.Str("image_url");
                var a = ToAttachment(url, "image");
                if (a != null) { r.attachments.Add(a); if (collectImages) sb.Append("[已附加图片 ").Append(a.Name).Append("]"); }
            }
            else if (type == "input_image")
            {
                string url = p.Str("image_url");
                var a = ToAttachment(url, "image");
                if (a != null) { r.attachments.Add(a); if (collectImages) sb.Append("[已附加图片 ").Append(a.Name).Append("]"); }
            }
            else if (type == "file" || type == "input_file")
            {
                var f = p.Obj("file") ?? p;
                string name = f.Str("filename", f.Str("name", "file"));
                string data = f.Str("file_data", f.Str("data", ""));
                if (data.StartsWith("data:"))
                {
                    var du = DataUrl.Parse(data);
                    if (du != null) { r.attachments.Add(new Attachment(name, du.Mime, du.B64)); sb.Append("[已附加文件 ").Append(name).Append("]"); }
                }
                else if (data.StartsWith("http"))
                {
                    var a = Downloader.Fetch(data, name);
                    if (a != null) { r.attachments.Add(a); sb.Append("[已附加文件 ").Append(name).Append("]"); }
                }
            }
        }
        return sb.ToString().Trim();
    }

    private static Attachment ToAttachment(string url, string kind)
    {
        if (string.IsNullOrEmpty(url)) return null;
        string stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        if (url.StartsWith("data:"))
        {
            var du = DataUrl.Parse(url);
            if (du == null) return null;
            string ext = du.Mime.Contains("png") ? ".png"
                : (du.Mime.Contains("jpeg") || du.Mime.Contains("jpg")) ? ".jpg"
                : du.Mime.Contains("gif") ? ".gif"
                : du.Mime.Contains("webp") ? ".webp" : "";
            return new Attachment(kind + "-" + stamp + ext, du.Mime, du.B64);
        }
        if (url.StartsWith("http"))
        {
            return Downloader.Fetch(url, kind + "-" + stamp);
        }
        return null;
    }

    private static string ResponseFormatBlock(JObj rf)
    {
        if (rf == null) return "";
        string type = rf.Str("type");
        if (type == "json_object") return "请直接输出合法的 JSON 对象，不要包含 markdown 代码块标记或解释性文字。";
        if (type == "json_schema")
        {
            var js = rf.Obj("json_schema");
            return "请以 JSON 形式输出，并遵守以下 JSON Schema：\n" + (js == null ? "{}" : js.ToJson());
        }
        return "";
    }

    /// <summary>收集工具名（兼容 function.name 与顶层 name 两种形态）。</summary>
    private static void CollectToolNames(JArr tools, List<string> outNames)
    {
        if (tools == null) return;
        for (int i = 0; i < tools.Count; i++)
        {
            var t = tools[i] as JObj;
            if (t == null) continue;
            var fn = t.Obj("function");
            string n = (fn != null ? fn.Str("name", "") : t.Str("name", "")).Trim();
            if (n.Length > 0 && !outNames.Contains(n)) outNames.Add(n);
        }
    }

    /// <summary>
    /// 展开 parameters schema 为「参数清单 + 按声明类型的示例 arguments」。
    /// 不再把 schema 原文直接当作示例值（那会让模型照着 schema 形状输出）。
    /// </summary>
    private static void DescribeParams(string prmsJson, out string listText, out string exampleArgs)
    {
        var sb = new StringBuilder();
        var ex = new JObj();
        JObj schema = null;
        try { schema = Json.TryParse(prmsJson ?? "") as JObj; } catch { }
        var props = schema?.Obj("properties");
        var required = new HashSet<string>(StringComparer.Ordinal);
        var reqArr = schema?.Arr("required");
        if (reqArr != null)
            foreach (var x in reqArr.Items)
                if (x is JStr rs) required.Add(rs.V);
        if (props != null)
        {
            foreach (string k in props.Keys)
            {
                var p = props.Obj(k);
                var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectSchemaTypes(p, types);
                string tname = types.Count == 0 ? "any" : string.Join("|", types);
                string d = (p == null ? "" : p.Str("description", "")).Replace("\n", " ").Trim();
                if (d.Length > 120) d = d.Substring(0, 120) + "…";
                sb.Append("    - `").Append(k).Append("` (").Append(tname).Append(")")
                  .Append(required.Contains(k) ? " 【必填】" : "");
                if (d.Length > 0) sb.Append(" — ").Append(d);
                sb.Append("\n");
                ex.Set(k, SampleValue(types, p));
            }
        }
        listText = sb.ToString();
        exampleArgs = ex.Count > 0 ? ex.ToJson() : "{}";
    }

    private static void CollectSchemaTypes(JObj node, HashSet<string> outTypes)
    {
        if (node == null) return;
        var tp = node.Get("type");
        if (tp is JStr ts && ts.V.Trim().Length > 0) outTypes.Add(ts.V.Trim().ToLowerInvariant());
        else if (tp is JArr ta)
            foreach (var x in ta.Items)
                if (x is JStr xs) outTypes.Add(xs.V.Trim().ToLowerInvariant());
        foreach (string key in new[] { "anyOf", "oneOf", "allOf" })
        {
            var arr = node.Arr(key);
            if (arr == null) continue;
            foreach (var x in arr.Items) CollectSchemaTypes(x as JObj, outTypes);
        }
    }

    private static JVal SampleValue(HashSet<string> types, JObj node)
    {
        var en = node?.Arr("enum");
        if (en != null && en.Count > 0 && en[0] is JStr es) return new JStr(es.V);
        if (types.Contains("boolean")) return JBool.T;
        if (types.Contains("integer") || types.Contains("number")) return JNum.Of(0);
        if (types.Contains("array")) return new JArr();
        if (types.Contains("object")) return new JObj();
        return new JStr("字符串");
    }

    private static string BuildToolBlock(JArr tools, JObj req)
    {
        var sb = new StringBuilder();
        sb.Append("你可以使用以下工具：\n");
        var names = new List<string>();
        for (int i = 0; i < tools.Count; i++)
        {
            var t = tools[i] as JObj;
            if (t == null) continue;
            var fn = t.Obj("function");
            if (fn == null) continue;
            string name = fn.Str("name");
            if (name.Length == 0) continue;
            names.Add(name);
            string prms = fn.Str("parameters", "{}");
            string desc = fn.Str("description", "").Trim();
            sb.Append("- **").Append(name).Append("** (function):\n");
            if (desc.Length > 0)
                sb.Append("  - 说明: ").Append(desc.Replace("\n", " ").Replace("```", "[代码块]")).Append("\n");
            DescribeParams(prms, out string plist, out string pex);
            sb.Append("  - 参数（**必须严格按括号里声明的类型写值**）:\n");
            sb.Append(plist.Length == 0 ? "    - 无\n" : plist);
            sb.Append("  - 调用示例: `").Append(TOOL_START).Append("[{\"name\": \"").Append(name)
              .Append("\", \"arguments\": ").Append(pex).Append("}]").Append(TOOL_END).Append("`\n");
        }

        sb.Append("\n**工具调用格式 — 请严格遵守：**\n\n");
        sb.Append("将 JSON 数组包裹在工具调用标记中：\n\n");
        sb.Append(TOOL_START).Append("[{\"name\": \"工具名\", \"arguments\": {参数JSON}}]").Append(TOOL_END).Append("\n\n");
        sb.Append("**规则：**\n\n");
        sb.Append("1. 决定调用工具时，响应中**只允许**出现工具调用文本本身，禁止任何解释、前缀、总结、问候语。\n");
        sb.Append("2. JSON 数组必须以 `").Append(TOOL_START).Append("` 开头、以 `").Append(TOOL_END).Append("` 结尾，完整包裹。\n");
        sb.Append("3. 所有工具调用放在**一个** JSON 数组中，多个用逗号分隔。\n");
        sb.Append("4. 输出 `").Append(TOOL_END).Append("` 后立即停止，不要添加后续文字。\n");
        sb.Append("5. 不要用 markdown 代码块包裹工具调用。\n");
        sb.Append("6. 字符串参数值用**双引号**（标准 JSON）。\n");
        sb.Append("7. 不要将工具调用或最终回复放进思考内容里。\n");
        sb.Append("8. `arguments` 必须是一个 **JSON 对象**，不要把它整体再写成字符串（禁止 `\"arguments\": \"{...}\"` 这种写法）。\n");
        sb.Append("9. 若某个参数值本身就是一段 JSON 文本，则该值内部的双引号只需要转义**一层**，请严格照下方示例的写法，不要漏转义、也不要多转义。\n");
        sb.Append("10. **严格按照参数声明的类型写值（非常重要）**：声明为 `string` 的参数，其值必须是**字符串**——"
                + "如果这个字符串的内容本身是一段 JSON，请把它整段序列化成文本（内部双引号用 `\\\"` 转义一层），"
                + "例如 `\"params\": \"{\\\"function\\\":\\\"() => 1\\\"}\"`；"
                + "声明为 `object` / `array` 的参数才写对象 / 数组。"
                + "严禁把声明为 `string` 的参数写成对象（宿主会对该字符串再解析一次，传对象会直接报错），"
                + "也严禁把声明为 `object` 的参数写成字符串。\n");
        sb.Append("11. 严禁在正文、思考、代码块或示例中原样写出工具调用标记本身。"
                + "若需要说明格式，请用「工具调用开始标记 / 结束标记」这样的文字描述；"
                + "正文里出现真实标记会被系统当成工具调用，导致你后面的内容被截断。\n");
        sb.Append("12. **不要使用网页自带的联网搜索**：只通过上面列出的工具获取外部信息。"
                + "网页搜索的结果会与工具调用混淆，请始终用工具调用标记来请求工具。\n");
        if (names.Count > 0)
        {
            string a = names[0];
            sb.Append("\n**示例**（调用一个工具）：\n");
            sb.Append(TOOL_START).Append("[{\"name\": \"").Append(a).Append("\", \"arguments\": {}}]").Append(TOOL_END);
            if (names.Count >= 2)
            {
                sb.Append("\n\n**示例**（并行调用两个工具）：\n");
                sb.Append(TOOL_START).Append("[{\"name\": \"").Append(names[0]).Append("\", \"arguments\": {}}, {\"name\": \"")
                  .Append(names[1]).Append("\", \"arguments\": {}}]").Append(TOOL_END);
            }
        }
        sb.Append("\n**示例**（参数值里含 JSON 字符串时，注意只转义一层）：\n");
        sb.Append(TOOL_START)
          .Append("[{\"name\": \"example\", \"arguments\": {\"params\": {\"files\": \"[{\\\"field_name\\\": \\\"a.txt\\\"}]\"}}}]")
          .Append(TOOL_END);
        string tc = req.Str("tool_choice", "");
        if (tc == "required") sb.Append("\n\n**注意：你必须调用一个或多个工具。**");
        return sb.ToString();
    }

    /// <summary>data:image/png;base64,xxxx</summary>
    public sealed class DataUrl
    {
        public string Mime, B64;

        public static DataUrl Parse(string s)
        {
            try
            {
                int comma = s.IndexOf(',');
                if (comma < 0) return null;
                string head = s.Substring(5, comma - 5); // after "data:"
                string b64 = s.Substring(comma + 1);
                string mime = head;
                int semi = head.IndexOf(';');
                if (semi >= 0) mime = head.Substring(0, semi);
                if (mime.Length == 0) mime = "application/octet-stream";
                return new DataUrl { Mime = mime, B64 = b64.Trim() };
            }
            catch (Exception) { return null; }
        }
    }
}
