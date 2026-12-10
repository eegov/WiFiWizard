using WifiWizard.Core.Profile;

namespace WifiWizard.Core.Tests;

public sealed class ConnectionModeStoreTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("WifiWizard-connection-mode-").FullName;
    private string StoredPath => Path.Combine(_directory, "connection-mode");

    [Fact]
    public void Missing_choice_defaults_to_manual_without_creating_a_file()
    {
        var store = new FileConnectionModeStore(Path.Combine(_directory, "missing", "connection-mode"));

        Assert.False(store.ReadAutoConnect());
        Assert.Empty(Directory.EnumerateFileSystemEntries(_directory));
    }

    [Fact]
    public void A_new_store_reads_the_last_saved_choice()
    {
        var first = new FileConnectionModeStore(StoredPath);
        first.SaveAutoConnect(true);

        var restarted = new FileConnectionModeStore(StoredPath);
        Assert.True(restarted.ReadAutoConnect());
        Assert.Equal("auto"u8.ToArray(), File.ReadAllBytes(StoredPath));

        restarted.SaveAutoConnect(false);

        Assert.False(new FileConnectionModeStore(StoredPath).ReadAutoConnect());
        Assert.Equal("manual"u8.ToArray(), File.ReadAllBytes(StoredPath));
        Assert.Single(Directory.EnumerateFiles(_directory));
    }

    [Fact]
    public void Replacing_the_choice_keeps_an_open_reader_on_the_previous_version()
    {
        var store = new FileConnectionModeStore(StoredPath);
        store.SaveAutoConnect(true);
        using var stream = new FileStream(StoredPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new StreamReader(stream);

        store.SaveAutoConnect(false);

        Assert.Equal("auto", reader.ReadToEnd());
        Assert.False(store.ReadAutoConnect());
    }

    [Theory]
    [InlineData("")]
    [InlineData("automatic")]
    [InlineData("manualextra")]
    public void Malformed_choice_is_reported_instead_of_switching_to_manual(string value)
    {
        File.WriteAllText(StoredPath, value);

        Assert.Throws<InvalidDataException>(() => new FileConnectionModeStore(StoredPath).ReadAutoConnect());
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
