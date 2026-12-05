using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using R18MediaLibrary.Core;

namespace R18MediaLibrary.Services;

/// <summary>
/// 账号 cookie 自动维护：启动后稍等片刻查一轮，之后每 <see cref="Interval"/> 再查一轮，
/// 对已登录的每个账号（<see cref="SiteAccounts"/>）逐个检测，失效了就自己续上，用户不必回来重新登录。
///
/// 续的来源是该账号登录时所用的浏览器资料（<see cref="LoginBrowser"/>）：后台开一个不显示的浏览器打开站点首页，
/// 浏览器手上的会话还有效就会被站点续期，读出来存回账号（E-Hentai 顺带重新领一次里站的 igneous）。
/// 浏览器那份也失效了（要重新过人机验证）就只能记下「需要重新登录」，程序替不了人；
/// 旧版手填迁来的账号没有浏览器资料，同样只能重新登录。
///
/// 每个账号最近一次维护的结果（<see cref="StatusOf"/>）显示在账号访问页的账号行上。
///
/// 检测是三态的（<see cref="AccountService.CheckStateAsync"/>）：连不上站点（断网、代理抖动）不算失效——
/// 只记「检测失败（网络）」，不碰浏览器资料，约 <see cref="NetworkRetry"/> 后单独重查这个账号；
/// 否则一次断网就会白开一回后台浏览器、再把账号记成「需要重新登录」挂上 6 小时。
/// 人正开着登录窗口时（<see cref="LoginBrowser.IsOpen"/>）这一轮没轮到的账号推迟 <see cref="BusyRetry"/> 再查，而不是整轮作废。
/// </summary>
public static class AccountKeeper
{
    private static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    /// <summary>连不上站点的账号多久后单独重查。</summary>
    private static readonly TimeSpan NetworkRetry = TimeSpan.FromMinutes(20);
    /// <summary>登录窗口开着 / 上一轮还没跑完时，没轮到的账号多久后再查。</summary>
    private static readonly TimeSpan BusyRetry = TimeSpan.FromMinutes(3);

    /// <summary>Retry：这次没得出结论（连不上站点），已安排稍后单独重查。</summary>
    public sealed record KeepStatus(DateTime At, bool Ok, string Message, bool Retry = false);

    private static readonly object Sync = new();
    private static readonly Dictionary<string, KeepStatus> Status = [];
    private static Timer? _timer;
    private static int _running;
    // 补查：等着单独重查的账号（键同 Key）与一次性定时器；到点时只查这些账号
    private static readonly HashSet<string> RetryKeys = [];
    private static Timer? _retryTimer;
    private static DateTime _retryAt = DateTime.MaxValue;

    private static string Key(string site, string userId) => site + ":" + userId;

    public static void Start() =>
        _timer ??= new Timer(_ => _ = RunAsync(), null, FirstDelay, Interval);

    public static void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        lock (Sync)
        {
            _retryTimer?.Dispose();
            _retryTimer = null;
            _retryAt = DateTime.MaxValue;
            RetryKeys.Clear();
        }
    }

    /// <summary>安排若干账号在 after 之后补查一次（与已安排的合并，取更早的时刻）。</summary>
    private static void ScheduleRetry(IEnumerable<string> keys, TimeSpan after)
    {
        lock (Sync)
        {
            if (_timer == null)
                return;   // 已停止（退出程序）
            RetryKeys.UnionWith(keys);
            if (RetryKeys.Count == 0)
                return;
            var at = DateTime.Now + after;
            if (_retryTimer != null && _retryAt <= at)
                return;
            _retryAt = at;
            _retryTimer ??= new Timer(_ => _ = RunRetryAsync(), null, Timeout.Infinite, Timeout.Infinite);
            _retryTimer.Change(after, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>补查到点：把攒下的账号取出来，只查它们。</summary>
    private static Task RunRetryAsync()
    {
        HashSet<string> keys;
        lock (Sync)
        {
            keys = [.. RetryKeys];
            RetryKeys.Clear();
            _retryAt = DateTime.MaxValue;
        }
        return keys.Count == 0 ? Task.CompletedTask : RunAsync(keys);
    }

    /// <summary>某账号最近一次自动维护的结果；还没维护过返回 null。</summary>
    public static KeepStatus? StatusOf(string site, string userId)
    {
        lock (Sync)
            return Status.GetValueOrDefault(Key(site, userId));
    }

    /// <summary>账号退出或重新登录后清掉它的维护记录。</summary>
    public static void Clear(string site, string userId)
    {
        lock (Sync)
            Status.Remove(Key(site, userId));
    }

    /// <summary>
    /// 维护一轮（账号串行）。only 为 null 时查全部账号，否则只查这些（补查）。
    /// 上一轮还没跑完时不丢：要查的账号推迟 <see cref="BusyRetry"/> 再来。
    /// </summary>
    public static Task RunAsync() => RunAsync(null);

    private static async Task RunAsync(HashSet<string>? only)
    {
        var accounts = SiteAccounts.All()
            .Where(a => only == null || only.Contains(Key(a.Site, a.UserId)))
            .ToList();
        if (Interlocked.Exchange(ref _running, 1) == 1)
        {
            ScheduleRetry(accounts.Select(a => Key(a.Site, a.UserId)), BusyRetry);
            return;
        }
        try
        {
            for (var i = 0; i < accounts.Count; i++)
            {
                var account = accounts[i];
                // 人正在登录窗口里登录时不插手：那边随时会写入同一站点的账号。没轮到的稍后再查，不整轮作废
                if (LoginBrowser.IsOpen)
                {
                    ScheduleRetry(accounts.Skip(i).Select(a => Key(a.Site, a.UserId)), BusyRetry);
                    break;
                }
                if (SiteAccounts.Find(account.Site, account.UserId) is not { } current)
                    continue;   // 这期间被退出登录了
                account = current;
                KeepStatus result;
                try
                {
                    result = await MaintainAsync(account);
                }
                catch (Exception e)
                {
                    result = new KeepStatus(DateTime.Now, false, "维护出错：" + e.Message);
                }
                if (result.Retry)
                    ScheduleRetry([Key(account.Site, account.UserId)], NetworkRetry);
                if (SiteAccounts.Find(account.Site, account.UserId) == null)
                    continue;   // 维护期间被退出登录了
                lock (Sync)
                    Status[Key(account.Site, account.UserId)] = result;
                var label = $"账号维护 {AccountService.Title(account.Site)} {account.DisplayName}：{result.Message}";
                if (result.Ok)
                    Logger.Info(label);
                else
                    Logger.Warning(label);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private static async Task<KeepStatus> MaintainAsync(SiteAccount account)
    {
        var (site, uid) = (account.Site, account.UserId);
        var (state, message) = await AccountService.CheckStateAsync(site, uid);
        if (state == LoginCheck.Valid)
            return new KeepStatus(DateTime.Now, true, "登录有效");
        // 连不上站点：判断不了 cookie 是否失效，浏览器资料也不碰（站点都连不上，开浏览器也续不了）
        if (state == LoginCheck.Unreachable)
            return new KeepStatus(DateTime.Now, false,
                $"{message}，{NetworkRetry.TotalMinutes:0} 分钟后重试", Retry: true);
        if (account.Profile.Length == 0 || Application.Current is not { } app)
            return new KeepStatus(DateTime.Now, false, $"登录已失效（{message}），需要重新登录");

        // 存着的那份失效了：去该账号的浏览器资料里取它手上的（打开一次站点首页，站点会顺手续期）
        var harvest = await app.Dispatcher.InvokeAsync(() => LoginBrowser.ReadAsync(site, account.Profile)).Task.Unwrap();
        if (harvest == null || harvest.UserId != uid)
            return new KeepStatus(DateTime.Now, false, $"登录已失效（{message}），浏览器里的登录也已过期，需要重新登录");
        if (harvest.Cookie != account.Cookie)
        {
            // 账号在这期间被退出登录 / 换资料重新登录了：不写回（以前用 upsert，会把退出的账号插回来）
            if (!SiteAccounts.UpdateCookieIfUnchanged(site, uid, account.Profile, harvest.Cookie))
                return new KeepStatus(DateTime.Now, false, "账号在维护期间已变更，本轮跳过");
            AccountService.InvalidateClients(site);
        }
        (state, message) = await AccountService.CheckStateAsync(site, uid);
        return state switch
        {
            LoginCheck.Valid => new KeepStatus(DateTime.Now, true, "已从登录浏览器续上 cookie"),
            LoginCheck.Unreachable => new KeepStatus(DateTime.Now, false,
                $"已从登录浏览器取回 cookie，但{message}，{NetworkRetry.TotalMinutes:0} 分钟后重试", Retry: true),
            _ => new KeepStatus(DateTime.Now, false, $"从登录浏览器取到的 cookie 也无效（{message}），需要重新登录"),
        };
    }
}
