using System;
using System.Collections.Generic;
using System.Linq;
using R18MediaLibrary.Core;

namespace R18MediaLibrary.Services;

/// <summary>
/// 下载列表工具栏的批量动作（清除无可用连接 / 清空列表 / 全部重新解析）、已完成作品的自动移出与按钮可用性判定。
/// 桌面端 <see cref="Views.DownloadPage"/> 与 Web 的 /api/clearnolink|clearall|reparseall 共用这一份，
/// 两端按钮按同一规则灰显、点下去做同一件事（UI 以 Web 为基准，见 CLAUDE.md「UI 对齐基准」）。
/// </summary>
public static class DownloadListActions
{
    /// <summary>工具栏按钮的可用性：由整张下载表的 (status, error) 算出。</summary>
    /// <param name="HasRows">列表非空 → 可「清空列表」。</param>
    /// <param name="HasNoLink">有「无可用下载连接」占位 → 可「清除无可用连接」。</param>
    /// <param name="CanReparse">有解析失败或无可用连接的行 → 可「全部重新解析」。</param>
    /// <param name="HasInvalid">有下不完的作品（见 <see cref="IsUndownloadable"/>）→ 可「清除无效链接」。</param>
    public readonly record struct Flags(bool HasRows, bool HasNoLink, bool CanReparse, bool HasInvalid);

    /// <summary>
    /// 作品是否下不完（「清除无效链接」要清的对象）：
    /// 有「无可用下载连接」占位（'6'）；或有任何失败的分卷（'2'，源站无此文件 / 网盘不支持除外）；
    /// 或所有分卷都是「源站无此文件 / 网盘不支持」——一个能下的文件都没有。
    /// 只缺几个文件、其余照常下载/已完成的直链作品（fanbox 某个附件被删）不算，它照样能入库。
    /// </summary>
    internal static bool IsUndownloadable(IEnumerable<(string Status, string? Error)> rows)
    {
        bool any = false, allSkipped = true;
        foreach (var (status, error) in rows)
        {
            any = true;
            if (status == "6")
                return true;
            if (status == "2")
            {
                if (!DownloadEngine.IsSkipped(error))
                    return true;
            }
            else
                allSkipped = false;
        }
        return any && allSkipped;
    }

    /// <summary>按下载表里出现过的 (作品, status, error) 算按钮可用性（调用方已读出整表时直接复用，不再查库）。</summary>
    public static Flags FlagsOf(IEnumerable<(string WorkId, string Status, string? Error)> items)
    {
        bool any = false, noLink = false, failed = false;
        var byWork = new Dictionary<string, List<(string, string?)>>();
        foreach (var (workId, status, error) in items)
        {
            any = true;
            if (status == "6") noLink = true;
            // 「源站无此文件」('2' + skipped) 也算可重新解析，源站日后补档时用户还能手动重试
            else if (status == "2") failed = true;
            if (!byWork.TryGetValue(workId, out var list))
                byWork[workId] = list = [];
            list.Add((status, error));
        }
        var invalid = byWork.Values.Any(IsUndownloadable);
        return new Flags(any, noLink, failed || noLink, invalid);
    }

    private static long _lastSweep;

    /// <summary>
    /// 已完成的作品自动移出下载列表（取代原「清除已完成」按钮）：作品已下载完成，
    /// 且它的每条下载行都已终结（完成 '1'，或源站无此文件被跳过）、也不在解压/入库收尾中，就删掉这些下载行——
    /// 作品记录本身不动，之后在「已下载」里显示。
    /// 「下载完成」的判定：已入媒体库（works.state = 已品悦）；论坛源未开自动解压（下完即终态）；
    /// 或停在「已下载」但本进程里的收尾已经跑完（解压失败 / 移动媒体库失败，见 DownloadEngine.FinalizeSettled）——
    /// 这些也移出列表、在「已下载」里看，下次启动时由 DownloadEngine.Run 按 works 行（作品目录还在下载缓存里）重试收尾。
    /// 两端的下载列表每秒刷新时调用；内部限流 3 秒一次，免得每次轮询都扫表。
    /// </summary>
    public static void ClearFinished()
    {
        var now = Environment.TickCount64;
        if (now - System.Threading.Interlocked.Read(ref _lastSweep) < 3000)
            return;
        System.Threading.Interlocked.Exchange(ref _lastSweep, now);
        var rows = Db.Select(
            "SELECT d.\"work_id\", MAX(w.\"state\"), " +
            "MAX(CASE WHEN @noUnzip = 1 AND IFNULL(w.\"source\", '') IN ('', 'anime-sharing') THEN 1 ELSE 0 END) " +
            "FROM \"download_list\" d JOIN \"works\" w ON w.\"work_id\" = d.\"work_id\" " +
            "WHERE w.\"state\" IN ('已品悦', '已下载') " +
            "GROUP BY d.\"work_id\" " +
            "HAVING SUM(CASE WHEN d.\"status\" = '1' OR (d.\"status\" = '2' AND IFNULL(d.\"error\", '') IN (@sk, @hu)) " +
            "THEN 0 ELSE 1 END) = 0",
            ("@sk", DownloadEngine.SkippedError), ("@hu", DownloadEngine.HostUnsupportedError),
            ("@noUnzip", AppConfig.AutoUnzip ? 0 : 1));
        foreach (var row in rows ?? [])
        {
            var wid = row[0] as string ?? "";
            if (wid.Length == 0 || DownloadEngine.UnzipProgress.ContainsKey(wid))
                continue;   // 收尾线程还在跑（写正文/补元数据/回标），等它结束
            // 停在「已下载」的：论坛源没开自动解压（下完即终态），或本进程里收尾已经跑完——
            // 解压失败 / 移动失败也一样移出列表，到「已下载」里看；重试由下次启动的收尾恢复负责（DownloadEngine.Run）。
            // 收尾还没轮到 / 正在跑的不清：fanbox 收尾要读下载行里的预览图标记
            var state = row[1] as string ?? "";
            if (state == "已下载" && Convert.ToInt64(row[2] ?? 0L) == 0 && !DownloadEngine.FinalizeSettled(wid))
                continue;
            // 只删已终结的行：查询与删除之间若刚好又入队了新文件，新行留着
            Db.Execute(
                "DELETE FROM \"download_list\" WHERE \"work_id\" = @w AND " +
                "(\"status\" = '1' OR (\"status\" = '2' AND IFNULL(\"error\", '') IN (@sk, @hu)))",
                ("@w", wid), ("@sk", DownloadEngine.SkippedError), ("@hu", DownloadEngine.HostUnsupportedError));
        }
    }

    /// <summary>清空列表：连带清掉那些只因排队而建的「下载中」作品记录（已入库的不动）。</summary>
    public static void ClearAll()
    {
        using var _snap = DownloadListSnapshot.InvalidateOnExit();
        var rows = Db.Select("SELECT DISTINCT \"work_id\" FROM \"download_list\" WHERE \"status\" != '1'");
        foreach (var row in rows ?? [])
        {
            var wid = row[0] as string ?? "";
            // 正在下载的线程停手并删掉半截文件，不然它们会把文件写完、在缓存目录里留下没人认领的孤儿
            if (wid.Length > 0)
                DownloadEngine.MarkCancelled(wid);
            ClearPlaceholderWork(wid);
        }
        Db.Execute("DELETE FROM \"download_list\"");
    }

    /// <summary>清除「无可用下载连接」（占位状态 '6'）的作品：删占位行，并清掉因此残留的「下载中」作品记录。</summary>
    public static void ClearNoLink()
    {
        using var _snap = DownloadListSnapshot.InvalidateOnExit();
        var rows = Db.Select("SELECT DISTINCT \"work_id\" FROM \"download_list\" WHERE \"status\" = '6'");
        Db.Execute("DELETE FROM \"download_list\" WHERE \"status\" = '6'");
        foreach (var row in rows ?? [])
        {
            var wid = row[0] as string ?? "";
            if (wid.Length == 0)
                continue;
            // 该作品已无任何下载行时，清除仅为占位而建的「下载中」作品记录（有真实下载/已入库的则保留）
            var remain = Db.Select("SELECT 1 FROM \"download_list\" WHERE \"work_id\" = @w", ("@w", wid));
            if (remain is not { Count: > 0 })
                ClearPlaceholderWork(wid);
        }
    }

    /// <summary>
    /// 清除无效链接：一切下不完的作品（<see cref="IsUndownloadable"/>：无可用下载连接、任何失败的分卷、
    /// 全部文件源站已无）整个从下载列表移除，返回移除的作品数。按作品而不是按分卷删：论坛作品缺一卷就解不开，
    /// 只删坏的那卷、留下其余分卷，作品既下不完也入不了库，只会一直挂在列表里。走 <see cref="DownloadEngine.DeleteWork"/>：
    /// 正在下的分卷停手、缓存目录里的半成品删掉、仅为排队而建的作品记录清掉；已入库的作品只移出列表、本身不动。
    /// 想先救一救暂时性失败（限流、配额、登录）的，先点「全部重新解析」。
    /// </summary>
    public static int ClearInvalid()
    {
        using var _snap = DownloadListSnapshot.InvalidateOnExit();
        var rows = Db.Select("SELECT \"work_id\", \"status\", \"error\" FROM \"download_list\"");
        var byWork = new Dictionary<string, List<(string, string?)>>();
        foreach (var row in rows ?? [])
        {
            var wid = row[0] as string ?? "";
            if (wid.Length == 0)
                continue;
            if (!byWork.TryGetValue(wid, out var list))
                byWork[wid] = list = [];
            list.Add((row[1] as string ?? "", row[2] as string));
        }
        var count = 0;
        foreach (var (wid, list) in byWork)
        {
            if (!IsUndownloadable(list))
                continue;
            DownloadEngine.DeleteWork(wid);
            count++;
        }
        if (count > 0)
            Logger.Info($"清除无效链接：移除 {count} 个作品");
        return count;
    }

    /// <summary>
    /// 全部重新解析：解析失败的分卷重新排队（经 debrid-link 再解析），
    /// 「无可用下载连接」占位行清掉 7 天空结果缓存后重新交给 AS 自动解析，最后启动下载。
    /// </summary>
    public static void ReparseAll()
    {
        using var _snap = DownloadListSnapshot.InvalidateOnExit();
        Db.Execute("UPDATE \"download_list\" SET \"status\" = '0', \"error\" = NULL WHERE \"status\" = '2'");
        var rows = Db.Select("SELECT \"UUID\", \"work_id\" FROM \"download_list\" WHERE \"status\" = '6'");
        foreach (var r in rows ?? [])
        {
            var uuid = r[0] as string ?? "";
            var work = r[1] as string ?? "";
            if (uuid.Length == 0 || work.Length == 0)
                continue;
            AsScanCache.Clear(work);
            Db.Execute("UPDATE \"download_list\" SET \"status\" = '5' WHERE \"UUID\" = @u", ("@u", uuid));
            // 自动解析流水线（AS 搜索 + 组合下载 + 占位行存活判定）在 WebServer 里，两端共用同一入口
            WebServer.KickAutoResolve(work, uuid);
        }
        // 上次退出时还没轮到解析的占位行（'5'）也一并重新排队（已在排队的不会重复）
        WebServer.ResumePendingAutoResolve();
        DownloadEngine.Start();
    }

    /// <summary>删除尚未下载完成时留下的占位作品行（已入库的不动，避免清下载列表把媒体库作品删没）。</summary>
    private static void ClearPlaceholderWork(string workId)
    {
        if (workId.Length == 0)
            return;
        Db.Execute("DELETE FROM \"works\" WHERE \"work_id\" = @w AND \"state\" = '下载中'", ("@w", workId));
    }
}
