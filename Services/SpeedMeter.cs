namespace MiniDl.Services;

// Average transfer speed over a sliding window (or since the transfer started,
// if that's more recent). Written by the download worker, read by status requests.
public class SpeedMeter(TimeProvider? timeProvider = null) {
	private static readonly TimeSpan _window = TimeSpan.FromSeconds(10);
	// Chunks arrive far more often than we need samples; this bounds the queue.
	private static readonly TimeSpan _sampleInterval = TimeSpan.FromMilliseconds(250);
	// Below this the average is too noisy to be worth reporting.
	private static readonly TimeSpan _minElapsed = TimeSpan.FromSeconds(1);

	private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
	private readonly long _origin = (timeProvider ?? TimeProvider.System).GetTimestamp();
	private readonly Lock _lock = new();
	private readonly Queue<(TimeSpan Time, long Bytes)> _samples = new();
	private TimeSpan _lastSampleTime;
	private (TimeSpan Time, long Bytes) _latest;

	// Reports the current size of the file. A report without forward progress means
	// a transfer is (re)starting, so measuring begins anew from there. That keeps
	// bytes already on disk and time spent connecting out of the average.
	public void Report(long bytes) {
		lock (_lock) {
			var now = _time.GetElapsedTime(_origin);
			if (_samples.Count > 0 && bytes <= _latest.Bytes) _samples.Clear();

			_latest = (now, bytes);
			if (_samples.Count == 0 || now - _lastSampleTime >= _sampleInterval) {
				_samples.Enqueue(_latest);
				_lastSampleTime = now;
				Prune(now - _window);
			}
		}
	}

	// Bytes per second, or null if there isn't enough data yet.
	public long? GetBytesPerSecond() {
		lock (_lock) {
			if (_samples.Count == 0) return null;

			var now = _time.GetElapsedTime(_origin);
			var windowStart = now - _window;
			if (_latest.Time <= windowStart) return 0; // stalled

			Prune(windowStart);
			var (time, bytes) = _samples.Peek();
			var elapsed = now - (time > windowStart ? time : windowStart);
			return elapsed < _minElapsed ? null : (long)((_latest.Bytes - bytes) / elapsed.TotalSeconds);
		}
	}

	// Drops samples that precede the window, except the newest of them: it holds
	// the byte count as of the start of the window.
	private void Prune(TimeSpan windowStart) {
		while (_samples.Count > 1 && _samples.ElementAt(1).Time <= windowStart) _samples.Dequeue();
	}
}
