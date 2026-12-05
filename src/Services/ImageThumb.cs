using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows.Media.Imaging;
using R18MediaLibrary.Core;

namespace R18MediaLibrary.Services;

/// <summary>
/// 把库内图片压成小 JPEG 缩略图供网页的封面卡 / 缩略图网格加载（/api/cover、/api/asset、/api/file 的 thumb=1），避免直接传原图。
///
/// 做法（2026-12 重写，原先是 GDI+ 整张原尺寸解码 + 720px + 最多 30 次重编码）：
/// - 用 WIC 解码并在解码时就缩到目标宽（BitmapImage.DecodePixelWidth；JPEG 走 DCT 缩放解码，不必先解出整张原图），
///   只缩不放；目标宽按用途给（封面卡 400 = 图床卡片档位，文件网格 320）；
/// - 单次编码（质量 75），只有结果大得离谱时才降一档重编一次；
/// - 结果进按字节封顶的 LRU 内存缓存（键 = 路径|修改时间|大小|宽），同一张图的并发请求合并成一次解码；
/// - 同时解码的张数有上限：媒体库在 HDD 上，并发读只会多添寻道。
/// WIC 解不了的格式（没装 WebP 扩展时的 WebP 等）返回 null，由调用方回退原图——与以前一致。
/// 解码 / 编码都在调用线程（Web 请求线程）上完成，位图全程不挂 UI 线程，解出即 Freeze。
/// </summary>
public static class ImageThumb
{
    /// <summary>封面卡用的宽（与图床卡片档位 ImageHostClient.CardWidth 一致，两种来源的图观感相同）。</summary>
    public const int CoverWidth = 400;

    /// <summary>作品文件缩略图网格用的宽（Web .fgrid 列宽下限 150，按 2 倍屏取整）。</summary>
    public const int GridWidth = 320;

    private const int Quality = 75;
    private const int FallbackQuality = 50;
    /// <summary>单张缩略图超过这么大才降质重编一次（正常 320/400 宽的 JPEG 只有几十 KB）。</summary>
    private const int AbsurdBytes = 400 * 1024;
    /// <summary>超长图（条漫等）的高度上限 = 宽 × 这个倍数，免得 320 宽缩出一张几千像素高的图。</summary>
    private const int MaxAspect = 4;

    /// <summary>同时解码的上限。</summary>
    private static readonly SemaphoreSlim DecodeGate = new(3);

    /// <summary>同一个键正在算的那一份：后到的请求等它，不重复解码。</summary>
    private static readonly ConcurrentDictionary<string, Lazy<byte[]?>> InFlight = new();

    /// <summary>
    /// 把图片压成 JPEG 缩略图（宽不超过 <paramref name="maxWidth"/>，只缩不放）；
    /// 无法处理时返回 null（调用方回退原图）。
    /// </summary>
    public static byte[]? Compress(string path, int maxWidth = GridWidth)
    {
        string key;
        try
        {
            var fi = new FileInfo(path);
            key = $"{path}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}|{maxWidth}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        if (Lru.TryGet(key, out var hit))
            return hit;

        var lazy = InFlight.GetOrAdd(key, k => new Lazy<byte[]?>(() => Build(path, maxWidth, k),
            LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            return lazy.Value;
        }
        finally
        {
            InFlight.TryRemove(new KeyValuePair<string, Lazy<byte[]?>>(key, lazy));
        }
    }

    private static byte[]? Build(string path, int maxWidth, string key)
    {
        DecodeGate.Wait();
        try
        {
            var bmp = Decode(File.ReadAllBytes(path), maxWidth, maxWidth * MaxAspect);
            if (bmp == null)
                return null;
            var jpg = Encode(bmp, Quality);
            if (jpg.Length > AbsurdBytes)
                jpg = Encode(bmp, FallbackQuality);
            Lru.Add(key, jpg);
            return jpg;
        }
        catch (Exception e)
        {
            // WIC 不认的格式（未装扩展的 WebP 等）或文件损坏：回退原图
            Logger.Warning($"缩略图压缩失败 {path}: {e.Message}");
            return null;
        }
        finally
        {
            DecodeGate.Release();
        }
    }

    /// <summary>
    /// 把图片文件解成冻结位图：宽不超过 <paramref name="maxWidth"/>、高不超过 <paramref name="maxHeight"/>（0 = 不限），
    /// 只缩不放。任意线程可调（桌面端整页预览也用它）；读不了 / 解不了返回 null，不抛异常。
    /// </summary>
    public static BitmapSource? DecodeFile(string path, int maxWidth, int maxHeight = 0)
    {
        try
        {
            return Decode(File.ReadAllBytes(path), maxWidth, maxHeight);
        }
        catch (Exception e)
        {
            Logger.Warning($"图片解码失败 {path}: {e.Message}");
            return null;
        }
    }

    /// <summary>
    /// 从内存里的整份文件解码（整个文件一次顺序读进内存再解：HDD 上比解码器边解边小块随机读快，也不长时间占着文件句柄）。
    /// 解码时就缩到目标尺寸（只设一边，另一边按比例）。
    /// </summary>
    private static BitmapSource? Decode(byte[] data, int maxWidth, int maxHeight)
    {
        var (w, h) = ReadSize(data);
        if (w <= 0 || h <= 0)
            return null;
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bmp.StreamSource = new MemoryStream(data, writable: false);
        var scale = Math.Min(1.0, (double)maxWidth / w);
        if (maxHeight > 0 && h * scale > maxHeight)
            bmp.DecodePixelHeight = maxHeight;   // 超长图按高度封顶
        else if (scale < 1.0)
            bmp.DecodePixelWidth = Math.Max(1, maxWidth);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    /// <summary>只读文件头取尺寸（DelayCreation 不解像素）。</summary>
    private static (int W, int H) ReadSize(byte[] data)
    {
        using var ms = new MemoryStream(data, writable: false);
        var decoder = BitmapDecoder.Create(ms,
            BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
        if (decoder.Frames.Count == 0)
            return (0, 0);
        var frame = decoder.Frames[0];
        return (frame.PixelWidth, frame.PixelHeight);
    }

    private static byte[] Encode(BitmapSource bmp, int quality)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    /// <summary>按字节封顶的 LRU：满了从最久没用的开始淘汰（原先是满 512 条整表清空）。</summary>
    private static class Lru
    {
        private const long Budget = 64L * 1024 * 1024;   // 64MB，约两三千张缩略图
        private static readonly object Sync = new();
        private static readonly Dictionary<string, LinkedListNode<(string Key, byte[] Data)>> Map = new();
        private static readonly LinkedList<(string Key, byte[] Data)> Order = new();
        private static long _bytes;

        public static bool TryGet(string key, out byte[] data)
        {
            lock (Sync)
            {
                if (Map.TryGetValue(key, out var node))
                {
                    Order.Remove(node);
                    Order.AddFirst(node);
                    data = node.Value.Data;
                    return true;
                }
            }
            data = [];
            return false;
        }

        public static void Add(string key, byte[] data)
        {
            if (data.Length > Budget / 8)
                return;   // 单张太大不进缓存
            lock (Sync)
            {
                if (Map.TryGetValue(key, out var old))
                {
                    Order.Remove(old);
                    _bytes -= old.Value.Data.Length;
                }
                var node = Order.AddFirst((key, data));
                Map[key] = node;
                _bytes += data.Length;
                while (_bytes > Budget && Order.Last is { } last)
                {
                    Order.RemoveLast();
                    Map.Remove(last.Value.Key);
                    _bytes -= last.Value.Data.Length;
                }
            }
        }
    }
}
