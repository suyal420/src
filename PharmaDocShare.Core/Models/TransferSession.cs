namespace PharmaDocShare.Core.Models;

/// <summary>
/// Direction of a file transfer.
/// </summary>
public enum TransferDirection
{
    /// <summary>Client is uploading a file to the server.</summary>
    Upload = 0,

    /// <summary>Client is downloading a file from the server.</summary>
    Download = 1
}

/// <summary>
/// Status of a file transfer session.
/// </summary>
public enum TransferStatus
{
    /// <summary>Transfer has been created but data flow has not started.</summary>
    Pending = 0,

    /// <summary>Transfer is actively sending/receiving data.</summary>
    InProgress = 1,

    /// <summary>Transfer is temporarily paused.</summary>
    Paused = 2,

    /// <summary>Transfer completed successfully.</summary>
    Completed = 3,

    /// <summary>Transfer failed due to an error.</summary>
    Failed = 4,

    /// <summary>Transfer was cancelled by the user.</summary>
    Cancelled = 5
}

/// <summary>
/// Tracks the state of an in-progress file upload or download.
/// </summary>
public sealed class TransferSession
{
    /// <summary>Unique transfer session identifier.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>File being transferred.</summary>
    public int FileId { get; set; }

    /// <summary>User who initiated the transfer.</summary>
    public int UserId { get; set; }

    /// <summary>Whether this is an upload or download.</summary>
    public TransferDirection Direction { get; set; }

    /// <summary>Name of the file being transferred.</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>Total size of the file in bytes.</summary>
    public long TotalBytes { get; set; }

    /// <summary>Number of bytes transferred so far.</summary>
    public long TransferredBytes { get; set; }

    /// <summary>Size of each data chunk in bytes.</summary>
    public int ChunkSize { get; set; } = 65536; // 64 KB default

    /// <summary>Current status of the transfer.</summary>
    public TransferStatus Status { get; set; } = TransferStatus.Pending;

    /// <summary>UTC timestamp when the transfer was started.</summary>
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;

    /// <summary>UTC timestamp when the transfer completed (or failed/cancelled).</summary>
    public DateTime? CompletedAt { get; set; }

    /// <summary>Error message if the transfer failed.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>Calculates the progress percentage (0-100).</summary>
    public double ProgressPercent => TotalBytes > 0
        ? Math.Round((double)TransferredBytes / TotalBytes * 100, 2)
        : 0;
}
