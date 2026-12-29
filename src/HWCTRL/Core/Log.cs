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
        catch (IOException) { }
    }

    public static void Write(string message, Exception? e = null)
    {
        if (_path is null) return;
        lock (Gate)
            try { File.AppendAllText(_path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{(e is null ? "" : " : " + e)}{Environment.NewLine}"); }
            catch (IOException) { }
    }
}
