using System.Text.Json.Serialization;

namespace MiniDl.Services;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DownloadStatus {
	NotStarted,
	Downloading,
	Retrying,
	Completed,
	Failed,
	Paused
}

public class DownloadJob(string url, string destinationPath) {
	public readonly string Url = url;
	public string FileName => Path.GetFileName(DestinationPath);
	public readonly string DestinationPath = destinationPath;

	public string PartPath => DestinationPath + ".part";

	public long BytesDownloaded;
	public long? TotalBytes;

	// True while the worker is sleeping between retry attempts. The download is
	// still in progress, but BytesDownloaded won't advance until the next cycle.
	public bool IsWaiting;

	public readonly SpeedMeter Speed = new();

	// Snapshot of the job while its worker is running.
	public JobStatus GetRunningStatus() => IsWaiting
		? new(Url, FileName, DestinationPath, BytesDownloaded, TotalBytes, DownloadStatus.Retrying)
		: new(Url, FileName, DestinationPath, BytesDownloaded, TotalBytes, DownloadStatus.Downloading, BytesPerSecond: Speed.GetBytesPerSecond());
}

// Snapshot of a job's externally observable state, returned by the status API.
// BytesPerSecond is only set while downloading, once there is enough data.
public record JobStatus(
	string Url,
	string FileName,
	string DestinationPath,
	long BytesDownloaded,
	long? TotalBytes,
	DownloadStatus Status,
	string? Error = null,
	long? BytesPerSecond = null);
