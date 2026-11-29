using System.Windows.Media;
using AssetManager.Core.Caching;

namespace AssetManager.App.Services;

/// <summary>
/// Decoded thumbnails shared by the whole UI, keyed by content hash and limited in size. Before this,
/// every tile kept its own bitmap forever, so scrolling through a big library used more and more memory.
/// 600 thumbnails of at most 256x256 pixels is roughly 150 MB at the very most.
/// </summary>
public static class ThumbnailImageCache
{
    public static LruCache<string, ImageSource> Shared { get; } = new(600, StringComparer.OrdinalIgnoreCase);
}
