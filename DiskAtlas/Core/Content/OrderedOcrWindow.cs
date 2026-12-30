namespace DiskAtlas.Core.Content;

internal static class OrderedOcrWindow
{
    // Recognition can overlap. Only the caller commits, in the original queue order.
    internal static bool Drain<T, R>(IReadOnlyList<T> items, Func<int> lanes, Func<T, T, bool> canPair,
        Func<bool> admitted, Func<T, CancellationToken, R> extract, Action<T, R> commit, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = new Queue<(T Item, Task<R> Work)>(4);
        int next = 0;
        void PrefetchForWrite(T current)
        {
            if (pending.Count != 0 || next == items.Count || lanes() != 1 || !canPair(current, items[next])) return;
            T item = items[next++];
            pending.Enqueue((item, Task.Run(() => extract(item, stop.Token), stop.Token)));
        }
        try
        {
            while (next < items.Count || pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                if (!admitted()) return false;
                int width = Math.Clamp(lanes(), 1, 4);
                if (pending.Count == 0 && (width == 1 || next + 1 == items.Count ||
                    !canPair(items[next], items[next + 1])))
                {
                    var item = items[next++];
                    R result = extract(item, stop.Token);
                    token.ThrowIfCancellationRequested();
                    if (!admitted()) return false;
                    PrefetchForWrite(item);
                    commit(item, result);
                    continue;
                }

                while (next < items.Count && pending.Count < width &&
                    (pending.Count == 0 || pending.All(entry=>canPair(entry.Item, items[next]))))
                {
                    T item = items[next++];
                    pending.Enqueue((item, Task.Run(() => extract(item, stop.Token), stop.Token)));
                }
                // Refill freed slots while a long PDF is at the front. Completed jobs count
                // against the reorder buffer but not the worker limit. A fault stops speculation.
                while (width>1 && next<items.Count && !pending.Peek().Work.IsCompleted)
                {
                    token.ThrowIfCancellationRequested();
                    width=Math.Clamp(lanes(),1,4);
                    if(width<2 || pending.Count>=Math.Min(20,width*5) || !admitted())break;
                    var active=pending.Where(x=>!x.Work.IsCompletedSuccessfully).ToArray();
                    if(active.Any(x=>x.Work.IsFaulted||x.Work.IsCanceled))break;
                    if(active.Length>=width)
                    {
                        Task.WaitAny(active.Select(x=>x.Work).ToArray(),100,token);
                        continue;
                    }
                    if(!active.All(x=>canPair(x.Item,items[next])))break;
                    T item=items[next++];
                    pending.Enqueue((item,Task.Run(()=>extract(item,stop.Token),stop.Token)));
                }
                var first = pending.Dequeue();
                R value = first.Work.GetAwaiter().GetResult();
                token.ThrowIfCancellationRequested();
                if (!admitted()) return false;
                PrefetchForWrite(first.Item);
                commit(first.Item, value);
            }
            return true;
        }
        finally
        {
            stop.Cancel();
            foreach (var rest in pending)
                try { rest.Work.GetAwaiter().GetResult(); } catch { } // Observe abandoned lookahead; its row stays queued.
        }
    }
}
