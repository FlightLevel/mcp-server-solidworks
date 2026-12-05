using System;
using System.Collections.Concurrent;
using SolidworksExecution.Models;

namespace SolidworksExecution.Infrastructure
{
    /// <summary>
    /// Remembers what each operation is doing, so a caller whose HTTP request timed out can still collect the
    /// result instead of retrying work SolidWorks is in the middle of.
    /// </summary>
    public sealed class OperationTracker
    {
        public static readonly OperationTracker Instance = new OperationTracker();
        private const int Keep = 200;

        public sealed class Entry
        {
            public string OperationId;
            public string Tool;
            public DateTime? StartedUtc;
            public volatile bool Done;
            public ExecutionResponse Response;
            public string Error;
            public double RunningSeconds => StartedUtc == null ? 0 : (DateTime.UtcNow - StartedUtc.Value).TotalSeconds;
        }

        private readonly ConcurrentDictionary<string, Entry> _entries = new ConcurrentDictionary<string, Entry>();
        private readonly ConcurrentQueue<string> _order = new ConcurrentQueue<string>();
        private volatile Entry _current;

        /// <summary>The operation holding the SolidWorks thread right now, or null.</summary>
        public Entry Current => _current;

        public Entry Get(string operationId)
        {
            Entry e;
            return _entries.TryGetValue(operationId ?? "", out e) ? e : null;
        }

        public Entry Queue(string operationId, string tool)
        {
            var e = new Entry { OperationId = operationId, Tool = tool };
            _entries[operationId] = e;
            _order.Enqueue(operationId);
            string old;
            while (_order.Count > Keep && _order.TryDequeue(out old)) { Entry gone; _entries.TryRemove(old, out gone); }
            return e;
        }

        /// <summary>Runs on the STA thread.</summary>
        public T Run<T>(Entry entry, Func<T> work) where T : class
        {
            entry.StartedUtc = DateTime.UtcNow;
            _current = entry;
            try
            {
                T result = work();
                entry.Response = result as ExecutionResponse;
                return result;
            }
            catch (Exception ex) { entry.Error = ex.Message; throw; }
            finally { _current = null; entry.Done = true; }
        }
    }
}
