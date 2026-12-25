// Chungus integration: Nash Doggers. Not part of the upstream mod.
using System;
using System.Collections.Generic;
using System.Threading;

namespace X2Coop.Reports
{
    /// <summary>
    /// Runs jobs one after the other on a pool thread, in the order they came. A job that fails is
    /// only counted: a line in the log about it would be the next thing to report.
    /// </summary>
    internal sealed class ReportWorker
    {
        private const int MaxJobs = 100;
        private readonly Queue<Action> _jobs = new Queue<Action>();
        private bool _busy;

        internal int Faults { get; private set; }

        internal bool Idle { get { lock (_jobs) { return !_busy; } } }

        internal void Post(Action job)
        {
            lock (_jobs)
            {
                if (_jobs.Count >= MaxJobs) { Faults++; return; }
                _jobs.Enqueue(job);
                if (_busy) { return; }
                _busy = true;
            }
            ThreadPool.QueueUserWorkItem(Run);
        }

        private void Run(object unused)
        {
            while (true)
            {
                Action job;
                lock (_jobs)
                {
                    if (_jobs.Count == 0)
                    {
                        _busy = false;
                        Monitor.PulseAll(_jobs);
                        return;
                    }
                    job = _jobs.Dequeue();
                }
                try { job(); }
                catch (Exception) { lock (_jobs) { Faults++; } }
            }
        }

        /// <summary>Waits until nothing is left to do, but no longer than this.</summary>
        internal void Finish(int maxMs)
        {
            DateTime end = DateTime.UtcNow.AddMilliseconds(maxMs);
            lock (_jobs)
            {
                while (_busy)
                {
                    int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0 || !Monitor.Wait(_jobs, left)) { return; }
                }
            }
        }
    }
}
