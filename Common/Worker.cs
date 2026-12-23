using System;
using System.Collections.Concurrent;
using System.Threading;

namespace AtlasTable.Common;

/// <summary>
/// One background thread for CPU-heavy work (compression, decoding), and a queue of results
/// that run on the main thread. Jobs run in FIFO order and their results are applied in the same
/// order, so a sequence of Run/Then calls behaves like a pipeline.
/// Jobs must never touch game state (Main.*, packets); only their returned Action may.
/// </summary>
public static class Worker
{
	private static BlockingCollection<Action> jobs;
	private static readonly ConcurrentQueue<(int gen, Action action)> results = new();
	private static Thread thread;
	private static volatile int generation;

	public static void Start()
	{
		if (thread != null)
			return;
		jobs = new BlockingCollection<Action>();
		thread = new Thread(Loop) { IsBackground = true, Name = "AtlasTable worker" };
		thread.Start();
	}

	public static void Stop()
	{
		jobs?.CompleteAdding();
		thread?.Join(2000);
		thread = null;
		jobs = null;
		results.Clear();
	}

	/// <summary>
	/// Drops all pending results (e.g. when leaving a world).
	/// Queued jobs still run, but their results are discarded.
	/// </summary>
	public static void Reset()
	{
		Interlocked.Increment(ref generation);
		results.Clear();
	}

	/// <summary>
	/// Runs <paramref name="work"/> on the worker; the Action it returns runs later on the main thread.
	/// </summary>
	public static void Run(Func<Action> work)
	{
		int gen = generation;
		if (jobs == null || jobs.IsAddingCompleted)
			return;
		jobs.Add(() => {
			Action result;
			try {
				result = work();
			}
			catch (Exception e) {
				AtlasTable.Instance?.Logger.Error("Worker job failed", e);
				result = null;
			}
			if (result != null)
				results.Enqueue((gen, result));
		});
	}

	/// <summary>Queues a main-thread action behind every job submitted so far.</summary>
	public static void Then(Action mainThreadAction) => Run(() => mainThreadAction);

	/// <summary>Applies finished results on the main thread, within a time budget.</summary>
	public static void Drain(double budgetMs)
	{
		var budget = FrameBudget.Start(budgetMs);
		while (results.TryDequeue(out var r)) {
			if (r.gen == generation) {
				try {
					r.action();
				}
				catch (Exception e) {
					AtlasTable.Instance?.Logger.Error("Worker result failed", e);
				}
			}
			if (budget.Spent)
				break;
		}
	}

	private static void Loop()
	{
		try {
			foreach (var job in jobs.GetConsumingEnumerable()) {
				// An exception escaping this thread would terminate the whole game or server process.
				try {
					job();
				}
				catch (Exception e) {
					AtlasTable.Instance?.Logger.Error("Atlas worker job failed", e);
				}
			}
		}
		catch (ObjectDisposedException) { }
		catch (InvalidOperationException) { }
	}
}
