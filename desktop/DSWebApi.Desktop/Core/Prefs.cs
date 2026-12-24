namespace DSWebApi.Desktop.Core;

/// <summary>设置持久化（%LOCALAPPDATA%\DeepSeekWebAPI\settings.json）。默认值与 APK 一致。</summary>
public static class Prefs
{
    private static readonly object _lk = new object();
    private static JObj _data = new JObj();

    private static string FilePath =>
        Path.Combine(Log.Dir ?? Path.GetTempPath(), "settings.json");

    public static void Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var t = File.ReadAllText(FilePath);
                var v = Json.TryParse(t);
                if (v is JObj o) { lock (_lk) _data = o; }
            }
            Migrate();
        }
        catch (Exception e) { Log.Write("读取设置失败(用默认值): " + e.Message); }
    }

    /// <summary>旧版默认值迁移：2026-11 起网页端单次输入上限收紧到约 4 万字，旧的 1500000 必然被拒。</summary>
    private static void Migrate()
    {
        if (!_data.Has("max_prompt_chars")) return;
        int v = GetInt("max_prompt_chars", 38000);
        if (v > 100000)
        {
            Set("max_prompt_chars", 38000);
            Log.Write("迁移设置：max_prompt_chars " + v + " → 38000（网页端单次输入上限已收紧到约 4 万字）");
        }
    }

    public static void Save()
    {
        try
        {
            string json;
            lock (_lk) json = _data.ToJson();
            File.WriteAllText(FilePath, json);
        }
        catch (Exception e) { Log.Write("保存设置失败: " + e.Message); }
    }

    /* ---------------- 读取 ---------------- */

    public static int GetInt(string key, int def)
    {
        lock (_lk) return _data.Int(key, def);
    }

    public static string GetStr(string key, string def)
    {
        lock (_lk)
        {
            if (!_data.Has(key)) return def;
            return _data.Str(key, def);
        }
    }

    public static bool GetBool(string key, bool def)
    {
        lock (_lk)
        {
            if (!_data.Has(key)) return def;
            return _data.Bool(key, def);
        }
    }

    /* ---------------- 写入 ---------------- */

    public static void Set(string key, int v) { lock (_lk) _data.Set(key, (long)v); SaveSafe(); }
    public static void Set(string key, string v) { lock (_lk) _data.Set(key, v ?? ""); SaveSafe(); }
    public static void Set(string key, bool v) { lock (_lk) _data.Set(key, v); SaveSafe(); }
    public static void Remove(string key) { lock (_lk) _data.Remove(key); SaveSafe(); }

    private static void SaveSafe()
    {
        try { Save(); } catch { }
    }

    /* ---------------- 语义化访问（对齐 APK 的键与默认值） ---------------- */

    public static int Port { get => GetInt("port", 8787); set => Set("port", value); }
    public static int ActivePort { get => GetInt("port_active", 0); set => Set("port_active", value); }
    public static string ApiKey { get => GetStr("api_key", "sk-deepseek"); set => Set("api_key", value); }
    public static int TimeoutSec { get => GetInt("timeout", 300); set => Set("timeout", value); }
    public static string ThinkingMode { get => GetStr("thinking_mode", "on"); set => Set("thinking_mode", value); }
    public static string SearchMode { get => GetStr("search_mode", "off"); set => Set("search_mode", value); }
    public static bool Stateless { get => GetBool("stateless", true); set => Set("stateless", value); }
    public static bool AutoNewChat { get => GetBool("auto_newchat", true); set => Set("auto_newchat", value); }
    public static int ContextTokens { get => GetInt("context_tokens", 1000000); set => Set("context_tokens", value); }
    public static int NewChatThreshold { get => GetInt("newchat_threshold", 70); set => Set("newchat_threshold", value); }
    /// <summary>单请求 prompt 字符上限（超出按行抽样压缩中段；0 = 不限制）。
    /// 2026-11 起网页端把 C 端单次输入压到约 4 万字，默认取 38000 留余量；旧值 1500000 会被上游拒绝。</summary>
    public static int MaxPromptChars { get => GetInt("max_prompt_chars", 38000); set => Set("max_prompt_chars", value); }
    /// <summary>单请求图片附件数量上限（只保留最近 N 张；0 = 不限制）。网页端实测成功 40 张、失败 52 张，默认取 40。</summary>
    public static int MaxRefImages { get => GetInt("max_ref_images", 40); set => Set("max_ref_images", value); }

    // 桌面端特有
    public static bool CloseToTray { get => GetBool("close_to_tray", true); set => Set("close_to_tray", value); }
    public static bool AutoStart { get => GetBool("autostart", false); set => Set("autostart", value); }
    public static bool LanEnabled { get => GetBool("lan_enabled", true); set => Set("lan_enabled", value); }
    public static bool StartOnBootServer { get => GetBool("server_on_boot", true); set => Set("server_on_boot", value); }
    /* ---- 多账号轮换（桌面端特有） ---- */
    /// <summary>多账号轮换总开关（关闭时与单账号版本行为完全一致）。</summary>
    public static bool RotateEnabled { get => GetBool("rotate_enabled", false); set => Set("rotate_enabled", value); }
    /// <summary>同一账号在同一个对话里最多连发几次，到点换下一个账号（默认 2）。</summary>
    public static int SessionSendLimit { get => GetInt("chat_send_limit", 2); set => Set("chat_send_limit", value); }
    /// <summary>命中「消息发送频繁」后的冷却分钟数（默认 30）。</summary>
    public static int CooldownMinutes { get => GetInt("cooldown_minutes", 30); set => Set("cooldown_minutes", value); }
    /// <summary>账号槽列表（JSON 数组持久化）。</summary>
    public static string AccountsJson { get => GetStr("accounts", ""); set => Set("accounts", value ?? ""); }

    /// <summary>界面缩放百分比（等比放大整套 UI 的字号与控件）。</summary>
    public static int UiScalePct { get => GetInt("ui_scale_pct", 100); set => Set("ui_scale_pct", value); }

    /* ---- 内网穿透（Cloudflare Tunnel，桌面端特有） ---- */
    /// <summary>是否启用公网访问（Cloudflare Tunnel）。</summary>
    public static bool TunnelEnabled { get => GetBool("tunnel_enabled", false); set => Set("tunnel_enabled", value); }
    /// <summary>Cloudflare API Token（只保存在本机设置文件，勿外传）。</summary>
    public static string TunnelApiToken { get => GetStr("tunnel_api_token", ""); set => Set("tunnel_api_token", value ?? ""); }
    /// <summary>公网域名（如 ds.hiweny.kdns.fr）。换了域名改这里即可，下次启动自动重新绑定。</summary>
    public static string TunnelHostname { get => GetStr("tunnel_hostname", "ds.hiweny.kdns.fr"); set => Set("tunnel_hostname", value ?? ""); }
    /// <summary>上次使用的隧道 id（缓存）。</summary>
    public static string TunnelId { get => GetStr("tunnel_id", ""); set => Set("tunnel_id", value ?? ""); }
    /// <summary>cloudflared.exe 路径（留空=自动下载到数据目录）。</summary>
    public static string CloudflaredPath { get => GetStr("cloudflared_path", ""); set => Set("cloudflared_path", value ?? ""); }
}
