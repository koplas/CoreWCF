// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Threading;

namespace CoreWCF.Runtime
{
    // IOThreadTimer has several characterstics that are important for performance:
    // - Timers that expire benefit from being scheduled to run on IO threads using IOThreadScheduler.Schedule.
    // - Both queues share a one-shot runtime timer. Pending deadlines do not occupy a worker thread.
    // - Timers are stored in an array-based priority queue to reduce the amount of time spent in updates, and
    //   to always provide O(1) access to the minimum timer (the first one that will expire).
    // - The standard textbook priority queue data structure is extended to allow efficient Delete in addition to 
    //   DeleteMin for efficient handling of canceled timers.
    // - Timers that are typically set, then immediately canceled (such as a retry timer, 
    //   or a flush timer), are tracked separately from more stable timers, to avoid having 
    //   to update the runtime timer in the typical case when a timer is canceled. Whether
    //   a timer instance follows this pattern is specified when the timer is constructed.
    // - Extending a timer by a configurable time delta (maxSkew) does not involve updating the
    //   runtime timer, or taking a lock.
    // - Setting or canceling a timer does not typically involve any allocations.

    internal class IOThreadTimer
    {
        private const int maxSkewInMillisecondsDefault = 100;
        private Action<object> _callback;
        private object _callbackState;
        private long _dueTime;
        private int _index;
        private readonly long _maxSkew;
        private readonly TimerGroup _timerGroup;

        public IOThreadTimer(Action<object> callback, object callbackState, bool isTypicallyCanceledShortlyAfterBeingSet)
            : this(callback, callbackState, isTypicallyCanceledShortlyAfterBeingSet, maxSkewInMillisecondsDefault)
        {
        }

        public IOThreadTimer(Action<object> callback, object callbackState, bool isTypicallyCanceledShortlyAfterBeingSet, int maxSkewInMilliseconds)
        {
            _callback = callback;
            _callbackState = callbackState;
            _maxSkew = Ticks.FromMilliseconds(maxSkewInMilliseconds);
            _timerGroup =
                (isTypicallyCanceledShortlyAfterBeingSet ? TimerManager.Value.VolatileTimerGroup : TimerManager.Value.StableTimerGroup);
        }

        public bool Cancel()
        {
            return TimerManager.Value.Cancel(this);
        }

        public void Set(TimeSpan timeFromNow)
        {
            if (timeFromNow != TimeSpan.MaxValue)
            {
                SetAt(Ticks.Add(Ticks.Now, Ticks.FromTimeSpan(timeFromNow)));
            }
        }

        public void Set(int millisecondsFromNow)
        {
            SetAt(Ticks.Add(Ticks.Now, Ticks.FromMilliseconds(millisecondsFromNow)));
        }

        public void SetAt(long dueTime)
        {
            TimerManager.Value.Set(this, dueTime);
        }

        protected void Reinitialize(Action<object> callback, object callbackState)
        {
            _callback = callback;
            _callbackState = callbackState;
        }

        internal static void KillTimers()
        {
            TimerManager.Value.Kill();
        }

        private class TimerManager
        {
            private static readonly TimerManager s_value = new TimerManager();
            private readonly Timer _timer;
            private long? _scheduledDueTime;
            private bool _stopped;

            public TimerManager()
            {
                StableTimerGroup = new TimerGroup();
                VolatileTimerGroup = new TimerGroup();
                // The shared timer must not capture the first caller's request context.
                if (ExecutionContext.IsFlowSuppressed())
                {
                    _timer = CreateTimer();
                }
                else
                {
                    using (ExecutionContext.SuppressFlow())
                    {
                        _timer = CreateTimer();
                    }
                }
            }

            private Timer CreateTimer() => new Timer(OnTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);

            private object ThisLock
            {
                get { return this; }
            }

            public static TimerManager Value
            {
                get
                {
                    return s_value;
                }
            }

            public TimerGroup StableTimerGroup { get; private set; }
            public TimerGroup VolatileTimerGroup { get; private set; }

            internal void Kill()
            {
                lock (ThisLock)
                {
                    _stopped = true;
                    _timer.Dispose();
                }
            }

            public void Set(IOThreadTimer timer, long dueTime)
            {
                long timeDiff = dueTime - timer._dueTime;
                if (timeDiff < 0)
                {
                    timeDiff = -timeDiff;
                }

                if (timeDiff > timer._maxSkew)
                {
                    lock (ThisLock)
                    {
                        if (_stopped)
                        {
                            return;
                        }

                        TimerQueue queue = timer._timerGroup.TimerQueue;
                        bool minimumChanged = timer._index > 0
                            ? queue.UpdateTimer(timer, dueTime)
                            : queue.InsertTimer(timer, dueTime);
                        if (minimumChanged)
                        {
                            ArmNextTimer();
                        }
                    }
                }
            }

            public bool Cancel(IOThreadTimer timer)
            {
                lock (ThisLock)
                {
                    if (timer._index > 0)
                    {
                        bool wasMinimum = timer._index == 1;
                        timer._timerGroup.TimerQueue.DeleteTimer(timer);
                        if (wasMinimum && !_stopped)
                        {
                            ArmNextTimer();
                        }

                        return true;
                    }
                    else
                    {
                        return false;
                    }
                }
            }

            private void OnTimerElapsed(object state)
            {
                lock (ThisLock)
                {
                    // Change and Dispose cannot retract an already queued callback.
                    if (_stopped || !_scheduledDueTime.HasValue)
                    {
                        return;
                    }

                    long now = Ticks.Now;
                    if (now >= _scheduledDueTime.Value)
                    {
                        ScheduleElapsedTimers(now);
                    }

                    _scheduledDueTime = null;
                    ArmNextTimer();
                }
            }

            // Called under ThisLock. Recheck absolute deadlines after early wakes or long delays.
            private void ArmNextTimer()
            {
                TimerQueue stable = StableTimerGroup.TimerQueue;
                TimerQueue volatileQueue = VolatileTimerGroup.TimerQueue;
                if (stable.Count == 0 && volatileQueue.Count == 0)
                {
                    if (_scheduledDueTime.HasValue)
                    {
                        _timer.Change(Timeout.Infinite, Timeout.Infinite);
                        _scheduledDueTime = null;
                    }
                    return;
                }

                long dueTime = Math.Min(stable.Count == 0 ? long.MaxValue : stable.MinTimer._dueTime,
                    volatileQueue.Count == 0 ? long.MaxValue : volatileQueue.MinTimer._dueTime);
                if (_scheduledDueTime == dueTime)
                {
                    return;
                }

                long now = Ticks.Now;
                long delay = dueTime <= now ? 0 : 1 + (dueTime - now - 1) / TimeSpan.TicksPerMillisecond;
                _timer.Change((int)Math.Min(delay, int.MaxValue), Timeout.Infinite);
                _scheduledDueTime = dueTime;
            }

            private void ScheduleElapsedTimers(long now)
            {
                ScheduleElapsedTimers(StableTimerGroup, now);
                ScheduleElapsedTimers(VolatileTimerGroup, now);
            }

            private void ScheduleElapsedTimers(TimerGroup timerGroup, long now)
            {
                TimerQueue timerQueue = timerGroup.TimerQueue;
                while (timerQueue.Count > 0)
                {
                    IOThreadTimer timer = timerQueue.MinTimer;
                    long timeDiff = timer._dueTime - now;
                    if (timeDiff <= timer._maxSkew)
                    {
                        timerQueue.DeleteMinTimer();
                        ActionItem.Schedule(timer._callback, timer._callbackState);
                    }
                    else
                    {
                        break;
                    }
                }
            }

        }

        private class TimerGroup
        {
            public TimerGroup()
            {
                TimerQueue = new TimerQueue();
            }

            public TimerQueue TimerQueue { get; private set; }
        }

        private class TimerQueue
        {
            private IOThreadTimer[] _timers;

            public TimerQueue()
            {
                _timers = new IOThreadTimer[4];
            }

            public int Count { get; private set; }

            public IOThreadTimer MinTimer
            {
                get
                {
                    Fx.Assert(Count > 0, "Should have at least one timer in our queue.");
                    return _timers[1];
                }
            }
            public void DeleteMinTimer()
            {
                IOThreadTimer minTimer = MinTimer;
                DeleteMinTimerCore();
                minTimer._index = 0;
                minTimer._dueTime = 0;
            }
            public void DeleteTimer(IOThreadTimer timer)
            {
                int index = timer._index;

                Fx.Assert(index > 0, "");
                Fx.Assert(index <= Count, "");

                IOThreadTimer[] timers = _timers;

                for (; ; )
                {
                    int parentIndex = index / 2;

                    if (parentIndex >= 1)
                    {
                        IOThreadTimer parentTimer = timers[parentIndex];
                        timers[index] = parentTimer;
                        parentTimer._index = index;
                    }
                    else
                    {
                        break;
                    }

                    index = parentIndex;
                }

                timer._index = 0;
                timer._dueTime = 0;
                timers[1] = null;
                DeleteMinTimerCore();
            }

            public bool InsertTimer(IOThreadTimer timer, long dueTime)
            {
                Fx.Assert(timer._index == 0, "Timer should not have an index.");

                IOThreadTimer[] timers = _timers;

                int index = Count + 1;

                if (index == timers.Length)
                {
                    timers = new IOThreadTimer[timers.Length * 2];
                    Array.Copy(_timers, timers, _timers.Length);
                    _timers = timers;
                }

                Count = index;

                if (index > 1)
                {
                    for (; ; )
                    {
                        int parentIndex = index / 2;

                        if (parentIndex == 0)
                        {
                            break;
                        }

                        IOThreadTimer parent = timers[parentIndex];

                        if (parent._dueTime > dueTime)
                        {
                            timers[index] = parent;
                            parent._index = index;
                            index = parentIndex;
                        }
                        else
                        {
                            break;
                        }
                    }
                }

                timers[index] = timer;
                timer._index = index;
                timer._dueTime = dueTime;
                return index == 1;
            }
            public bool UpdateTimer(IOThreadTimer timer, long dueTime)
            {
                int index = timer._index;

                IOThreadTimer[] timers = _timers;
                int count = Count;

                Fx.Assert(index > 0, "");
                Fx.Assert(index <= count, "");

                int parentIndex = index / 2;
                if (parentIndex == 0 ||
                    timers[parentIndex]._dueTime <= dueTime)
                {
                    int leftChildIndex = index * 2;
                    if (leftChildIndex > count ||
                        timers[leftChildIndex]._dueTime >= dueTime)
                    {
                        int rightChildIndex = leftChildIndex + 1;
                        if (rightChildIndex > count ||
                            timers[rightChildIndex]._dueTime >= dueTime)
                        {
                            timer._dueTime = dueTime;
                            return index == 1;
                        }
                    }
                }

                DeleteTimer(timer);
                InsertTimer(timer, dueTime);
                return true;
            }

            private void DeleteMinTimerCore()
            {
                int count = Count;

                if (count == 1)
                {
                    Count = 0;
                    _timers[1] = null;
                }
                else
                {
                    IOThreadTimer[] timers = _timers;
                    IOThreadTimer lastTimer = timers[count];
                    Count = --count;

                    int index = 1;
                    for (; ; )
                    {
                        int leftChildIndex = index * 2;

                        if (leftChildIndex > count)
                        {
                            break;
                        }

                        int childIndex;
                        IOThreadTimer child;

                        if (leftChildIndex < count)
                        {
                            IOThreadTimer leftChild = timers[leftChildIndex];
                            int rightChildIndex = leftChildIndex + 1;
                            IOThreadTimer rightChild = timers[rightChildIndex];

                            if (rightChild._dueTime < leftChild._dueTime)
                            {
                                child = rightChild;
                                childIndex = rightChildIndex;
                            }
                            else
                            {
                                child = leftChild;
                                childIndex = leftChildIndex;
                            }
                        }
                        else
                        {
                            childIndex = leftChildIndex;
                            child = timers[childIndex];
                        }

                        if (lastTimer._dueTime > child._dueTime)
                        {
                            timers[index] = child;
                            child._index = index;
                        }
                        else
                        {
                            break;
                        }

                        index = childIndex;

                        if (leftChildIndex >= count)
                        {
                            break;
                        }
                    }

                    timers[index] = lastTimer;
                    lastTimer._index = index;
                    timers[count + 1] = null;
                }
            }
        }

    }
}
