using System.ComponentModel;

namespace UnderTheSkin;

/// <summary>Why a cut-out couldn't be made. The app window has the wording for each code.</summary>
internal sealed class CutException(string code, string? detail = null) : Exception($"{code} {detail}".Trim())
{
    /// <summary>memory, unreadable, missing, blocked, download, disk, video (its frames couldn't be read) or failed.</summary>
    public string Code { get; } = code;
    public string? Detail { get; } = detail;
}

/// <summary>Turns exceptions into a sentence for the user. The technical text belongs in the log.</summary>
internal static class Problems
{
    public static bool IsDiskFull(Exception ex) => ex is IOException && (ex.HResult & 0xFFFF) is 0x70 or 0x27;

    public static string Explain(Exception ex) => ex switch
    {
        NotSupportedException => ex.Message, // thrown by this app, already worded for the user
        _ when IsDiskFull(ex) => "The disk is full. Free up some space and try again.",
        FileNotFoundException or DirectoryNotFoundException => "The file is no longer there.",
        UnauthorizedAccessException => "Windows didn't allow access to it.",
        IOException when (ex.HResult & 0xFFFF) is 0x20 or 0x21 => "Another program is using it. Close that program and try again.",
        IOException => "It couldn't be read or copied. Try again.",
        ArgumentException or OutOfMemoryException => "The file is damaged or isn't a picture.", // how GDI+ reports both
        Win32Exception => "Windows couldn't open it.",
        _ => "Something unexpected went wrong. Try again.",
    };
}
