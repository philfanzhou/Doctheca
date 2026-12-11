namespace Doctheca.Service.Audio;

/// <summary>Request-owned seekable storage with an unpredictable name, removed on every disposal path.</summary>
public class AudioScratchSpace
{
    // Buffer size of the scratch file.
    private const int FileBufferBytes = 81920;

    public virtual Stream Open() => new FileStream(Path.Combine(Path.GetTempPath(), "doctheca-audio-" + Guid.NewGuid().ToString("N")),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileBufferBytes,
        FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan);
}
