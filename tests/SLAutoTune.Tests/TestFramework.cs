using System.Diagnostics;
using System.Globalization;

namespace SLAutoTune.Tests;

public sealed class AssertException : Exception
{
    public AssertException(string message) : base(message) { }
}

public static class T
{
    private static int _pass, _fail;
    private static readonly List<string> Failures = new();

    public static void Run(string name, Action test)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            test();
            _pass++;
            Console.WriteLine($"  ok    {name} ({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            _fail++;
            Failures.Add($"{name}: {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine($"  FAIL  {name}: {ex.GetType().Name}: {ex.Message}");
            if (ex is not AssertException) Console.WriteLine(ex.StackTrace);
        }
    }

    public static void Section(string title) => Console.WriteLine($"\n== {title}");

    public static int Summary()
    {
        Console.WriteLine($"\n{_pass} passed, {_fail} failed");
        foreach (var f in Failures) Console.WriteLine("  - " + f);
        return _fail == 0 ? 0 : 1;
    }

    public static void Eq<TV>(TV expected, TV actual, string what = "")
    {
        if (!EqualityComparer<TV>.Default.Equals(expected, actual))
            throw new AssertException($"{what} expected <{expected}> but was <{actual}>");
    }

    public static void True(bool cond, string what)
    {
        if (!cond) throw new AssertException(what);
    }

    public static void Near(double expected, double actual, double tol, string what = "")
    {
        if (double.IsNaN(actual) || Math.Abs(expected - actual) > tol)
            throw new AssertException(string.Create(CultureInfo.InvariantCulture, $"{what} expected {expected} +/- {tol} but was {actual}"));
    }

    public static void Throws<TEx>(Action a, string what) where TEx : Exception
    {
        try { a(); }
        catch (TEx) { return; }
        throw new AssertException($"{what}: expected {typeof(TEx).Name}");
    }

    public static void BytesEq(byte[] expected, byte[] actual, string what)
    {
        if (!expected.AsSpan().SequenceEqual(actual))
            throw new AssertException($"{what}: bytes differ (expected {expected.Length} bytes, got {actual.Length})\n  exp: {Show(expected)}\n  got: {Show(actual)}");
    }

    private static string Show(byte[] b) => System.Text.Encoding.UTF8.GetString(b).Replace("\r", "\\r").Replace("\n", "\\n");
}
