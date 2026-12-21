using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// The setting "Heavy NAS jobs at once". The scan, the deep check, re-checks and fixes each read whole video
    /// files; every one of them takes a slot here for the file it works on and gives it back after, so no more than
    /// the set number read the NAS at the same moment. Who waits longest goes first, except that a job someone
    /// clicked (a fix, a re-check) goes ahead of the scan and the deep check.
    /// </summary>
    public sealed class JobSlots
    {
        /// <summary>Priorities: the higher one is served first.</summary>
        public const int Deep = 0, Scan = 1, Click = 2;

        private readonly Func<int> _cap;
        private readonly object _lock = new object();
        private readonly List<Waiter> _waiters = new List<Waiter>();
        private int _running;
        private long _seq;

        private sealed class Waiter
        {
            public int Priority;
            public long Seq;
            public TaskCompletionSource<bool> Ready;
        }

        /// <param name="cap">Asked each time a slot is wanted or given back, so a changed setting counts at once. Below 1 counts as 1.</param>
        public JobSlots(Func<int> cap)
        {
            _cap = cap ?? (() => 1);
        }

        private int Cap => Math.Max(1, _cap());

        /// <summary>How many jobs hold a slot right now.</summary>
        public int Running { get { lock (_lock) return _running; } }

        /// <summary>How many jobs wait for a slot right now.</summary>
        public int Waiting { get { lock (_lock) return _waiters.Count; } }

        /// <summary>
        /// Called (outside the lock) when a job has to wait, with its priority: a lower job that can give way, the
        /// scan when only one job may run, stops its file so the waiting one starts at once.
        /// </summary>
        public Action<int> MustWait { get; set; }

        /// <summary>Whether a job of a higher priority than <paramref name="priority"/> waits for a slot.</summary>
        public bool HigherWaiting(int priority)
        {
            lock (_lock) return _waiters.Any(w => w.Priority > priority);
        }

        /// <summary>Waits for a free slot. Dispose what comes back to give the slot up.</summary>
        public async Task<IDisposable> Enter(int priority, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Waiter waiter;
            lock (_lock)
            {
                // Free, and nobody who should go first is waiting.
                if (_running < Cap && !_waiters.Any(w => w.Priority >= priority))
                {
                    _running++;
                    return new Slot(this);
                }
                waiter = new Waiter { Priority = priority, Seq = _seq++, Ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
                _waiters.Add(waiter);
            }
            try { MustWait?.Invoke(priority); } catch (Exception) { }
            using (ct.Register(() =>
            {
                lock (_lock) _waiters.Remove(waiter);
                waiter.Ready.TrySetCanceled();
            }))
            {
                await waiter.Ready.Task.ConfigureAwait(false);
            }
            return new Slot(this);
        }

        /// <summary>After the setting was raised: lets waiting jobs in without waiting for a slot to come back.</summary>
        public void Recount()
        {
            lock (_lock) Grant();
        }

        private void Release()
        {
            lock (_lock)
            {
                _running--;
                Grant();
            }
        }

        private void Grant()
        {
            while (_running < Cap && _waiters.Count > 0)
            {
                var next = _waiters.OrderByDescending(w => w.Priority).ThenBy(w => w.Seq).First();
                _waiters.Remove(next);
                // A waiter that was cancelled this very moment doesn't take the slot.
                if (next.Ready.TrySetResult(true)) _running++;
            }
        }

        private sealed class Slot : IDisposable
        {
            private JobSlots _owner;

            public Slot(JobSlots owner) { _owner = owner; }

            public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
        }
    }

    /// <summary>
    /// Which file each job is working on, so two jobs never work on the same file. The scan and the deep check give a
    /// file up when a clicked job (a fix, a re-check, a delete) wants it.
    /// </summary>
    public sealed class PathClaims
    {
        private readonly Dictionary<string, Action> _held = new Dictionary<string, Action>(StringComparer.OrdinalIgnoreCase);

        /// <param name="giveUp">Called when a clicked job wants this file: stop working on it. Null for a job that can't be asked.</param>
        /// <returns>false when another job has the file.</returns>
        public bool TryClaim(string path, Action giveUp = null)
        {
            lock (_held)
            {
                if (_held.ContainsKey(path)) return false;
                _held[path] = giveUp;
                return true;
            }
        }

        public void Release(string path)
        {
            lock (_held) _held.Remove(path);
        }

        public bool IsClaimed(string path)
        {
            lock (_held) return _held.ContainsKey(path);
        }

        /// <summary>The folders of the files being worked on.</summary>
        public List<string> Folders()
        {
            lock (_held)
                return _held.Keys.Select(FolderOf).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// The folder a rename of this file would move: the file's own folder, or the show's when the file sits in a
        /// season folder.
        /// </summary>
        public static string ScopeOf(string path)
        {
            var dir = FolderOf(path);
            var leaf = dir.Substring(dir.LastIndexOfAny(new[] { '\\', '/' }) + 1);
            if (leaf.StartsWith("Season", StringComparison.OrdinalIgnoreCase) || leaf.StartsWith("Specials", StringComparison.OrdinalIgnoreCase))
                return FolderOf(dir);
            return dir;
        }

        /// <summary>The path up to its last separator, whichever kind (a share's path is read the same on any system).</summary>
        public static string FolderOf(string path)
        {
            var p = path ?? "";
            var cut = p.LastIndexOfAny(new[] { '\\', '/' });
            return cut > 0 ? p.Substring(0, cut) : p;
        }

        /// <summary>Asks every job working on a file under the folder to give it up, and waits for them to let go.</summary>
        /// <returns>false when one still holds a file there after <paramref name="wait"/>.</returns>
        public async Task<bool> GiveUpUnder(string folder, TimeSpan wait, CancellationToken ct)
        {
            var prefix = (folder ?? "").TrimEnd('\\', '/');
            if (prefix.Length == 0) return true;
            var until = DateTime.UtcNow + wait;
            while (true)
            {
                List<Action> asked;
                lock (_held)
                    asked = _held.Where(h => h.Key.Length > prefix.Length && h.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                                             && (h.Key[prefix.Length] == '\\' || h.Key[prefix.Length] == '/')).Select(h => h.Value).ToList();
                if (asked.Count == 0) return true;
                foreach (var giveUp in asked) { try { giveUp?.Invoke(); } catch (Exception) { } }
                if (DateTime.UtcNow > until) return false;
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// For a clicked job: takes the file, asking the scan or deep check to give it up first when one of them has
        /// it. Gives up itself after <paramref name="wait"/> (another clicked job has the file).
        /// </summary>
        public async Task<bool> Take(string path, TimeSpan wait, CancellationToken ct)
        {
            var until = DateTime.UtcNow + wait;
            while (true)
            {
                Action giveUp;
                lock (_held)
                {
                    if (!_held.TryGetValue(path, out giveUp))
                    {
                        _held[path] = null;
                        return true;
                    }
                }
                try { giveUp?.Invoke(); } catch (Exception) { }
                if (DateTime.UtcNow > until) return false;
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
    }
}
