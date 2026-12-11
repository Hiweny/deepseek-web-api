package com.hiweny.dswebapi;

import android.content.Context;
import android.content.SharedPreferences;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.List;
import java.util.UUID;

/** 多账号的持久化与配置项（应用私有 SharedPreferences，Cookie 属敏感数据，仅本机保存）。 */
public final class AccountVault {
    private static final String PREF = "dswb_accounts";
    /** localStorage 快照单独存一个文件，避免每次 persist 主列表时重复写几 MB。 */
    private static final String PREF_LS = "dswb_accounts_ls";
    private static final String K_LIST = "list";
    private static final String K_LIST_BAK = "list_bak";
    private static final String K_ACTIVE = "active";
    private static final String K_ROTATE = "rotate";
    private static final String K_LIMIT = "limit";
    private static final String K_COOLDOWN = "cooldown";
    private static final String K_SINGLE = "single_mode";

    private AccountVault() {}

    public static SharedPreferences sp(Context c) {
        return c.getApplicationContext().getSharedPreferences(PREF, Context.MODE_PRIVATE);
    }

    public static List<AccountSlot> load(Context c) {
        List<AccountSlot> out = parse(sp(c).getString(K_LIST, ""));
        if (out.isEmpty()) {
            // 主副本读不出来（被清空/写坏）时回退到备份，避免整份账号消失
            List<AccountSlot> bak = parse(sp(c).getString(K_LIST_BAK, ""));
            if (!bak.isEmpty()) {
                Util.log("主账号列表为空或损坏，已从备份恢复 " + bak.size() + " 个账号");
                out = bak;
            }
        }
        int cookies = 0;
        for (AccountSlot s : out) cookies += Util.cookieCount(s.cookies);
        Util.log("账号已载入: " + out.size() + " 个 / Cookie 共 " + cookies + " 条");
        return out;
    }

    private static List<AccountSlot> parse(String raw) {
        List<AccountSlot> out = new ArrayList<>();
        if (raw == null || raw.isEmpty()) return out;
        try {
            JSONArray arr = new JSONArray(raw);
            for (int i = 0; i < arr.length(); i++) {
                JSONObject o = arr.optJSONObject(i);
                if (o != null) {
                    AccountSlot s = AccountSlot.fromJson(o);
                    if (s.id == null || s.id.isEmpty()) s.id = newId();
                    out.add(s);
                }
            }
        } catch (Throwable t) {
            Util.log("解析账号列表失败: " + t.getMessage());
        }
        return out;
    }

    /** 本地是否存过账号数据（用于区分「从未添加」和「读取失败」）。 */
    public static boolean hasStoredData(Context c) {
        try {
            String raw = sp(c).getString(K_LIST, "");
            return raw != null && !raw.isEmpty();
        } catch (Throwable t) { return false; }
    }

    /**
     * 保存账号列表：commit 同步落盘 + 回读校验 + 保留上一份备份。
     * 关键数据不能用 apply()，进程被杀时可能丢。
     */
    public static void save(Context c, List<AccountSlot> list) {
        try {
            SharedPreferences sp = sp(c);
            String old = sp.getString(K_LIST, "");
            if (list.isEmpty() && old != null && !old.isEmpty()) {
                Util.log("拒绝用空列表覆盖已有账号数据（保护）");
                return;
            }
            JSONArray arr = new JSONArray();
            for (AccountSlot s : list) arr.put(s.toJson());
            String raw = arr.toString();

            SharedPreferences.Editor e = sp.edit();
            if (old != null && !old.isEmpty()) e.putString(K_LIST_BAK, old);
            e.putString(K_LIST, raw);
            boolean ok = e.commit();

            int back = -1;
            try { back = new JSONArray(sp.getString(K_LIST, "")).length(); } catch (Throwable ignored) {}
            int cookies = 0;
            for (AccountSlot s : list) cookies += Util.cookieCount(s.cookies);
            Util.log("账号已保存: " + list.size() + " 个 / Cookie " + cookies + " 条 / "
                    + raw.length() + " 字节 / 落盘=" + ok + " / 回读=" + back);
            if (!ok || back != list.size()) Util.log("警告：账号数据写入不一致，已保留备份");
        } catch (Throwable t) {
            Util.log("保存账号列表失败: " + t.getMessage());
        }
    }

    /** v1.3.0：多账号移除后，一次性清掉遗留的账号快照（不影响 WebView 当前登录态）。 */
    public static void wipeLegacy(Context c) {
        try {
            if (sp(c).getBoolean("multi_removed_v130", false)) return;
            sp(c).edit().clear().commit();
            sp(c).edit().putBoolean("multi_removed_v130", true).commit();
            c.getApplicationContext().getSharedPreferences(PREF_LS, Context.MODE_PRIVATE)
                    .edit().clear().commit();
            Util.log("多账号已移除：已清理遗留账号快照，当前为单账号模式");
        } catch (Throwable t) {
            Util.log("清理遗留账号数据失败: " + t.getMessage());
        }
    }

    public static String activeId(Context c) { return sp(c).getString(K_ACTIVE, ""); }
    public static void setActiveId(Context c, String id) { sp(c).edit().putString(K_ACTIVE, id == null ? "" : id).apply(); }

    /** 单账号模式：完全不切 Cookie、不轮换，登录态交给 WebView 自己维护（最稳）。 */
    public static boolean singleMode(Context c) { return sp(c).getBoolean(K_SINGLE, false); }
    public static void setSingleMode(Context c, boolean v) { sp(c).edit().putBoolean(K_SINGLE, v).apply(); }

    public static boolean rotateEnabled(Context c) { return sp(c).getBoolean(K_ROTATE, true); }
    public static void setRotateEnabled(Context c, boolean v) { sp(c).edit().putBoolean(K_ROTATE, v).apply(); }

    /** 同一账号在同一对话里最多连发几次。 */
    public static int sendLimit(Context c) {
        int v = sp(c).getInt(K_LIMIT, 3);
        return v < 1 ? 1 : (v > 50 ? 50 : v);
    }
    public static void setSendLimit(Context c, int v) { sp(c).edit().putInt(K_LIMIT, Math.max(1, Math.min(50, v))).apply(); }

    /** 命中「消息发送频繁」后的冷却分钟数。 */
    public static int cooldownMin(Context c) {
        int v = sp(c).getInt(K_COOLDOWN, 30);
        return v < 0 ? 0 : (v > 720 ? 720 : v);
    }
    public static void setCooldownMin(Context c, int v) { sp(c).edit().putInt(K_COOLDOWN, Math.max(0, Math.min(720, v))).apply(); }

    public static void saveStorage(Context c, String id, String b64) {
        if (id == null || id.isEmpty()) return;
        try {
            c.getApplicationContext().getSharedPreferences(PREF_LS, Context.MODE_PRIVATE)
                    .edit().putString(id, b64 == null ? "" : b64).apply();
        } catch (Throwable ignored) {}
    }

    public static String loadStorage(Context c, String id) {
        if (id == null || id.isEmpty()) return "";
        try {
            return c.getApplicationContext().getSharedPreferences(PREF_LS, Context.MODE_PRIVATE)
                    .getString(id, "");
        } catch (Throwable t) { return ""; }
    }

    public static void removeStorage(Context c, String id) {
        if (id == null || id.isEmpty()) return;
        try {
            c.getApplicationContext().getSharedPreferences(PREF_LS, Context.MODE_PRIVATE)
                    .edit().remove(id).apply();
        } catch (Throwable ignored) {}
    }

    public static String newId() { return UUID.randomUUID().toString().replace("-", "").substring(0, 10); }
}
