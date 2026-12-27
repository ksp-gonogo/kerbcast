using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Kerbcast;

int failures = 0;
void Check(bool cond, string msg)
{
    Console.WriteLine((cond ? "ok   " : "FAIL ") + msg);
    if (!cond) failures++;
}

/* A clock that moves only as the stand-in compiler is called. */
double clock = 0;
var seen = new List<MethodBase>();
Action<MethodBase> fake = m =>
{
    seen.Add(m);
    clock += 1;
    if (m.Name == nameof(Sample.Broken)) throw new InvalidOperationException("cannot");
};
Type[] Trees(Type p) => Array.IndexOf(p.GetGenericParameterConstraints(), typeof(IBodyTree)) >= 0 ? new[] { typeof(FlatTree), typeof(RingBodies<FlatTree>) } : null;

/* ---- what is compiled ---- */
{
    seen.Clear();
    clock = 0;
    var w = new CodeWarmup(new[] { typeof(Sample), typeof(Abstract), typeof(INothing), typeof(Native), typeof(Holder<>), typeof(Plain<>) }, Trees, () => clock, fake);
    int steps = 0;
    while (!w.Step(0) && steps < 1000) steps++;
    var names = seen.Select(m => $"{m.DeclaringType.Name}.{m.Name}").ToList();
    Check(w.Done, "every method is reached");
    Check(names.Contains("Sample.Run") && names.Contains("Sample..ctor") && names.Contains("Sample.Static"), "plain methods and constructors are compiled");
    Check(!names.Contains("Sample..cctor"), "a type's initializer is left to run when the type is first used");
    Check(seen.Count(m => m.Name == nameof(Sample.Solve)) == 2, "a method generic over a body tree is compiled for each tree offered");
    Check(seen.Where(m => m.Name == nameof(Sample.Solve)).All(m => !m.ContainsGenericParameters), "with its type arguments filled");
    Check(!names.Contains("Sample.Other"), "a generic method nothing is offered for is left alone");
    Check(!names.Contains("Abstract.Must") && names.Contains("Abstract.Can"), "abstract methods are left alone, the rest of their type is not");
    Check(!names.Any(n => n.StartsWith("INothing")), "an interface has nothing to compile");
    Check(!names.Any(n => n.StartsWith("Native")), "a type that calls native code is left alone");
    Check(seen.Count(m => m.DeclaringType.IsGenericType && m.DeclaringType.GetGenericTypeDefinition() == typeof(Holder<>) && m.Name == "Get") == 2,
        "a generic type over a body tree is compiled for each tree offered");
    Check(!names.Any(n => n.StartsWith("Plain")), "a generic type nothing is offered for is left alone");
    Check(w.Failed == 1 && w.FirstFailure != null && w.FirstFailure.Contains("Broken"), $"a method that cannot be compiled is counted and passed over ({w.FirstFailure})");
    Check(w.Compiled + w.Failed == seen.Count, "every method tried is counted once");
    Check(w.Steps == steps + 1, "a step with no budget compiles one method");
    int before = seen.Count;
    Check(w.Step(100) && seen.Count == before, "once done, a step does nothing");
}

/* ---- the budget ---- */
{
    seen.Clear();
    clock = 0;
    var w = new CodeWarmup(new[] { typeof(Sample), typeof(Abstract), typeof(Holder<>) }, Trees, () => clock, fake);
    w.Step(3);
    Check(seen.Count == 3, $"a step stops once its budget is spent ({seen.Count} methods for 3 ms at 1 ms each)");
    w.Step(2.5);
    Check(seen.Count == 6, "and the next picks up where it stopped");
    Check(Math.Abs(w.WorkMs - 6) < 1e-9, "its time is the clock's");
    var first = new HashSet<MethodBase>(seen);
    while (!w.Step(3)) { }
    Check(seen.Count == seen.Distinct().Count(), "no method is compiled twice");
    Check(first.All(seen.Contains), "nothing is skipped across steps");
}

/* ---- for real, on the plugin's own solves ---- */
{
    var types = typeof(PastInstant).Assembly.GetTypes().Where(t => t.Namespace == "Kerbcast" && t != typeof(CodeWarmup)).ToArray();
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var w = new CodeWarmup(types, Trees, () => sw.Elapsed.TotalMilliseconds);
    int steps = 0;
    while (!w.Step(2) && steps < 100000) steps++;
    Check(w.Done && w.Compiled > 200, $"the ring and solve code compiles: {w.Compiled} methods in {w.WorkMs:F0} ms over {w.Steps} steps");
    Check(w.Failed == 0, $"with nothing failing ({w.FirstFailure ?? "none"})");
    var craft = typeof(PastInstant).GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.Name == "Craft" && m.IsGenericMethodDefinition).ToList();
    Check(craft.Count > 0, "the solve for a craft is generic over its body tree, so it needs filling");
}

Console.WriteLine(failures == 0 ? "ALL PASS" : $"FAILS: {failures}");
return failures == 0 ? 0 : 1;

internal struct FlatTree : IBodyTree
{
    public bool TryParent(int body, out int parent) { parent = -1; return false; }
    public bool TryOffset(int body, double ut, out DVec3 offset) { offset = default; return true; }
}

internal class Sample
{
    public static int Counter = Environment.TickCount;
    public int Run() => Counter + 1;
    public static int Static() => 2;
    public void Broken() { }
    public double Solve<TB>(ref TB tree) where TB : IBodyTree => tree.TryOffset(0, 0, out var o) ? o.X : 0;
    public T Other<T>(T value) => value;
}

internal abstract class Abstract
{
    public abstract int Must();
    public int Can() => 1;
}

internal interface INothing
{
    void Nothing();
}

internal static class Native
{
    [DllImport("no-such-library")]
    private static extern int Missing();
    public static int Call() => Missing();
}

internal struct Holder<TB> where TB : IBodyTree
{
    public TB Tree;
    public bool Get(out DVec3 o) => Tree.TryOffset(0, 0, out o);
}

internal class Plain<T>
{
    public T Value;
    public T Get() => Value;
}
