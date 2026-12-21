namespace NexS;

// One ADB frame at a time. Hand off directly to one waiter, without
// spinning, waking every sender or holding the queue lock during USB I/O.
internal sealed class UsbWriteGate
{
    private sealed class Waiter { internal bool Ready; }
    private readonly Queue<Waiter> small = new(), bulk = new();
    private bool busy;
    private int burst;

    internal void Enter(int bytes)
    {
        Waiter waiter;
        lock (small)
        {
            if (!busy) { busy = true; return; }
            waiter = new();
            (bytes <= 2048 ? small : bulk).Enqueue(waiter);
        }
        lock (waiter)
            while (!waiter.Ready) Monitor.Wait(waiter);
    }

    internal void Exit()
    {
        Waiter next;
        lock (small)
        {
            if (small.Count != 0 && (bulk.Count == 0 || burst < 4))
            {
                next = small.Dequeue();
                burst = bulk.Count == 0 ? 0 : burst + 1;
            }
            else
            {
                burst = 0;
                if (bulk.Count == 0) { busy = false; return; }
                next = bulk.Dequeue();
            }
        }
        lock (next)
        {
            next.Ready = true;
            Monitor.Pulse(next);
        }
    }
}
