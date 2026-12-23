using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace AtlasTable.Common;

/// <summary>
/// All time measurement in the mod goes through this file. Two kinds:
/// <list type="bullet">
/// <item><b>Profiling</b> (<see cref="Timing"/>, <see cref="SyncProfile"/>): timings, byte counts and the worst
/// frame, written to the log. Turn it off by setting <see cref="Timing.Enabled"/> to false: callers stay as they
/// are, every profiling method returns immediately, no clock is read and nothing is allocated or logged.</item>
/// <item><b>Budgets</b> (<see cref="FrameBudget"/>): limit how much work runs per tick. They are behavior,
/// not diagnostics, so they always work, whatever the switch says.</item>
/// </list>
/// </summary>
public static class Timing
{
	/// <summary>
	/// Master switch for profiling. A static readonly field (not const, which would make the compiler warn
	/// about unreachable code): the JIT treats it as a constant and removes the disabled branches.
	/// </summary>
	public static readonly bool Enabled = true;

	/// <summary>Worst main-thread cost of the mod in one tick since the current sync started.</summary>
	public static double WorstFrameMs { get; private set; }

	/// <summary>Start of a measured span; 0 (no clock read) when profiling is off.</summary>
	public static long Start() => Enabled ? Stopwatch.GetTimestamp() : 0;

	/// <summary>Milliseconds since <see cref="Start"/>; 0 when profiling is off.</summary>
	public static double Stop(long start) => Enabled ? Stopwatch.GetElapsedTime(start).TotalMilliseconds : 0;

	/// <summary>Records the mod's cost for this tick, measured from <paramref name="start"/>.</summary>
	public static void RecordFrame(long start)
	{
		if (!Enabled)
			return;
		double ms = Stop(start);
		if (ms > WorstFrameMs)
			WorstFrameMs = ms;
	}

	internal static void ResetWorstFrame() => WorstFrameMs = 0;
}

/// <summary>Limits work per tick: start it, then check <see cref="Spent"/>. Always active.</summary>
public readonly struct FrameBudget
{
	private readonly long start;
	private readonly double limitMs;

	private FrameBudget(double limitMs)
	{
		start = Stopwatch.GetTimestamp();
		this.limitMs = limitMs;
	}

	public static FrameBudget Start(double limitMs) => new(limitMs);

	public bool Spent => Stopwatch.GetElapsedTime(start).TotalMilliseconds >= limitMs;
}

/// <summary>Timings and byte counts for one sync, logged as one line when it ends. Main thread only.</summary>
public sealed class SyncProfile
{
	private readonly long start;
	private List<(string name, double at)> marks;
	private Dictionary<string, double> sums;
	private Dictionary<string, long> counts;

	public SyncProfile()
	{
		if (!Timing.Enabled)
			return;
		start = Timing.Start();
		marks = new List<(string, double)>();
		sums = new Dictionary<string, double>();
		counts = new Dictionary<string, long>();
		Timing.ResetWorstFrame();
	}

	/// <summary>Records the first time a phase is reached, in ms since the sync started.</summary>
	public void Mark(string name)
	{
		if (!Timing.Enabled)
			return;
		foreach (var m in marks)
			if (m.name == name)
				return;
		marks.Add((name, Timing.Stop(start)));
	}

	/// <summary>Adds time spent on some work (e.g. measured on the worker thread).</summary>
	public void AddMs(string name, double ms)
	{
		if (Timing.Enabled)
			sums[name] = sums.GetValueOrDefault(name) + ms;
	}

	/// <summary>Adds the time since <paramref name="spanStart"/> (from <see cref="Timing.Start"/>).</summary>
	public void AddSince(string name, long spanStart)
	{
		if (Timing.Enabled)
			AddMs(name, Timing.Stop(spanStart));
	}

	/// <summary>Adds to a counter. Names ending in "Bytes" are logged in KB.</summary>
	public void Count(string name, long n = 1)
	{
		if (Timing.Enabled)
			counts[name] = counts.GetValueOrDefault(name) + n;
	}

	/// <summary>Writes the profile to the mod log.</summary>
	public void Log(string who)
	{
		if (Timing.Enabled)
			AtlasTable.Instance?.Logger.Info(Report(who));
	}

	private string Report(string who)
	{
		var sb = new StringBuilder($"Atlas sync timing ({who}): total {Timing.Stop(start):F0} ms");
		sb.Append(" | phases:");
		foreach (var (name, at) in marks)
			sb.Append($" {name}@{at:F0}");
		if (sums.Count > 0) {
			sb.Append(" | work:");
			foreach (var (name, ms) in sums)
				sb.Append($" {name}={ms:F1}ms");
		}
		if (counts.Count > 0) {
			sb.Append(" | counts:");
			foreach (var (name, n) in counts)
				sb.Append(name.EndsWith("Bytes") ? $" {name}={n / 1024.0:F1}KB" : $" {name}={n}");
		}
		sb.Append($" | worst frame {Timing.WorstFrameMs:F1} ms");
		return sb.ToString();
	}
}
