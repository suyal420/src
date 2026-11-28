using System.Diagnostics;
using System.IO;
using Serilog;

namespace PharmaDocShare.Client.Services;

/// <summary>
/// Opens documents in their native Windows programs (e.g., Microsoft Word, Excel, Adobe Acrobat).
/// </summary>
public static class NativeAppLauncher
{
    /// <summary>
    /// Launches the document in the default associated Windows application.
    /// </summary>
    public static Process? OpenDocument(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Local file not found.", filePath);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = filePath,
                UseShellExecute = true // Uses Windows file association
            };

            var process = Process.Start(psi);
            Log.Information("Launched native application for {FilePath}", filePath);
            return process;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to launch native application for {FilePath}", filePath);
            throw;
        }
    }

    /// <summary>
    /// Gets a friendly emoji icon representing the document type.
    /// </summary>
    public static string GetFileIcon(string fileName)
    {
        string ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".docx" or ".doc"                      => "\uD83D\uDCDD", // 📝
            ".xlsx" or ".xls" or ".csv"            => "\uD83D\uDCCA", // 📊
            ".pdf"                                 => "\uD83D\uDCCB", // 📋
            ".pptx" or ".ppt"                      => "\uD83D\uDCFD", // 📽
            ".png" or ".jpg" or ".jpeg" or ".bmp"  => "\uD83D\uDDBC", // 🖼
            ".txt" or ".log" or ".md"              => "\uD83D\uDCC4", // 📄
            ".zip" or ".rar" or ".7z"              => "\uD83D\uDCE6", // 📦
            _                                      => "\uD83D\uDCC4"  // 📄
        };
    }
}
