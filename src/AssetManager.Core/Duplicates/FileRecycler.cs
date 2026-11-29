using Microsoft.VisualBasic.FileIO;

namespace AssetManager.Core.Duplicates;

/// <summary>Sends a file to the Recycle Bin. An interface so tests don't touch the real bin.</summary>
public interface IFileRecycler
{
    void Recycle(string path);
}

public sealed class WindowsRecycleBin : IFileRecycler
{
    public void Recycle(string path) =>
        FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
}
