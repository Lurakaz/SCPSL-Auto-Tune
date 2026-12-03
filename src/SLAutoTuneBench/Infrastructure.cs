using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using LabApi.Features.Console;

namespace SLAutoTuneBench
{
    /// <summary>Settings: SLAT_* environment variables at server start, overridden by control.txt at each join.</summary>
    internal static class Settings
    {
        public static string Dir = "";
        public static bool Active;
        public static string Scenario = "intense";
        public static int Bots = 20;
        public static double WarmupSec = 20;
        public static double MeasureSec = 60;
        /// <summary>The HCZ station's room unless the tool names another one (an empty hczroom= means this one).</summary>
        public const string DefaultHczRoom = "HczMicroHID";
        public static string HczRoom = DefaultHczRoom;
        public static int Seed = 1922;
        public static string RunId = "";

        public static void LoadEnv()
        {
            Dir = Environment.GetEnvironmentVariable("SLAT_DIR") ?? "";
            Active = Dir.Length > 0;
            if (!Active) return;
            Apply("scenario", Environment.GetEnvironmentVariable("SLAT_SCENARIO"));
            Apply("bots", Environment.GetEnvironmentVariable("SLAT_BOTS"));
            Apply("warmup", Environment.GetEnvironmentVariable("SLAT_WARMUP"));
            Apply("measure", Environment.GetEnvironmentVariable("SLAT_MEASURE"));
            Apply("hczroom", Environment.GetEnvironmentVariable("SLAT_HCZROOM"));
            Apply("seed", Environment.GetEnvironmentVariable("SLAT_SEED"));
        }

        /// <summary>Re-reads control.txt (written by the tool before each launch).</summary>
        public static void LoadControl()
        {
            try
            {
                string p = Path.Combine(Dir, "control.txt");
                if (!File.Exists(p)) return;
                foreach (var raw in File.ReadAllLines(p))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    Apply(raw.Substring(0, eq).Trim().ToLowerInvariant(), raw.Substring(eq + 1).Trim());
                }
            }
            catch (Exception e)
            {
                Status.Warn("control", e);
            }
        }

        private static void Apply(string key, string value)
        {
            // Every launch states its room: an empty value is the scenario's own station, not "keep the last one".
            if (key == "hczroom") { HczRoom = string.IsNullOrEmpty(value) ? DefaultHczRoom : value; return; }
            if (string.IsNullOrEmpty(value)) return;
            var ci = CultureInfo.InvariantCulture;
            switch (key)
            {
                case "scenario": Scenario = value.ToLowerInvariant(); break;
                case "bots": if (int.TryParse(value, NumberStyles.Integer, ci, out var b)) Bots = Math.Max(0, Math.Min(60, b)); break;
                case "warmup": if (double.TryParse(value, NumberStyles.Float, ci, out var w)) WarmupSec = Math.Max(0, w); break;
                case "measure": if (double.TryParse(value, NumberStyles.Float, ci, out var m)) MeasureSec = Math.Max(5, m); break;
                case "seed": if (int.TryParse(value, NumberStyles.Integer, ci, out var s)) Seed = s; break;
                case "run": RunId = value; break;
            }
        }
    }

    /// <summary>
    /// Appends lines to &lt;SLAT_DIR&gt;\status.log: "event args | utc=... qpc=... qpf=... t=...".
    /// qpc comes straight from QueryPerformanceCounter, the clock the tool's ETW capture uses.
    /// </summary>
    internal static class Status
    {
        private static string _path = "";
        private static readonly object Lock = new object();
        private static readonly Dictionary<string, int> WarnCounts = new Dictionary<string, int>();
        private static bool _qpcOk = true;
        public static double ScenarioTime;

        [DllImport("kernel32.dll")]
        private static extern bool QueryPerformanceCounter(out long value);

        [DllImport("kernel32.dll")]
        private static extern bool QueryPerformanceFrequency(out long value);

        public static void Init(string dir)
        {
            Directory.CreateDirectory(dir);
            _path = Path.Combine(dir, "status.log");
        }

        public static void Write(string ev, string args = "")
        {
            if (_path.Length == 0) return;
            long qpc = 0, qpf = 0;
            if (_qpcOk)
            {
                try
                {
                    QueryPerformanceCounter(out qpc);
                    QueryPerformanceFrequency(out qpf);
                }
                catch
                {
                    _qpcOk = false;
                }
            }
            string head = string.IsNullOrEmpty(args) ? ev : ev + " " + args.Replace('\n', ' ').Replace('\r', ' ');
            string line = string.Format(CultureInfo.InvariantCulture, "{0} | utc={1:O} qpc={2} qpf={3} t={4:0.000}\n",
                head, DateTime.UtcNow, qpc, qpf, ScenarioTime);
            lock (Lock)
            {
                try { File.AppendAllText(_path, line); }
                catch { }
            }
        }

        /// <summary>Logs a feature failure at most 3 times (a missing member after a game update must not spam).</summary>
        public static void Warn(string feature, Exception e)
        {
            int n;
            lock (Lock)
            {
                WarnCounts.TryGetValue(feature, out n);
                WarnCounts[feature] = n + 1;
            }
            if (n >= 3) return;
            var inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
            Write("warn", feature + ": " + inner.GetType().Name + ": " + inner.Message);
            try { Logger.Warn("[SLAutoTuneBench] " + feature + ": " + inner); } catch { }
        }

        public static void ResetWarnings()
        {
            lock (Lock) WarnCounts.Clear();
        }
    }

    /// <summary>Runs a feature; an exception (including MissingMethodException after a game update) only disables that call.</summary>
    internal static class Safe
    {
        public static void Run(string feature, Action a)
        {
            try { a(); }
            catch (Exception e) { Status.Warn(feature, e); }
        }

        public static T Get<T>(string feature, Func<T> f, T fallback)
        {
            try { return f(); }
            catch (Exception e) { Status.Warn(feature, e); return fallback; }
        }
    }

    /// <summary>Game enums are resolved by NAME against the real types, so values can never drift.</summary>
    internal static class E
    {
        private static readonly Dictionary<string, object> Cache = new Dictionary<string, object>();

        public static T Of<T>(string name) where T : struct
        {
            string key = typeof(T).FullName + "." + name;
            object v;
            lock (Cache)
            {
                if (!Cache.TryGetValue(key, out v))
                {
                    v = Enum.Parse(typeof(T), name, true);
                    Cache[key] = v;
                }
            }
            return (T)v;
        }

        public static bool TryOf<T>(string name, out T value) where T : struct
        {
            try
            {
                value = Of<T>(name);
                return true;
            }
            catch
            {
                value = default(T);
                return false;
            }
        }

        public static List<T> All<T>() where T : struct => Enum.GetValues(typeof(T)).Cast<T>().ToList();

        public static string Name<T>(T value) where T : struct => Enum.GetName(typeof(T), value) ?? value.ToString();
    }

    /// <summary>Real-time clock (not frame- or timescale-driven).</summary>
    internal static class Clock
    {
        private static readonly Stopwatch Sw = Stopwatch.StartNew();
        public static double Now => Sw.Elapsed.TotalSeconds;
    }

    /// <summary>Fires every <c>period</c> seconds of scenario time, without bursts after a hitch.</summary>
    internal sealed class Every
    {
        private readonly double _period;
        private double _next;

        public Every(double period, double firstAt)
        {
            _period = period;
            _next = firstAt;
        }

        public bool Due(double t)
        {
            if (t < _next) return false;
            _next += _period;
            if (t - _next > _period) _next = t + _period;
            return true;
        }
    }
}
