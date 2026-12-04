using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using static System.Math;
using Alias = System.Text.StringBuilder;

namespace Constructs.E2E;

// E2E construct-coverage fixture. Each declaration below is a probe named in
// scripts/e2e_checks.py (CAPTURED = must be present; GAP = known-missing, reported).

[AttributeUsage(AttributeTargets.All)]
public sealed class MarkerAttribute(string tag) : Attribute
{
    public string Tag { get; } = tag;
}

public interface IShape
{
    double Area();
    string Describe() => $"shape {Area()}";          // default interface method
    static abstract IShape Unit();                    // static abstract member
}

public abstract class ShapeBase
{
    protected ShapeBase(string name) { Name = name; }
    public string Name { get; }
    public abstract double Perimeter();
    public virtual string Label() => Name.ToUpper();
}

[Marker("circle")]
public sealed class Circle : ShapeBase, IShape, IComparable<Circle>
{
    private readonly double _r;
    private static int s_count = Init();              // field initializer call
    public const double Tau = 2 * PI;                 // using static
    public event EventHandler? Changed;               // field-like event
    private EventHandler? _resized;
    public event EventHandler Resized                 // custom event accessors
    {
        add { _resized += value; Log("add"); }
        remove { _resized -= value; Log("remove"); }
    }

    static Circle() { s_count = Init(); }             // static constructor
    public Circle(double r) : base("circle") { _r = r; s_count++; }   // ctor initializer
    public Circle() : this(1.0) { }                   // this(...) chaining
    ~Circle() { Log("finalize"); }                    // finalizer

    public double Radius { get => _r; }               // explicit getter
    public double Diameter => _r * 2;                 // expression-bodied property
    public int Version { get; init; }                 // auto init property
    public double this[int i] => i * _r;              // indexer
    public double this[string k] => k.Length * _r;    // overloaded indexer

    [Marker("area")]
    public double Area() => PI * _r * _r;
    public override double Perimeter() => Tau * _r;
    public override string Label() => base.Label() + "!";
    public static IShape Unit() => new Circle();
    public int CompareTo(Circle? other) => _r.CompareTo(other?._r ?? 0);

    public static Circle operator +(Circle a, Circle b) => new(a._r + b._r);   // operator
    public static implicit operator double(Circle c) => c._r;                  // conversion

    public void Grow([Marker("p")] double by = 1.0, params int[] rest)
    {
        double Scale(double x) => x * by;             // local function
        Func<double, double> sq = x => x * x;         // lambda
        var c2 = this + new Circle(Scale(2));         // operator use
        double d = c2;                                // implicit conversion use
        var n = nameof(Grow);                         // nameof is not a call
        Changed?.Invoke(this, EventArgs.Empty);       // event raise
        sq(d);                                        // delegate invoke
        Console.WriteLine(Max(d, Scale(3)));          // using-static call
        Log(n);
    }

    private static int Init() => 1;
    private static void Log(string s) => Console.WriteLine(s);
}

public record Point(int X, int Y)
{
    public double Len() => Sqrt(X * X + Y * Y);
}

public readonly record struct Pair<T>(T Left, T Right) where T : notnull;

public struct Vec { public int X; public int Dot(Vec o) => X * o.X; }

public enum Color { Red = 1, Green, Blue }

public delegate TOut Mapper<in TIn, out TOut>(TIn value);

public partial class Split { public void A() => B(); }
public partial class Split { public void B() { } }

public class Outer
{
    public class Inner { public void Ping() { } }
    public void Use() => new Inner().Ping();
}

public sealed class Service(IShape shape, Point origin)   // C# 12 primary constructor
{
    public double Run() => shape.Area() + origin.Len();
}

public static class Extensions
{
    public static T Twice<T>(this T x, Func<T, T> f) => f(f(x));
}

public class Generic<T> where T : class, new()
{
    public T Make() => new T();
    public U Map<U>(Func<T, U> f) => f(Make());
}

public static class Entry
{
    public static async Task<int> RunAsync()
    {
        await Task.Delay(1);
        var svc = new Service(new Circle(2), new Point(1, 2));
        var p = new Point(3, 4);
        var q = p with { X = 9 };
        var v = new Vec { X = 2 };
        var sb = new Alias();
        sb.Append(svc.Run());
        var total = Enumerable.Range(0, 3).Select(i => i * 2).Sum();
        new Outer().Use();
        new Split().A();
        var shape = new Circle(3) is { Radius: > 1 } c ? c.Describe2() : "";
        return total + v.Dot(v) + q.X + 3.Twice(x => x + 1);
    }

    public static IEnumerable<int> Iter()
    {
        yield return 1;
        yield return 2;
    }

    public static void Refs(ref int a, out int b, in int c, ref readonly int d) { b = a + c + d; }

    private static string Describe2(this Circle c) => ((IShape)c).Describe();
}
