using System;
using System.IO;

namespace R18MediaLibrary.Core;

/// <summary>
/// 目录级文件操作的共用实现（下载收尾移入媒体库、详情页「移动媒体库」共用）。
/// </summary>
public static class FileOps
{
    /// <summary>
    /// 跨盘安全的目录移动：同盘直接 Move，跨盘（Directory.Move 抛 IOException）复制后删除源。
    /// <paramref name="onCopied"/> 在跨盘复制时按块回报已复制的字节数，供进度显示；同盘移动不回报。
    /// 复制成功后删源失败不抛出（只记日志），理由见方法内注释。
    /// </summary>
    public static void MoveDirectory(string source, string dest, Action<long>? onCopied = null)
    {
        try
        {
            Directory.Move(source, dest);
        }
        catch (IOException) when (!SameVolume(source, dest))
        {
            // 只有跨盘才退回复制：同盘的 IOException 多是文件被占用 / 网络盘暂断，
            // 这时复制 + 删源会留下删了一半的源目录，应原样抛给调用方重试
            CopyDirectory(source, dest, onCopied, new byte[1 << 20]);
            // 复制已完整成功，移动就算成了。删源失败（杀毒 / 缩略图 / 播放器占着某个文件）不能往外抛：
            // 外层会当成移动失败去重试，而重试第一步就是删掉已存在的 dest——把刚复制好的完整副本删了，
            // 再从被删掉一半的源复制一份残缺的过去。残留的源目录只记日志，留给用户手动清理。
            try
            {
                Directory.Delete(source, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Logger.Warning($"已复制到目标位置，但源目录未能删除干净（{e.Message.Trim()}），请稍后手动清理: {source}");
            }
        }
    }

    private static bool SameVolume(string a, string b) =>
        string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)),
            StringComparison.OrdinalIgnoreCase);

    private static void CopyDirectory(string source, string dest, Action<long>? onCopied, byte[] buffer)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source))
            CopyFile(file, Path.Combine(dest, Path.GetFileName(file)), onCopied, buffer);
        foreach (var dir in Directory.GetDirectories(source))
            CopyDirectory(dir, Path.Combine(dest, Path.GetFileName(dir)), onCopied, buffer);
    }

    /// <summary>逐块复制并回报字节数；复制完把修改时间设回源文件的（与 File.Copy 一致，媒体库扫描 / 图床指纹都看 mtime）。</summary>
    private static void CopyFile(string source, string dest, Action<long>? onCopied, byte[] buffer)
    {
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
        using (var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1))
        {
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, n);
                onCopied?.Invoke(n);
            }
        }
        File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(source));
    }
}
