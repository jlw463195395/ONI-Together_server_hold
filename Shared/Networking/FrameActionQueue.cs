using System;
using System.Collections.Concurrent;

namespace Shared.Networking
{
    /// <summary>
    /// Thread-safe FIFO for work produced by transport threads and consumed in a
    /// bounded batch by Unity's main thread.
    /// </summary>
    public sealed class FrameActionQueue
    {
        // Qualified on purpose: Assembly-CSharp declares a global `Action` enum that shadows System.Action here.
        private readonly ConcurrentQueue<System.Action> _actions = new ConcurrentQueue<System.Action>();

        public int Count => _actions.Count;

        public void Enqueue(System.Action action)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));

            _actions.Enqueue(action);
        }

        public int Drain(int maxActions, System.Action<Exception>? onError = null)
        {
            if (maxActions <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxActions));

            int processed = 0;
            while (processed < maxActions && _actions.TryDequeue(out var action))
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    try
                    {
                        onError?.Invoke(ex);
                    }
                    catch
                    {
                        // The queue must keep draining even if diagnostics fail.
                    }
                }

                processed++;
            }

            return processed;
        }
    }
}
