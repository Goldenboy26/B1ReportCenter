using System;
using System.Threading;
using System.Threading.Tasks;

namespace B1ReportSecurity.Broker
{
    internal sealed class QueueFullException : Exception { public QueueFullException() : base("Execution queue is full.") { } }
    internal sealed class QueueTimeoutException : Exception { public QueueTimeoutException() : base("Timed out waiting for a free report slot.") { } }

    // The embedded Crystal engine is documented as limited to 3 simultaneous user requests: concurrency is clamped to 1..3 and
    // every Crystal call goes through here. The 4th request waits; when too many wait, or one waits too long, it is rejected.
    internal sealed class ExecutionQueue
    {
        private readonly SemaphoreSlim _slots; private readonly int _maxWaiting; private readonly TimeSpan _wait;
        private int _waiting, _running;

        public ExecutionQueue(int concurrent, int maxWaiting, TimeSpan wait)
        {
            if (concurrent < 1) concurrent = 1; if (concurrent > 3) concurrent = 3;
            _slots = new SemaphoreSlim(concurrent, concurrent); _maxWaiting = Math.Max(0, maxWaiting); _wait = wait;
        }

        public int Running { get { return Volatile.Read(ref _running); } }
        public int Waiting { get { return Volatile.Read(ref _waiting); } }

        public async Task<T> RunAsync<T>(Func<T> work)
        {
            if (Interlocked.Increment(ref _waiting) > _maxWaiting) { Interlocked.Decrement(ref _waiting); throw new QueueFullException(); }
            bool got;
            try { got = await _slots.WaitAsync(_wait).ConfigureAwait(false); }
            finally { Interlocked.Decrement(ref _waiting); }
            if (!got) throw new QueueTimeoutException();
            Interlocked.Increment(ref _running);
            try { return await Task.Run(work).ConfigureAwait(false); }
            finally { Interlocked.Decrement(ref _running); _slots.Release(); }
        }
    }
}
