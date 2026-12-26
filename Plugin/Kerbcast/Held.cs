using System;
using System.Collections.Generic;

namespace Kerbcast
{
    /*
     * Values changed for one render and put back after it. What is put back is
     * the very value read before the change, never one worked back from it, so
     * nothing drifts however many frames borrow it. A change to the value
     * already there is not written. Restore goes last to first and reaches
     * every item even when a write throws, then throws the first failure.
     */
    internal sealed class Held<TItem, TValue>
    {
        private readonly Action<TItem, TValue> _write;
        private readonly List<KeyValuePair<TItem, TValue>> _was = new List<KeyValuePair<TItem, TValue>>();

        public Held(Action<TItem, TValue> write)
        {
            _write = write;
        }

        public int Count => _was.Count;

        /* Writes `now` over `was`, the value `item` has. False when they are the same and nothing was done. */
        public bool Hold(TItem item, TValue was, TValue now)
        {
            if (EqualityComparer<TValue>.Default.Equals(was, now)) return false;
            Keep(item, was);
            _write(item, now);
            return true;
        }

        /* Remembers `was` for an item the caller is about to change in its own way. */
        public void Keep(TItem item, TValue was) => _was.Add(new KeyValuePair<TItem, TValue>(item, was));

        public void Restore()
        {
            Exception first = null;
            for (int i = _was.Count - 1; i >= 0; i--)
            {
                try { _write(_was[i].Key, _was[i].Value); }
                catch (Exception ex) { first = first ?? ex; }
            }
            _was.Clear();
            if (first != null) throw new InvalidOperationException($"a held value was not put back: {first.Message}", first);
        }
    }
}
