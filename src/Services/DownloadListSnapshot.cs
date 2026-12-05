using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using R18MediaLibrary.Core;

namespace R18MediaLibrary.Services;

/// <summary>
/// 下载列表的共享快照：整张 download_list + 列表内作品的 works 信息，按作品分组、按下载源分区 / 社团汇总好。
/// 两端每秒都要画下载列表（WPF DownloadPage 每秒一轮、Web 每个客户端每秒一次 /api/downloads），
/// 以前各自整表读出再分组计数，多开几个浏览器就是成倍的全表读与重算；现在都取这一份（最长 <see cref="DefaultMaxAgeMs"/> 毫秒），
/// 同一时刻只有一个线程在建（单飞），其余等它建好直接拿。
///
/// 快照里只放「随数据库变」的东西：状态计数、等待中的链接、下载中的 UUID。
/// 随时间变的（实时速度 DownloadProgress、解压进度 UnzipProgress、网盘免费间隔）由调用方每次现取叠加上去，
/// 所以快照旧个几百毫秒不影响进度条的平滑。
///
/// 快照建好后只读：调用方不得改里面的集合（多个线程同时在用）。
/// </summary>
public sealed class DownloadListSnapshot
{
    /// <summary>默认最长复用时间：比两端 1 秒的轮询间隔短，每一轮拿到的都是这一秒内的数据。</summary>
    public const int DefaultMaxAgeMs = 800;

    /// <summary>download_list 的一行（一个分卷 / 文件）。</summary>
    public readonly record struct FileRow(string Uuid, string Url, string Status, string Long, string? Error, string? SubPath);

    /// <summary>按状态计的文件数（分区 / 社团 / 作品标题行的汇总）。失败不含「源站无此文件」这类已终结的跳过项。</summary>
    public readonly record struct Counts(int Downloading, int Waiting, int Failed, int Done, int Files)
    {
        public static Counts operator +(Counts a, Counts b) => new(
            a.Downloading + b.Downloading, a.Waiting + b.Waiting, a.Failed + b.Failed, a.Done + b.Done, a.Files + b.Files);
    }

    /// <summary>一个作品（下载列表的作品卡）。</summary>
    public sealed class Work
    {
        public required string Id { get; init; }
        /// <summary>一级分区（车道键），见 <see cref="DownloadLanes.SectionOfLanes"/>。</summary>
        public required string Section { get; init; }
        /// <summary>社团 / 作者真名（分组键）；works 里没有记录的占位作品为空串 = 未知社团。</summary>
        public required string MakerKey { get; init; }
        /// <summary>works.work_name，可能为空（调用方各自决定退回什么显示）。</summary>
        public required string Name { get; init; }
        /// <summary>works 里有这一行（「跳转作品」只给有记录的）。</summary>
        public required bool HasRecord { get; init; }
        /// <summary>源站页面；空串 = 没有。</summary>
        public required string PageUrl { get; init; }
        public required FileRow[] Files { get; init; }
        public required Counts Counts { get; init; }
        /// <summary>下载中（'3'）的分卷 UUID：实时速度只要查它们。</summary>
        public required string[] ActiveUuids { get; init; }
        /// <summary>等待中（'0'）的分卷链接：判「是否全在等网盘免费间隔」用。</summary>
        public required string[] WaitingUrls { get; init; }
        /// <summary>有解析失败（'2'，含跳过项）→ 可「重新解析 / 重新搜索」。</summary>
        public required bool HasFailed { get; init; }
        /// <summary>有等待 / 下载中的分卷 → 可「停止」。</summary>
        public required bool HasActive { get; init; }
        /// <summary>有已暂停的分卷 → 可「下载」（继续）。</summary>
        public required bool HasPaused { get; init; }
    }

    /// <summary>分区内的一个社团 / 作者（二级折叠）。</summary>
    public sealed class Maker
    {
        public required string Key { get; init; }
        public required List<Work> Works { get; init; }
        public Counts Counts { get; set; }
        public required List<string> ActiveUuids { get; init; }
    }

    /// <summary>一个下载源分区（一级折叠）。</summary>
    public sealed class Section
    {
        public required string Key { get; init; }
        /// <summary>未翻译的显示名（DownloadLanes.All 的 Label）。</summary>
        public required string Label { get; init; }
        public required List<Work> Works { get; init; }
        /// <summary>社团按作品首次出现的顺序。</summary>
        public required List<Maker> Makers { get; init; }
        public Counts Counts { get; set; }
        public required List<string> ActiveUuids { get; init; }
        public required List<string> WaitingUrls { get; init; }
    }

    /// <summary>全部作品，按下载列表里首次出现的顺序（rowid）。</summary>
    public IReadOnlyList<Work> Works { get; private init; } = [];
    /// <summary>非空分区，按 <see cref="DownloadLanes.All"/> 的顺序。</summary>
    public IReadOnlyList<Section> Sections { get; private init; } = [];
    public IReadOnlyDictionary<string, Work> ById { get; private init; } = new Dictionary<string, Work>();
    /// <summary>工具栏按钮可用性（按全部记录算）。</summary>
    public DownloadListActions.Flags Flags { get; private init; }
    /// <summary>有等待 / 下载中的分卷（空闲降频用；解压中的另看 UnzipProgress）。</summary>
    public bool AnyActive { get; private init; }

    private long _gen;
    private long _builtAt;

    /// <summary>空列表（数据库读失败且没有旧快照时给调用方兜底）。</summary>
    public static readonly DownloadListSnapshot Empty = new();

    private static readonly object BuildLock = new();
    private static DownloadListSnapshot? _last;
    private static long _generation;

    /// <summary>
    /// 取快照：上一份建于 <paramref name="maxAgeMs"/> 毫秒内且没被 <see cref="Invalidate"/> 过就直接复用，否则现建。
    /// 读库失败时退回上一份（列表不闪空）；一份都没有时返回 null。
    /// </summary>
    public static DownloadListSnapshot? Get(int maxAgeMs = DefaultMaxAgeMs)
    {
        var snap = Volatile.Read(ref _last);
        if (IsFresh(snap, maxAgeMs))
            return snap;
        lock (BuildLock)
        {
            // 排队等锁的线程拿前一个线程刚建好的那份，不再各建一遍（单飞）
            snap = _last;
            if (IsFresh(snap, maxAgeMs))
                return snap;
            var built = Build(Interlocked.Read(ref _generation));
            if (built == null)
                return snap;
            Volatile.Write(ref _last, built);
            return built;
        }
    }

    /// <summary>作废当前快照：用户刚删 / 清 / 重新解析过，下一次取一定现读库，不等它自然过期。</summary>
    public static void Invalidate() => Interlocked.Increment(ref _generation);

    /// <summary>改下载列表的操作开头 <c>using var _ = DownloadListSnapshot.InvalidateOnExit();</c>：
    /// 操作（含提前 return / 抛异常）结束时作废快照。必须在结束时而不是开头作废——操作途中建的快照代际已过期，自然不会被复用。</summary>
    public static InvalidateScope InvalidateOnExit() => default;

    public readonly struct InvalidateScope : IDisposable
    {
        public void Dispose() => Invalidate();
    }

    private static bool IsFresh(DownloadListSnapshot? snap, int maxAgeMs) =>
        snap != null && snap._gen == Interlocked.Read(ref _generation)
                     && Environment.TickCount64 - snap._builtAt < maxAgeMs;

    private static DownloadListSnapshot? Build(long gen)
    {
        var builtAt = Environment.TickCount64;   // 按开始读库的时刻算年龄
        DownloadListActions.ClearFinished();     // 已入库的作品自动移出下载列表（取代「清除已完成」，内部 3 秒限流）
        var rows = Db.Select(
            "SELECT \"UUID\", \"work_id\", \"url\", \"status\", \"long\", \"error\", \"sub_path\", \"source\", \"lane\" " +
            "FROM \"download_list\" ORDER BY rowid");
        if (rows == null)
            return null;
        // 列表内作品的作品名 / 社团 / 源站页面要的字段；用子查询圈定，不再拼一长串 IN (@w0..@wN) 参数
        var workRows = Db.Select(
            "SELECT \"work_id\", \"work_name\", \"maker_name\", \"maker_id\", \"eh_token\" FROM \"works\" " +
            "WHERE \"work_id\" IN (SELECT DISTINCT \"work_id\" FROM \"download_list\")");
        var info = new Dictionary<string, (string Name, string Maker, string Page)>();
        foreach (var w in workRows ?? [])
        {
            var wid = w[0] as string ?? "";
            info[wid] = (w[1] as string ?? "", w[2] as string ?? "",
                MediaLibraryService.WorkPageUrl(wid, w[3] as string, w[4] as string));
        }

        // 按作品分组（保持首次出现的顺序）
        var order = new List<string>();
        var files = new Dictionary<string, List<FileRow>>();
        var lanes = new Dictionary<string, List<string>>();
        var sourceOf = new Dictionary<string, string?>();   // 同一作品的文件来源一致，取首行
        foreach (var row in rows)
        {
            var workId = row[1] as string ?? "";
            if (!files.TryGetValue(workId, out var list))
            {
                files[workId] = list = [];
                lanes[workId] = [];
                order.Add(workId);
                sourceOf[workId] = row[7] as string;
            }
            var url = row[2] as string ?? "";
            list.Add(new FileRow(row[0] as string ?? "", url, row[3] as string ?? "",
                row[4]?.ToString() ?? "", row[5] as string, row[6] as string));
            // 分区取 download_list.lane（下载引擎 FillLanes 补齐的车道）；刚入队还没补上的行现算
            var lane = row[8] as string;
            lanes[workId].Add(string.IsNullOrEmpty(lane) ? DownloadLanes.LaneOf(row[7] as string, url) : lane);
        }

        var works = new List<Work>(order.Count);
        var byId = new Dictionary<string, Work>(order.Count);
        var anyActive = false;
        foreach (var workId in order)
        {
            var list = files[workId];
            int downloading = 0, waiting = 0, failed = 0, done = 0;
            bool hasFailed = false, hasPaused = false;
            var active = new List<string>();
            var waitingUrls = new List<string>();
            foreach (var f in list)
            {
                switch (f.Status)
                {
                    case "3": downloading++; active.Add(f.Uuid); break;
                    case "0": waiting++; waitingUrls.Add(f.Url); break;
                    case "1": done++; break;
                    case "4": hasPaused = true; break;
                    case "2":
                        hasFailed = true;
                        if (!DownloadEngine.IsSkipped(f.Error)) failed++;
                        break;
                }
            }
            var hasActive = downloading > 0 || waiting > 0;
            anyActive |= hasActive;
            var hasRecord = info.TryGetValue(workId, out var wi);
            var work = new Work
            {
                Id = workId,
                Section = DownloadLanes.SectionOfLanes(sourceOf[workId], lanes[workId]),
                MakerKey = hasRecord ? wi.Maker : "",
                Name = hasRecord ? wi.Name : "",
                HasRecord = hasRecord,
                // works 里还没有行的论坛占位作品按作品号推一个（DLsite）
                PageUrl = workId.Length == 0 ? "" : hasRecord ? wi.Page : MediaLibraryService.WorkPageUrl(workId, null, null),
                Files = list.ToArray(),
                Counts = new Counts(downloading, waiting, failed, done, list.Count),
                ActiveUuids = active.ToArray(),
                WaitingUrls = waitingUrls.ToArray(),
                HasFailed = hasFailed,
                HasActive = hasActive,
                HasPaused = hasPaused,
            };
            works.Add(work);
            byId[workId] = work;
            // 作品名还没有的（多为自动下载刚入队、尚未刮削元数据）后台补齐，下一份快照即有作品名。
            // 每个作品只调一次（不是每个分卷一次）；EnsureWorkMetaAsync 自己按作品号去重
            if (workId.Length > 0 && work.Name.Length == 0)
                _ = WebServer.EnsureWorkMetaAsync(workId);
        }

        // 分区与社团汇总：按作品累加计数，不再逐文件重扫
        var bySection = new Dictionary<string, Section>();
        var makerIndex = new Dictionary<(string, string), Maker>();
        foreach (var w in works)
        {
            if (!bySection.TryGetValue(w.Section, out var sec))
                bySection[w.Section] = sec = new Section
                {
                    Key = w.Section, Label = DownloadLanes.LabelOf(w.Section),
                    Works = [], Makers = [], ActiveUuids = [], WaitingUrls = [],
                };
            sec.Works.Add(w);
            sec.Counts += w.Counts;
            sec.ActiveUuids.AddRange(w.ActiveUuids);
            sec.WaitingUrls.AddRange(w.WaitingUrls);
            if (!makerIndex.TryGetValue((w.Section, w.MakerKey), out var maker))
            {
                makerIndex[(w.Section, w.MakerKey)] = maker = new Maker { Key = w.MakerKey, Works = [], ActiveUuids = [] };
                sec.Makers.Add(maker);
            }
            maker.Works.Add(w);
            maker.Counts += w.Counts;
            maker.ActiveUuids.AddRange(w.ActiveUuids);
        }
        var sections = new List<Section>();
        foreach (var (key, _) in DownloadLanes.All)
            if (bySection.TryGetValue(key, out var sec))
                sections.Add(sec);

        return new DownloadListSnapshot
        {
            _gen = gen,
            _builtAt = builtAt,
            Works = works,
            Sections = sections,
            ById = byId,
            // 规则只在 DownloadListActions.FlagsOf 一处（两端灰显同源），快照里算一次供两端复用
            Flags = DownloadListActions.FlagsOf(rows.Select(r => (r[1] as string ?? "", r[3] as string ?? "", r[5] as string))),
            AnyActive = anyActive,
        };
    }

    // ---------- 实时叠加（每次请求现取，不进快照） ----------

    /// <summary>一组下载中分卷的合计实时速度（B/s）。</summary>
    public static double SpeedOf(IEnumerable<string> activeUuids)
    {
        double sum = 0;
        foreach (var uuid in activeUuids)
            if (DownloadEngine.DownloadProgress.TryGetValue(uuid, out var info) && info.Total > 0)
                sum += info.Speed;
        return sum;
    }

    /// <summary>单个分卷的 (进度百分比, 实时速度 B/s 或 null)；没有实时数据时退回库里记的断点进度。</summary>
    public static (int Pct, double? Speed) FileProgress(in FileRow f)
    {
        if (f.Status == "1")
            return (100, null);
        if (f.Status == "3" && DownloadEngine.DownloadProgress.TryGetValue(f.Uuid, out var info) && info.Total > 0)
            return ((int)(info.Downloaded * 100 / info.Total), info.Speed);
        var pct = int.TryParse(f.Long, out var p) ? p : 0;
        return (Math.Min(pct, 100), null);
    }
}
