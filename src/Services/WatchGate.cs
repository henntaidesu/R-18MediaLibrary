using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using R18MediaLibrary.Core;

namespace R18MediaLibrary.Services;

/// <summary>
/// 作品监控（fanbox 作家 / pixiv 收藏 / DLsite 社团）共用的单实例串行闸：同一时刻只跑一轮检查。
///
/// 以前「正在检查时再触发」一律直接丢掉，于是另一轮检查进行中点的「立即检查」、添加监控后的 Kick
/// 都悄悄没了下文。现在除了后台轮询自己那一轮（下一个整分还会再来，忙时照旧放弃）以外，
/// 其余请求都排进待办队列，等当前这一轮跑完、仍在闸内依次执行；同一个键（同一位作家 / 同一个「全部」）
/// 已在排队时不重复排，直接共用那一次的结果。
/// 返回的 Task 在「这一次请求」执行完时完成，而不是等整条队列跑空。
/// </summary>
internal sealed class WatchGate(string logName)
{
    private sealed record Item(string Key, Func<CancellationToken, Task> Body, CancellationToken Ct,
        TaskCompletionSource Done);

    private readonly object _sync = new();
    private readonly List<Item> _pending = [];
    private bool _busy;
    private string _status = "";

    /// <summary>是否正在检查，以及状态文案（有排队的请求时附带个数）。</summary>
    public (bool Busy, string Status) State()
    {
        lock (_sync)
            return (_busy, _pending.Count > 0 && _status.Length > 0
                ? $"{_status}（另有 {_pending.Count} 项排队）"
                : _status);
    }

    public void SetStatus(string text)
    {
        lock (_sync)
            _status = text;
    }

    /// <summary>
    /// 在闸内执行 body。queue=false（后台轮询的那一轮）时忙就直接放弃；
    /// queue=true（手动检查、Kick）时忙就排队，当前这一轮结束后接着跑。
    /// </summary>
    public Task RunAsync(string key, Func<CancellationToken, Task> body, CancellationToken ct, bool queue = true)
    {
        Item item;
        lock (_sync)
        {
            if (_busy)
            {
                if (!queue)
                    return Task.CompletedTask;
                foreach (var p in _pending)
                    if (p.Key == key)
                        return p.Done.Task;   // 同一个请求已在排队
                var waiting = new Item(key, body, ct, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                _pending.Add(waiting);
                return waiting.Done.Task;
            }
            _busy = true;
            _status = "正在准备…";
            item = new Item(key, body, ct, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        }
        _ = DrainAsync(item);
        return item.Done.Task;
    }

    /// <summary>执行当前请求，再把排队的请求依次执行完才开闸。</summary>
    private async Task DrainAsync(Item item)
    {
        while (true)
        {
            try
            {
                item.Ct.ThrowIfCancellationRequested();
                await item.Body(item.Ct);
            }
            catch (OperationCanceledException)
            {
                // 正常取消（退出程序）
            }
            catch (Exception e)
            {
                Logger.Error(e, logName);
            }
            finally
            {
                item.Done.TrySetResult();
            }
            lock (_sync)
            {
                if (_pending.Count == 0)
                {
                    _busy = false;
                    _status = "";
                    return;
                }
                item = _pending[0];
                _pending.RemoveAt(0);
                _status = "正在准备…";
            }
        }
    }
}
