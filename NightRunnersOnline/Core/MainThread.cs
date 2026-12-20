using System;
using System.Collections.Concurrent;

namespace NightRunnersOnline.Core
{
    /// <summary>Runs callbacks captured on worker threads on the Unity main thread.</summary>
    public static class MainThread
    {
        private static readonly ConcurrentQueue<Action> Queue = new();

        public static void Enqueue(Action action)
        {
            if (action != null) Queue.Enqueue(action);
        }

        public static void Pump()
        {
            while (Queue.TryDequeue(out var action))
            {
                try { action(); }
                catch (Exception e) { Session.Log?.LogError(e); }
            }
        }
    }
}
