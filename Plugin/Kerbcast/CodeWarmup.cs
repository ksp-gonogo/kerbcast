using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kerbcast
{
    /*
     * Compiles the methods of a list of types ahead of their first call, a
     * slice of time at a go, so code run for the first time does not stall
     * the frame it first runs in. A generic type or method is compiled for
     * each set of type arguments `fill` offers for its parameters, and left
     * alone when it offers none. Abstract and native methods, and every
     * method of a type that calls native code, are left alone. A method that
     * cannot be compiled is counted and passed over.
     */
    internal sealed class CodeWarmup
    {
        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        private readonly IList<Type> _types;
        private readonly Func<Type, Type[]> _fill;
        private readonly Func<double> _clockMs;
        private readonly Action<MethodBase> _compile;
        private readonly List<MethodBase> _queue = new List<MethodBase>();
        private int _type, _next;

        /* `fill` gives the types a generic parameter may be filled with, or null. `compile` stands in for the compiler in tests. */
        public CodeWarmup(IList<Type> types, Func<Type, Type[]> fill, Func<double> clockMs, Action<MethodBase> compile = null)
        {
            _types = types;
            _fill = fill;
            _clockMs = clockMs;
            _compile = compile ?? Compile;
        }

        public bool Done { get; private set; }
        public int Compiled { get; private set; }
        public int Failed { get; private set; }
        public double WorkMs { get; private set; }
        public int Steps { get; private set; }
        /* The first failure, for the log. */
        public string FirstFailure { get; private set; }

        /* Compiles for about `budgetMs`, at least one method. True once every method is compiled. */
        public bool Step(double budgetMs)
        {
            if (Done) return true;
            Steps++;
            double start = _clockMs();
            bool first = true;
            try
            {
                while (first || _clockMs() - start < budgetMs)
                {
                    if (_next >= _queue.Count && !Queue()) return Done = true;
                    var m = _queue[_next++];
                    first = false;
                    try
                    {
                        _compile(m);
                        Compiled++;
                    }
                    catch (Exception ex)
                    {
                        Failed++;
                        if (FirstFailure == null) FirstFailure = $"{m.DeclaringType?.FullName}.{m.Name}: {ex.GetType().Name}: {ex.Message}";
                    }
                }
                return false;
            }
            finally
            {
                WorkMs += _clockMs() - start;
            }
        }

        /* Fills the queue from the next type with anything to compile; false when none is left. */
        private bool Queue()
        {
            _queue.Clear();
            _next = 0;
            while (_queue.Count == 0)
            {
                if (_type >= _types.Count) return false;
                var type = _types[_type++];
                if (type == null || type.IsInterface || CallsNative(type)) continue;
                foreach (var closed in Close(type)) Add(closed);
            }
            return true;
        }

        private IEnumerable<Type> Close(Type type)
        {
            if (!type.IsGenericTypeDefinition)
            {
                yield return type;
                yield break;
            }
            foreach (var args in Fills(type.GetGenericArguments()))
            {
                Type closed;
                try { closed = type.MakeGenericType(args); }
                catch (ArgumentException) { continue; }
                yield return closed;
            }
        }

        private void Add(Type type)
        {
            foreach (var c in type.GetConstructors(All))
                if (!c.IsStatic && Compilable(c)) _queue.Add(c);
            foreach (var m in type.GetMethods(All))
            {
                if (!Compilable(m)) continue;
                if (!m.IsGenericMethodDefinition)
                {
                    _queue.Add(m);
                    continue;
                }
                foreach (var args in Fills(m.GetGenericArguments()))
                {
                    try { _queue.Add(m.MakeGenericMethod(args)); }
                    catch (ArgumentException) { }
                }
            }
        }

        /* Every way of filling `parameters` from what `fill` offers each; none when it offers nothing for any. */
        private List<Type[]> Fills(Type[] parameters)
        {
            var all = new List<Type[]> { new Type[parameters.Length] };
            for (int i = 0; i < parameters.Length; i++)
            {
                var offered = _fill?.Invoke(parameters[i]);
                if (offered == null || offered.Length == 0) return new List<Type[]>();
                var grown = new List<Type[]>(all.Count * offered.Length);
                foreach (var partial in all)
                    foreach (var t in offered)
                    {
                        var next = (Type[])partial.Clone();
                        next[i] = t;
                        grown.Add(next);
                    }
                all = grown;
            }
            return all;
        }

        private static bool Compilable(MethodBase m)
        {
            if (m.IsAbstract || (m.Attributes & MethodAttributes.PinvokeImpl) != 0) return false;
            return (m.MethodImplementationFlags & (MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime)) == 0;
        }

        private static bool CallsNative(Type type)
        {
            foreach (var m in type.GetMethods(All))
                if ((m.Attributes & MethodAttributes.PinvokeImpl) != 0) return true;
            return false;
        }

        /*
         * On Mono, asking for a method's code pointer compiles it, and that
         * is what counts. PrepareMethod is what compiles it on .NET, and
         * whether Mono's does anything at all varies, so its failures pass.
         */
        private static void Compile(MethodBase m)
        {
            try
            {
                var declaring = m.DeclaringType;
                if (declaring != null && declaring.IsGenericType)
                {
                    var args = declaring.GetGenericArguments();
                    var handles = new RuntimeTypeHandle[args.Length];
                    for (int i = 0; i < args.Length; i++) handles[i] = args[i].TypeHandle;
                    RuntimeHelpers.PrepareMethod(m.MethodHandle, handles);
                }
                else RuntimeHelpers.PrepareMethod(m.MethodHandle);
            }
            catch (Exception) { }
            m.MethodHandle.GetFunctionPointer();
        }
    }
}
