namespace WifiWizard.Core.Profile;

public interface IConnectionModeStore
{
    bool ReadAutoConnect();
    void SaveAutoConnect(bool enabled);
}

public sealed class FileConnectionModeStore(string path) : IConnectionModeStore
{
    private readonly string _path = Path.GetFullPath(path);

    public bool ReadAutoConnect()
    {
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            Span<byte> value = stackalloc byte["manual"u8.Length + 1];
            var size = stream.ReadAtLeast(value, value.Length, false);
            if (value[..size].SequenceEqual("auto"u8)) return true;
            if (value[..size].SequenceEqual("manual"u8)) return false;
            throw new InvalidDataException("Сохранённый режим подключения повреждён.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    public void SaveAutoConnect(bool enabled)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".connection-mode-{Guid.NewGuid():N}.tmp");
        var temporaryCreated = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporaryCreated = true;
                stream.Write(enabled ? "auto"u8 : "manual"u8);
                stream.Flush(flushToDisk: true);
            }
            try { File.Replace(temporary, _path, destinationBackupFileName: null); }
            catch (FileNotFoundException) { File.Move(temporary, _path); }
            temporaryCreated = false;
        }
        finally
        {
            if (temporaryCreated)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
