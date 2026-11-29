using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AssetManager.App.Services;
using AssetManager.Core.Diagnostics;
using AssetManager.Core.Licensing;
using AssetManager.Core.Models;
using AssetManager.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AssetManager.App.ViewModels;

/// <summary>One tile in the grid. The thumbnail loads lazily, so only tiles that scroll into view cost anything.</summary>
public sealed partial class AssetItemViewModel : ObservableObject
{
    private readonly Asset _asset;
    private readonly AssetLibrary _library;
    private readonly Action _onFlagsChanged;
    private bool _loadingThumbnail;
    private bool _thumbnailFailed;
    private LicenseResolution? _license;
    private bool _licenseResolved;

    public AssetItemViewModel(Asset asset, AssetLibrary library, Action onFlagsChanged)
    {
        _asset = asset;
        _library = library;
        _onFlagsChanged = onFlagsChanged;
        _isFavorite = asset.IsFavorite; // fields, so no change callbacks fire during setup
        _isOwn = asset.IsOwn;
    }

    public Asset Asset => _asset;
    public string FileName => _asset.FileName;
    public string RelativePath => _asset.RelativePath;
    public string? FullPath => _library.GetFullPath(_asset);
    public string Extension => _asset.Extension.TrimStart('.').ToUpperInvariant();

    [ObservableProperty] private bool _isFavorite;
    [ObservableProperty] private bool _isOwn;

    partial void OnIsOwnChanged(bool value) => InvalidateLicense();

    [RelayCommand]
    private async Task ToggleFavoriteAsync()
    {
        var value = !IsFavorite;
        await _library.SetFavoriteAsync(new[] { _asset.Id }, value);
        IsFavorite = value;
        _onFlagsChanged();
    }

    // ---- license badge (resolved lazily, so off-screen tiles cost nothing) ----

    private LicenseResolution? License
    {
        get
        {
            if (!_licenseResolved)
            {
                _license = IsOwn ? null : _library.ResolveLicense(_asset);
                _licenseResolved = true;
            }
            return _license;
        }
    }

    public string? LicenseBadgeText => License?.Info.ShortName;
    public string LicenseRiskKey => License?.Info.Risk.ToString() ?? "None";
    public string? LicenseTooltip => License is { } l ? $"{l.Info.Name}: {l.Info.Summary}" : null;

    /// <summary>Call after licenses changed so visible tiles re-read their badge.</summary>
    public void InvalidateLicense()
    {
        _licenseResolved = false;
        OnPropertyChanged(nameof(LicenseBadgeText));
        OnPropertyChanged(nameof(LicenseRiskKey));
        OnPropertyChanged(nameof(LicenseTooltip));
    }

    // ---- details ----

    public string Details
    {
        get
        {
            var parts = new List<string>();
            if (_asset.Width > 0 && _asset.Height > 0)
                parts.Add($"{_asset.Width}×{_asset.Height}");
            parts.Add(ByteFormat.Format(_asset.SizeBytes));
            return string.Join(" · ", parts);
        }
    }

    // ---- thumbnail ----
    // The decoded image lives in the shared, size-limited cache (not in this object). A tile that scrolled
    // out of view lets go of its image, and scrolling back reloads it from the thumbnail file if it was evicted.

    // Width == 0 is the "could not be decoded" marker set by the thumbnail pass.
    private string? ThumbnailKey =>
        _asset.Type == AssetType.Texture && _asset.ContentHash is not null && _asset.Width != 0
            ? _asset.ContentHash
            : null;

    public bool HasThumbnail => ThumbnailKey is { } key && ThumbnailImageCache.Shared.Contains(key);

    /// <summary>Bound by the Image control; reading it starts loading in the background when needed.</summary>
    public ImageSource? Thumbnail
    {
        get
        {
            var key = ThumbnailKey;
            if (key is null) return null;
            if (ThumbnailImageCache.Shared.TryGet(key, out var image)) return image;

            if (!_loadingThumbnail && !_thumbnailFailed)
            {
                _loadingThumbnail = true;
                _ = LoadThumbnailAsync(key);
            }
            return null;
        }
    }

    private async Task LoadThumbnailAsync(string key)
    {
        try
        {
            var asset = _asset;
            var library = _library;
            var image = await Task.Run(() =>
            {
                var path = library.GetThumbnailPath(asset);
                return path is null ? null : LoadBitmap(path);
            });

            if (image is null)
            {
                _thumbnailFailed = true; // no thumbnail file (yet); a refreshed list will try again
                return;
            }

            ThumbnailImageCache.Shared.Set(key, image);
            OnPropertyChanged(nameof(Thumbnail));
            OnPropertyChanged(nameof(HasThumbnail));
        }
        catch (Exception ex)
        {
            _thumbnailFailed = true;
            AppLog.Warn($"Could not load the thumbnail of {_asset.RelativePath}", ex);
        }
        finally
        {
            _loadingThumbnail = false;
        }
    }

    private static BitmapImage LoadBitmap(string path)
    {
        using var stream = File.OpenRead(path);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad; // read fully now so the file isn't kept open
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze(); // frozen images can be created off the UI thread
        return bitmap;
    }
}
