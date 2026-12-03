using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Threading;
using Newtonsoft.Json;

namespace P42.NotifiableObject
{
    public abstract class BaseNotifiablePropertyObject : INotifyPropertyChanged
    {
        [JsonIgnore]
        private static readonly Lock ClassLock = new ();

        [JsonIgnore]
        public static SynchronizationContext? SyncContext
        {
            get
            {
                lock (ClassLock)
                    return field;
            }
            set 
            {
                lock (ClassLock)
                    field = value;
            }
        } 
        
        [JsonIgnore]
        // ReSharper disable once MemberCanBePrivate.Global
        public static long InstanceCount { get; private set; }

        [JsonIgnore]
        private readonly Lock _lock = new();
        
        [JsonIgnore]
        // ReSharper disable once UnusedAutoPropertyAccessor.Global
        public long InstanceId { get; private set; }

        [JsonIgnore]
        // ReSharper disable once UnassignedGetOnlyAutoProperty
        public virtual bool Logging { get; }

        // Pending notifications while batching: de-duplicated, first-change order preserved. Guarded by _lock.
        private readonly List<string> _batchedPropertyChanges = [];
        private readonly HashSet<string> _batchedPropertyNames = [];

        private int _batchChanges;
        [JsonIgnore]
        public bool BatchChanges
        {
            get
            {
                lock (_lock)
                    return _batchChanges > 0;
            }
            set
            {
                string[] pending;
                lock (_lock)
                {
                    if (value)
                        _batchChanges++;
                    else if (_batchChanges > 0)
                        _batchChanges--;
                    if (_batchChanges != 0 || _batchedPropertyChanges.Count == 0) 
                        return;

                    pending = _batchedPropertyChanges.ToArray();
                    _batchedPropertyChanges.Clear();
                    _batchedPropertyNames.Clear();
                }

                foreach (var name in pending)
                    RaisePropertyChanged(name);
            }
        }

        /// <summary>
        /// Starts batching property change notifications until the returned scope is disposed.
        /// Prefer this over setting <see cref="BatchChanges"/> manually: it is exception-safe.
        /// </summary>
        public IDisposable BeginBatch()
        {
            BatchChanges = true;
            return new BatchScope(this);
        }

        private sealed class BatchScope(BaseNotifiablePropertyObject owner) : IDisposable
        {
            private BaseNotifiablePropertyObject? _owner = owner;

            public void Dispose()
                => Interlocked.Exchange(ref _owner, null)?.BatchChanges = false;
        }

        [JsonIgnore]
        public bool HasChanged
        {
            get
            {
                lock (_lock)
                    return field;
            }
            protected set
            {
                if (_deserializing)
                    return;
                
                lock (_lock)
                    field = value;
            }
        }

        private bool _deserializing;
        
        [OnDeserializing]
        internal void OnDeserializing(StreamingContext context)
            => _deserializing = true;
        [OnDeserialized]
        internal void OnDeserializedMethod(StreamingContext context)
            => _deserializing = false;


        internal BaseNotifiablePropertyObject()
        {
            lock (ClassLock)
            {
                InstanceId = InstanceCount++;
            }
        }

        #region Property Change Handler
        //public event PropertyChangedEventHandler PropertyChanged;
        private readonly AsyncAwaitBestPractices.WeakEventManager _propertyChangedEventManager = new();
        public event PropertyChangedEventHandler? PropertyChanged
        {
            add => _propertyChangedEventManager.AddEventHandler(value, nameof(PropertyChanged));
            remove => _propertyChangedEventManager.RemoveEventHandler(value, nameof(PropertyChanged));
        }

        protected virtual void OnPropertyChanged([CallerMemberName] string propertyName = "")
        {
            if (_deserializing)
                return;
            
            lock (_lock)
            {
                // Checked and queued under the same lock as the drain, so a change can't be stranded.
                if (_batchChanges > 0)
                {
                    // HasSet.Add only adds if the item is not already in the set.
                    _batchedPropertyChanges.Add(propertyName);
                    return;
                }
            }

            RaisePropertyChanged(propertyName);
        }

        private void RaisePropertyChanged(string propertyName)
        {
            var context = SyncContext;
            if (context == null || SynchronizationContext.Current == context)
            {
                RaiseOnCurrentThread(this, propertyName);
                return;
            }

            // Hold the object weakly so a stalled / never-pumped context can't keep it alive.
            context.Post(static state =>
            {
                var (weakSelf, name) = ((WeakReference<BaseNotifiablePropertyObject>, string))state!;
                if (weakSelf.TryGetTarget(out var self))
                    RaiseOnCurrentThread(self, name);
            }, (new WeakReference<BaseNotifiablePropertyObject>(this), propertyName));
        }

        private static void RaiseOnCurrentThread(BaseNotifiablePropertyObject self, string propertyName)
            => self._propertyChangedEventManager.RaiseEvent(self, new PropertyChangedEventArgs(propertyName), nameof(PropertyChanged));


        #endregion


    }
}
