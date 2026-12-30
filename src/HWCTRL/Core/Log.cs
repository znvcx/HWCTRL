namespace HwCtrl.Core;

public static class Log
{
    static readonly object Gate = new();
    static string? _path;

    public static void Init(string directory)
    {
        System.IO.Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "hwctrl.log");
        try { if (File.Exists(_path) && new FileInfo(_path).Length > 1_000_000) File.Move(_path, _path + ".1", true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static void Write(string message, Exception? e = null)
    {
        if (_path is null) return;
        var detail = e is null ? "" : $" : {e.GetType().Name} (0x{e.HResult:X8})";
        lock (Gate)
            try { File.AppendAllText(_path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{detail}{Environment.NewLine}"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
