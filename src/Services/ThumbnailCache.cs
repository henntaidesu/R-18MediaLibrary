using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using R18MediaLibrary.Core;

namespace R18MediaLibrary.Services;

/// <summary>
/// 进程级封面/缩略图缓存：后台线程解码 BitmapImage 并 Freeze，按 path|size|mtime|解码宽 缓存，
/// 详情↔返回、滚动来回不再重复读盘解码。键式思路同 AudioPlayerBar 的增益缓存。
///
/// 上限按<b>解码后的字节数</b>算而不是张数：按张数限 400 时，混进几张原尺寸大图（正文图、看图预览）
/// 就能把内存撑到几个 GB。原尺寸（解码宽 0）与宽于 <see cref="MaxCacheableWidth"/> 的解码一律不进缓存——
/// 它们是一次性看的大图，留着只会把成百张卡片缩略图挤出去。
/// </summary>
public static class ThumbnailCache
{
    /// <summary>缓存总预算（按 宽×高×4 估算的解码字节）。400px 卡片封面约 0.5MB 一张，够装几百张。</summary>
    private const long MaxBytes = 300L * 1024 * 1024;

    /// <summary>解码宽超过这个值（或为 0 = 原尺寸）不进缓存。与图床最大缩略档位 1200 一致。</summary>
    private const int MaxCacheableWidth = 1200;

    /// <summary>同一张图「已确认的指纹」多久内不再 stat：命中缓存时同步返回，过期才后台复核一次。</summary>
    private static readonly TimeSpan RevalidateAfter = TimeSpan.FromSeconds(30);

    private sealed class Entry
    {
        public required BitmapSource Bmp;
        public required long Bytes;
        public required LinkedListNode<string> Node;
        public string? MemoKey;   // path|解码宽，淘汰时顺带清掉 PathKeys 里指向自己的那条
    }

    private static readonly object Lock = new();
    private static readonly Dictionary<string, Entry> Cache = new();
    private static readonly LinkedList<string> Lru = new();   // 头=最近使用，尾=最久未用
    private static long _bytes;

    /// <summary>
    /// path|解码宽 → (上次确认的完整键, 确认时刻)。让本地图的缓存命中不必先在调用方（UI）线程上 stat 文件：
    /// 媒体库在 HDD / 网络盘上，一屏几十张卡片逐张 stat 会把界面卡住。
    /// </summary>
    private static readonly Dictionary<string, (string Key, long CheckedAt)> PathKeys = new();

    /// <summary>正在解码/下载的键：同一张图被几处同时要（卡片 + 详情封面、滚动来回）时只解一次。</summary>
    private static readonly Dictionary<string, Task<BitmapSource?>> Inflight = new();

    private static readonly SemaphoreSlim Net = new(6);       // 图床取图并发上限

    // ---------- 图床熔断 ----------

    /// <summary>取图床单张图的超时：图床在局域网上，正常几十毫秒；超过这个数多半是机器没开。</summary>
    private static readonly TimeSpan HostFetchTimeout = TimeSpan.FromSeconds(4);

    /// <summary>非图床地址（ci-en 等公开 CDN 走同一个无代理客户端）的单张超时。</summary>
    private static readonly TimeSpan OtherFetchTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// 连续这么多次「连不上」（不是 404 这类有响应的失败）就熔断：
    /// 图床宕机时若每张卡都先等满超时再回退本地，翻一页要等几十秒。
    /// </summary>
    private const int BreakerThreshold = 5;

    private static readonly TimeSpan BreakerOpenFor = TimeSpan.FromSeconds(60);
    private static int _hostFailures;
    private static long _hostSkipUntil;   // Environment.TickCount64；此前一律跳过图床

    /// <summary>图床当前是否处于熔断（跳过图床、直接回退本地）。</summary>
    private static bool HostTripped => Environment.TickCount64 < Interlocked.Read(ref _hostSkipUntil);

    private static void HostSucceeded() => Interlocked.Exchange(ref _hostFailures, 0);

    private static void HostConnectFailed()
    {
        if (Interlocked.Increment(ref _hostFailures) < BreakerThreshold)
            return;
        Interlocked.Exchange(ref _hostFailures, 0);
        Interlocked.Exchange(ref _hostSkipUntil, Environment.TickCount64 + (long)BreakerOpenFor.TotalMilliseconds);
        Logger.Info($"图床连续 {BreakerThreshold} 次连不上，{BreakerOpenFor.TotalSeconds:0} 秒内改读本地封面");
    }

    private static bool IsImageHostUrl(string url)
    {
        var root = ImageHostClient.NormalizeBase(AppConfig.ImageHostBaseUrl);
        return root.Length > 0 && url.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
    }

    // ---------- 缓存本体 ----------

    private static bool Cacheable(int decodePixelWidth) =>
        decodePixelWidth > 0 && decodePixelWidth <= MaxCacheableWidth;

    private static string? KeyFor(string path, int decodePixelWidth)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists)
                return null;
            return $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{decodePixelWidth}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static BitmapSource? Get(string key)
    {
        lock (Lock)
        {
            if (!Cache.TryGetValue(key, out var entry))
                return null;
            Lru.Remove(entry.Node);
            Lru.AddFirst(entry.Node);
            return entry.Bmp;
        }
    }

    private static void Store(string key, BitmapSource bmp, string? memoKey)
    {
        // 估算解码后的占用；BitmapImage 实际格式有 24/32 位之分，按 4 字节/像素宁大勿小
        var bytes = Math.Max(1L, (long)bmp.PixelWidth * bmp.PixelHeight * 4);
        if (bytes > MaxBytes / 4)
            return;   // 单张就吃掉四分之一预算的不值得留
        lock (Lock)
        {
            if (Cache.TryGetValue(key, out var old))
            {
                _bytes -= old.Bytes;
                Lru.Remove(old.Node);
                Cache.Remove(key);
            }
            var node = Lru.AddFirst(key);
            Cache[key] = new Entry { Bmp = bmp, Bytes = bytes, Node = node, MemoKey = memoKey };
            _bytes += bytes;
            if (memoKey != null)
                PathKeys[memoKey] = (key, Environment.TickCount64);
            while (_bytes > MaxBytes && Lru.Last is { } last && last != node)
                Evict(last.Value);
        }
    }

    // 调用方持有 Lock
    private static void Evict(string key)
    {
        if (!Cache.Remove(key, out var entry))
            return;
        Lru.Remove(entry.Node);
        _bytes -= entry.Bytes;
        if (entry.MemoKey != null && PathKeys.TryGetValue(entry.MemoKey, out var m) && m.Key == key)
            PathKeys.Remove(entry.MemoKey);
    }

    /// <summary>
    /// 同键合并：已有人在解/在取这张图就等它的结果，否则自己做并登记。
    /// 完成后先撤登记再交结果——此时缓存里已经有了，后来者走缓存。
    /// </summary>
    private static async Task<BitmapSource?> Coalesce(string key, Func<Task<BitmapSource?>> work)
    {
        TaskCompletionSource<BitmapSource?>? tcs = null;
        Task<BitmapSource?>? running;
        lock (Lock)
        {
            if (!Inflight.TryGetValue(key, out running))
            {
                tcs = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
                Inflight[key] = tcs.Task;
            }
        }
        if (tcs == null)
            return await running!.ConfigureAwait(false);
        BitmapSource? bmp = null;
        try
        {
            bmp = await work().ConfigureAwait(false);
        }
        finally
        {
            lock (Lock)
                Inflight.Remove(key);
            tcs.SetResult(bmp);
        }
        return bmp;
    }

    /// <summary>
    /// 取得（或后台解码）指定图片的冻结位图。decodePixelWidth&gt;0 时限制解码尺寸防内存膨胀（传 0 = 原尺寸，不进缓存）。
    /// 最近确认过的缓存命中同步返回（不阻塞、不 stat）；否则 stat、解码都在线程池里做，完成后回到调用方上下文。
    /// </summary>
    public static async Task<BitmapSource?> LoadAsync(string path, int decodePixelWidth)
    {
        if (string.IsNullOrEmpty(path))
            return null;
        var memoKey = $"{path}|{decodePixelWidth}";
        string? knownKey = null;
        var stale = false;
        lock (Lock)
        {
            if (PathKeys.TryGetValue(memoKey, out var m))
            {
                knownKey = m.Key;
                stale = Environment.TickCount64 - m.CheckedAt > (long)RevalidateAfter.TotalMilliseconds;
            }
        }
        if (knownKey != null && Get(knownKey) is { } hit)
        {
            // 先给出缓存里的图，再在后台复核指纹：文件换过就丢掉旧条目，下次取时重解
            if (stale)
                _ = Task.Run(() => Revalidate(path, decodePixelWidth, memoKey, knownKey));
            return hit;
        }
        // 没命中：stat（HDD / 网络盘上可能要几十毫秒）与解码一律放到后台
        return await Task.Run(() => LoadLocalAsync(path, decodePixelWidth, memoKey)).ConfigureAwait(true);
    }

    private static void Revalidate(string path, int decodePixelWidth, string memoKey, string knownKey)
    {
        var key = KeyFor(path, decodePixelWidth);
        lock (Lock)
        {
            if (key == knownKey)
            {
                PathKeys[memoKey] = (key, Environment.TickCount64);
                return;
            }
            Evict(knownKey);
            PathKeys.Remove(memoKey);
        }
    }

    private static async Task<BitmapSource?> LoadLocalAsync(string path, int decodePixelWidth, string memoKey)
    {
        var key = KeyFor(path, decodePixelWidth);
        if (key == null)
            return null;
        if (Get(key) is { } cached)
        {
            lock (Lock)
                PathKeys[memoKey] = (key, Environment.TickCount64);
            return cached;
        }
        return await Coalesce(key, () =>
        {
            var bmp = Decode(path, decodePixelWidth);
            if (bmp != null && Cacheable(decodePixelWidth))
                Store(key, bmp, memoKey);
            return Task.FromResult(bmp);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// 取得（或下载解码）图床上的封面。图床侧已按 <c>?w=</c> 出好缩略图，这里只按 URL 缓存，
    /// 不用文件指纹做键——换过封面时 URL 会随图床存储名一起变。
    /// 失败返回 null，由调用方回退本地原图（图床宕机时媒体库仍能看图）。
    /// 图床连续连不上时熔断一分钟，期间直接返回 null，不再逐张等超时。
    /// </summary>
    /// <param name="userAgent">
    /// 非空则改用带该 UA 的代理感知客户端取图，而不是图床专用客户端。
    /// pawchive 的防护网关会拦浏览器 UA（见 <see cref="PawchiveApi.UserAgent"/>），
    /// 且图床客户端刻意关了代理——取站上图片两条都不合适。
    /// </param>
    public static async Task<BitmapSource?> LoadUrlAsync(string url, int decodePixelWidth,
        string? userAgent = null)
    {
        if (string.IsNullOrEmpty(url))
            return null;
        var key = $"{url}|{decodePixelWidth}";
        if (Get(key) is { } cached)
            return cached;
        var isHost = string.IsNullOrEmpty(userAgent) && IsImageHostUrl(url);
        if (isHost && HostTripped)
            return null;
        return await Coalesce(key, async () =>
        {
            var bmp = await FetchAndDecodeAsync(url, decodePixelWidth, userAgent, isHost).ConfigureAwait(false);
            if (bmp != null && Cacheable(decodePixelWidth))
                Store(key, bmp, null);
            return bmp;
        }).ConfigureAwait(false);
    }

    private static async Task<BitmapSource?> FetchAndDecodeAsync(
        string url, int decodePixelWidth, string? userAgent, bool isHost)
    {
        byte[] bytes;
        try
        {
            // 限流：一屏卡片会同时要几十张图，放任并发既拖慢首屏也压垮图床
            await Net.WaitAsync().ConfigureAwait(false);
            try
            {
                // 排队期间可能已经熔断：排在后面的几十张不必再一张张等超时
                if (isHost && HostTripped)
                    return null;
                using var cts = new CancellationTokenSource(isHost ? HostFetchTimeout : OtherFetchTimeout);
                bytes = string.IsNullOrEmpty(userAgent)
                    ? await ImageHostClient.Shared.GetByteArrayAsync(url, cts.Token).ConfigureAwait(false)
                    : await UaClient(userAgent).GetByteArrayAsync(url, cts.Token).ConfigureAwait(false);
            }
            finally
            {
                Net.Release();
            }
            if (isHost)
                HostSucceeded();
        }
        catch (HttpRequestException e) when (e.StatusCode != null)
        {
            if (isHost)
                HostSucceeded();   // 有响应（404 之类）说明图床在线，只是这张没有
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            if (isHost && e is not UriFormatException)
                HostConnectFailed();
            return null;
        }
        return await Task.Run(() => DecodeBytes(bytes, decodePixelWidth)).ConfigureAwait(false);
    }

    // 按 UA 复用 HttpClient：逐张图新建会耗尽本地端口（经典的 HttpClient 误用）
    private static readonly Dictionary<string, HttpClient> UaClients = new();

    private static HttpClient UaClient(string userAgent)
    {
        lock (UaClients)
        {
            if (UaClients.TryGetValue(userAgent, out var existing))
                return existing;
            var client = Http.CreateClient(TimeSpan.FromSeconds(20), userAgent);
            UaClients[userAgent] = client;
            return client;
        }
    }

    private static BitmapSource? DecodeBytes(byte[] bytes, int decodePixelWidth)
    {
        try
        {
            var bmp = new BitmapImage();
            using var ms = new MemoryStream(bytes);
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            if (decodePixelWidth > 0)
                bmp.DecodePixelWidth = decodePixelWidth;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception)
        {
            return null;   // 单张损坏不影响整页
        }
    }

    private static BitmapSource? Decode(string path, int decodePixelWidth)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path);
            if (decodePixelWidth > 0)
                bmp.DecodePixelWidth = decodePixelWidth;
            bmp.EndInit();
            bmp.Freeze();   // 跨线程可用
            return bmp;
        }
        catch (Exception)
        {
            return null;   // 单张损坏/占用不影响整页
        }
    }
}
