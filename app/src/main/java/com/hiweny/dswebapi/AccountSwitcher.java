package com.hiweny.dswebapi;

import android.os.Handler;
import android.os.Looper;
import android.webkit.CookieManager;
import android.webkit.WebView;

import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;

/**
 * 账号切换器：把「一个账号」实现为一份 Cookie 快照。
 *
 * 切换流程（全部在主线程执行 CookieManager 操作，其他线程用 latch 等待）：
 *   1. 把当前登录态快照回当前账号；
 *   2. removeAllCookies → 逐条写入目标账号的 Cookie；
 *   3. 清空 localStorage / sessionStorage（避免旧账号的缓存串味）；
 *   4. 重新加载 chat.deepseek.com，等待 probe 报「已登录」。
 */
public final class AccountSwitcher {
    /**
     * v1.3.0：多账号整体移除。
     * Cookie 快照切换在 Android WebView 上不可靠（getCookie 不带属性，重写后必然丢状态），
     * 这里做成硬开关，任何残留调用都不会再动浏览器 Cookie。
     */
    private static final boolean ENABLED = false;
    public static final String URL = "https://chat.deepseek.com/";
    private static final long COOKIE_WAIT_MS = 5000L;
    private static final long STORAGE_WAIT_MS = 2000L;

    private AccountSwitcher() {}

    /** 读取当前 WebView 在 chat.deepseek.com 下的完整 Cookie 串（含 httpOnly）。 */
    public static String readCookies() {
        if (!ENABLED) return "";
        final String[] out = {""};
        final CountDownLatch l = new CountDownLatch(1);
        WebHost.runOnMain(() -> {
            try {
                CookieManager cm = CookieManager.getInstance();
                cm.setAcceptCookie(true);
                String u = URL;
                WebView wv = WebHost.get();
                if (wv != null) {
                    String cur = wv.getUrl();
                    if (cur != null && cur.contains("deepseek.com")) u = cur;   // 用当前页面读，少漏 path
                }
                String c = cm.getCookie(u);
                out[0] = c == null ? "" : c;
            } catch (Throwable t) {
                Util.log("读取 Cookie 失败: " + t.getMessage());
            } finally {
                l.countDown();
            }
        });
        try { l.await(3, TimeUnit.SECONDS); } catch (InterruptedException ignored) {}
        return out[0];
    }

    /** 把当前登录态写回账号槽（不打印 Cookie 内容）。 */
    public static void snapshot(AccountSlot s) {
        if (s == null) return;
        String c = readCookies();
        if (!c.isEmpty()) {
            s.cookies = c;
            s.lastLoginAt = System.currentTimeMillis();
            s.loggedIn = true;
        }
    }

    /**
     * 原地给当前已有的 Cookie 补写有效期（不清空、不删除），用于把历史遗留的
     * 会话 Cookie 升级成 1 年持久 Cookie。
     */
    public static void refreshCookieExpiry(String cookies) {
        if (!ENABLED) return;
        if (cookies == null || cookies.isEmpty()) return;
        WebHost.runOnMain(() -> {
            try {
                CookieManager cm = CookieManager.getInstance();
                cm.setAcceptCookie(true);
                for (String p : cookies.split(";")) {
                    String t = p.trim();
                    if (t.isEmpty() || t.indexOf('=') <= 0) continue;
                    cm.setCookie(URL, t + "; Path=/; Max-Age=31536000; Secure");
                }
                cm.flush();
            } catch (Throwable t) {
                Util.log("补写 Cookie 有效期失败: " + t.getMessage());
            }
        });
    }

    /**
     * 用目标账号的 Cookie 覆盖当前浏览器登录态（空串 = 全清）。
     * 返回 true 表示「已清空 + 已写入 + 回读能对上关键 Cookie」。
     */
    public static boolean applyCookies(String cookies, long waitMs) {
        if (!ENABLED) return false;
        final String kvAll = cookies == null ? "" : cookies;
        final boolean[] ok = {false};
        final CountDownLatch l = new CountDownLatch(1);
        WebHost.runOnMain(() -> {
            final CookieManager cm = CookieManager.getInstance();
            try {
                cm.setAcceptCookie(true);
                cm.removeAllCookies(v -> {
                    try {
                        if (!kvAll.isEmpty()) {
                            String[] parts = kvAll.split(";");
                            for (String p : parts) {
                                String t = p.trim();
                                if (t.isEmpty()) continue;
                                int eq = t.indexOf('=');
                                if (eq <= 0) continue;
                                // 必须带 Max-Age：getCookie 只给 name=value，不带属性；不补有效期就会退化成
                                // 会话 Cookie，WebView 进程一被回收/App 重启就整份登录态消失
                                cm.setCookie(URL, t + "; Path=/; Max-Age=31536000; Secure");
                            }
                        }
                        cm.flush();
                    } catch (Throwable e) {
                        Util.log("写入 Cookie 失败: " + e.getMessage());
                    }
                    // setCookie 是异步落盘的，稍等再回读一次，确认真的写进去了
                    new Handler(Looper.getMainLooper()).postDelayed(() -> {
                        try {
                            String now = cm.getCookie(URL);
                            int got = Util.cookieCount(now);
                            int want = Util.cookieCount(kvAll);
                            String key = firstPair(kvAll);
                            boolean matched = key.isEmpty() || containsPair(now, key);
                            ok[0] = kvAll.isEmpty() || (got > 0 && matched);
                            if (want > 0 && !ok[0]) {
                                Util.log("警告：Cookie 写回 " + want + " 条，回读 " + got + " 条，关键项 "
                                        + (matched ? "匹配" : "缺失"));
                            } else if (want > 0) {
                                Util.log("Cookie 写回 " + want + " 条，回读 " + got + " 条（已确认）");
                            }
                        } catch (Throwable ignored) {}
                        l.countDown();
                    }, 300);
                });
            } catch (Throwable t) {
                Util.log("清空 Cookie 失败: " + t.getMessage());
                l.countDown();
            }
        });
        try { l.await(waitMs, TimeUnit.MILLISECONDS); } catch (InterruptedException ignored) {}
        return ok[0];
    }

    private static String firstPair(String all) {
        if (all == null || all.isEmpty()) return "";
        for (String p : all.split(";")) {
            String t = p.trim();
            if (t.isEmpty() || t.indexOf('=') <= 0) continue;
            if (t.length() > 400) t = t.substring(0, 400);   // 只用作特征比对
            return t;
        }
        return "";
    }

    private static boolean containsPair(String all, String one) {
        if (all == null || one == null || one.isEmpty()) return false;
        for (String p : all.split(";")) {
            if (p.trim().equals(one)) return true;
        }
        return false;
    }

    /** 读取当前页面的 localStorage（base64(JSON)）；超过 2MB 视为不可用，返回空串。 */
    public static String readStorage() {
        if (!ENABLED) return "";
        final String[] out = {""};
        final CountDownLatch l = new CountDownLatch(1);
        WebHost.runOnMain(() -> {
            WebView wv = WebHost.get();
            if (wv == null) { l.countDown(); return; }
            try {
                wv.evaluateJavascript(
                        "(function(){try{var o={};for(var i=0;i<localStorage.length;i++){var k=localStorage.key(i);o[k]=localStorage.getItem(k)}"
                        + "var s=JSON.stringify(o);if(s.length>2000000)return '';"
                        + "return btoa(unescape(encodeURIComponent(s)))}catch(e){return ''}})()",
                        v -> { out[0] = v == null ? "" : v; l.countDown(); });
            } catch (Throwable t) {
                l.countDown();
            }
        });
        try { l.await(2500, TimeUnit.MILLISECONDS); } catch (InterruptedException ignored) {}
        String v = out[0];
        if (v == null) return "";
        if (v.length() >= 2 && v.startsWith("\"") && v.endsWith("\"")) v = v.substring(1, v.length() - 1);
        if ("null".equals(v) || "\"\"".equals(v)) return "";
        return v;
    }

    /** 用快照覆盖当前页面的 localStorage；b64 为空则清空。 */
    public static void writeStorage(String b64, long waitMs) {
        if (!ENABLED) return;
        final String data = b64 == null ? "" : b64;
        final CountDownLatch l = new CountDownLatch(1);
        WebHost.runOnMain(() -> {
            WebView wv = WebHost.get();
            if (wv == null) { l.countDown(); return; }
            String js;
            if (data.isEmpty()) {
                js = "try{localStorage.clear();sessionStorage.clear();}catch(e){}";
            } else {
                js = "(function(){try{var d=JSON.parse(decodeURIComponent(escape(atob('" + data + "'))));"
                        + "localStorage.clear();for(var k in d)localStorage.setItem(k,d[k]);return 1}catch(e){return 0}})()";
            }
            try {
                wv.evaluateJavascript(js, v -> l.countDown());
            } catch (Throwable t) {
                l.countDown();
            }
        });
        try { l.await(waitMs, TimeUnit.MILLISECONDS); } catch (InterruptedException ignored) {}
    }

    /** 清空当前页面的 localStorage / sessionStorage。 */
    public static void clearStorage(long waitMs) {
        final CountDownLatch l = new CountDownLatch(1);
        WebHost.runOnMain(() -> {
            WebView wv = WebHost.get();
            if (wv == null) { l.countDown(); return; }
            try {
                wv.evaluateJavascript(
                        "try{localStorage.clear();sessionStorage.clear();}catch(e){}",
                        v -> l.countDown());
            } catch (Throwable t) {
                l.countDown();
            }
        });
        try { l.await(waitMs, TimeUnit.MILLISECONDS); } catch (InterruptedException ignored) {}
    }

    /** 等待页面重新加载并 probe 出「已登录」。 */
    public static boolean awaitReady(long timeoutMs) {
        return awaitReady(-1L, timeoutMs);
    }

    /**
     * 等待「确实重新加载过（loadSeq 前进）」且 probe 出已登录。
     * beforeSeq < 0 表示不要求重新加载（只探活）。
     */
    public static boolean awaitReady(long beforeSeq, long timeoutMs) {
        long end = System.currentTimeMillis() + Math.max(1000L, timeoutMs);
        while (System.currentTimeMillis() < end) {
            if (WebHost.loadSeq() > beforeSeq && WebHost.isReady() && ApiService.probeLoggedIn()) return true;
            if (Thread.currentThread().isInterrupted()) return false;
            try { Thread.sleep(200L); } catch (InterruptedException e) { return false; }
        }
        return WebHost.loadSeq() > beforeSeq && WebHost.isReady() && ApiService.probeLoggedIn();
    }

    /**
     * 切换到目标账号。current 为当前正在用的账号（可为 null），用于先做快照。
     * 返回 true 表示页面已就绪且登录态有效。
     */
    public static boolean switchTo(AccountSlot target, AccountSlot current, long timeoutMs) {
        if (!ENABLED) return false;
        if (target == null) return false;

        if (!target.hasCookie()) {
            // 没绑定登录态的账号：清空后让用户手动登录
            if (current != null && current != target && current.hasCookie()) snapshot(current);
            prepareForLogin();
            return true;
        }

        // 只有当前账号本身有快照时才回落写，避免把「页面上的别的账号」状态写进去
        if (current != null && current != target && current.hasCookie()) snapshot(current);

        boolean applied = applyCookies(target.cookies, COOKIE_WAIT_MS);
        if (!applied) Util.log("切换警告：Cookie 未能完整写入「" + target.name + "」");

        ApiService.resetProbe();
        long before = WebHost.loadSeq();
        WebHost.loadUrl(URL);
        boolean ok = awaitReady(before, Math.min(timeoutMs, 18000L));

        if (!ok) {
            Util.log("切换后未确认生效，重试一次");
            applyCookies(target.cookies, COOKIE_WAIT_MS);
            ApiService.resetProbe();
            long before2 = WebHost.loadSeq();
            WebHost.loadUrl(URL);
            ok = awaitReady(before2, Math.max(10000L, timeoutMs / 2));
        }

        if (!ok) {
            // 回滚：不让页面停在别的账号、却把 activeId 指到目标账号
            if (current != null && current != target && current.hasCookie()) {
                Util.log("切换失败，回滚到「" + current.name + "」");
                applyCookies(current.cookies, COOKIE_WAIT_MS);
                WebHost.loadUrl(URL);
            }
            target.loggedIn = false;
            return false;
        }

        target.loggedIn = true;
        target.lastLoginAt = System.currentTimeMillis();
        Util.log("已切换到账号「" + target.name + "」");
        return true;
    }

    /** 准备手动登录一个新账号：清空所有登录痕迹并回到登录页。 */
    public static void prepareForLogin() {
        if (!ENABLED) return;
        applyCookies("", COOKIE_WAIT_MS);
        writeStorage("", STORAGE_WAIT_MS);
        ApiService.resetProbe();
        WebHost.loadUrl(URL);
    }

    /** 把当前页面登录态绑定到账号槽，并尽量读一次数美设备号（用于展示/排查）。 */
    public static void bindCurrent(AccountSlot s) {
        if (s == null) return;
        snapshot(s);
        // 保存成功后立刻给当前 Cookie 补写实效期（原地覆盖，不清空）
        if (s.hasCookie()) refreshCookieExpiry(s.cookies);
        final CountDownLatch l = new CountDownLatch(1);
        WebHost.runOnMain(() -> {
            WebView wv = WebHost.get();
            if (wv == null) { l.countDown(); return; }
            try {
                wv.evaluateJavascript(
                        "(function(){try{return (window.SMSdk&&window.SMSdk.getDeviceId)?window.SMSdk.getDeviceId():''}catch(e){return ''}})()",
                        v -> {
                            try {
                                if (v != null && v.length() > 2 && !"null".equals(v)) {
                                    String d = v.replace("\"", "");
                                    if (!d.isEmpty()) s.deviceId = d.length() > 12 ? d.substring(0, 12) : d;
                                }
                            } catch (Throwable ignored) {}
                            l.countDown();
                        });
            } catch (Throwable t) {
                l.countDown();
            }
        });
        try { l.await(1500, TimeUnit.MILLISECONDS); } catch (InterruptedException ignored) {}
    }
}
