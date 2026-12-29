using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Wino.Mail.Controls.Core;

namespace Wino.Mail.Controls.ContactPicture;

/// <summary>
/// PersonPicture that resolves a contact avatar with Local picture -> Gravatar -> Favicon -> Initials
/// priority. Bound identities (<see cref="IContactPicture"/>) are immutable; an
/// offscreen mail row reloads its thumbnail from cache when it comes back. Safe under aggressive ListView container recycling: recycling both
/// cancels the in-flight load and changes the identity key, and an async result
/// is applied only after re-validating that identity on the UI thread.
/// </summary>
public sealed partial class WinoContactPicture : PersonPicture
{
    // Named ContactPicture (not Contact) because PersonPicture already exposes a
    // Contact property of type Windows.ApplicationModel.Contacts.Contact.
    public static readonly DependencyProperty ContactPictureProperty = DependencyProperty.Register(
        nameof(ContactPicture),
        typeof(object),
        typeof(WinoContactPicture),
        new PropertyMetadata(null, static (d, e) => ((WinoContactPicture)d).OnContactChanged(e.NewValue)));

    public static readonly DependencyProperty IsGravatarEnabledProperty = DependencyProperty.Register(
        nameof(IsGravatarEnabled),
        typeof(bool),
        typeof(WinoContactPicture),
        new PropertyMetadata(true));

    public static readonly DependencyProperty IsFaviconEnabledProperty = DependencyProperty.Register(
        nameof(IsFaviconEnabled),
        typeof(bool),
        typeof(WinoContactPicture),
        new PropertyMetadata(true));

    // All of this state is read and mutated exclusively on the UI thread, which
    // is what makes the identity re-check in ApplyImage race-free without locks.
    private CancellationTokenSource? _loadCancellation;
    private string? _identityKey;
    private string? _appliedImageKey;
    private string? _normalizedAddress;
    private string? _localImagePath;
    private bool _inViewport;

    // Personal build: opt in on mail rows only. Other contact controls keep their normal lifetime.
    public static readonly DependencyProperty LoadOnlyInViewportProperty = DependencyProperty.Register(
        nameof(LoadOnlyInViewport),
        typeof(bool),
        typeof(WinoContactPicture),
        new PropertyMetadata(false));

    public bool LoadOnlyInViewport
    {
        get => (bool)GetValue(LoadOnlyInViewportProperty);
        set => SetValue(LoadOnlyInViewportProperty, value);
    }

    public WinoContactPicture()
    {
        DefaultStyleKey = typeof(PersonPicture);
        IsTabStop = false;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>
    /// The contact to display. Expected to implement <see cref="IContactPicture"/>;
    /// registered as object so no custom interface marshaling crosses the WinRT
    /// dependency property boundary.
    /// </summary>
    public object? ContactPicture
    {
        get => GetValue(ContactPictureProperty);
        set => SetValue(ContactPictureProperty, value);
    }

    /// <summary>
    /// Whether Gravatar lookup is attempted for the contact address. Read once
    /// when a load starts; runtime changes do not retrigger resolution.
    /// </summary>
    public bool IsGravatarEnabled
    {
        get => (bool)GetValue(IsGravatarEnabledProperty);
        set => SetValue(IsGravatarEnabledProperty, value);
    }

    /// <summary>
    /// Whether favicon lookup is attempted for the address domain. Read once
    /// when a load starts; runtime changes do not retrigger resolution.
    /// </summary>
    public bool IsFaviconEnabled
    {
        get => (bool)GetValue(IsFaviconEnabledProperty);
        set => SetValue(IsFaviconEnabledProperty, value);
    }

    private void OnContactChanged(object? newValue)
    {
        var contact = newValue as IContactPicture;
        var name = contact?.Name?.Trim() ?? string.Empty;
        var address = contact?.Address?.Trim().ToLowerInvariant() ?? string.Empty;
        var localImagePath = contact?.LocalImagePath;

        var contactKey = address.Length > 0
            ? "addr:" + address
            : name.Length > 0 ? "name:" + name : null;
        var newKey = contactKey is null
            ? null
            : localImagePath is null ? contactKey : $"{contactKey}|image:{localImagePath}";

        // Same identity re-bound (e.g. container reused for the same item after a
        // projection rebuild): keep whatever is already applied, no work at all.
        if (string.Equals(newKey, _identityKey, StringComparison.Ordinal)) return;

        CancelPendingLoad();
        _identityKey = newKey;
        _appliedImageKey = null;
        _normalizedAddress = address.Length > 0 ? address : null;
        _localImagePath = string.IsNullOrWhiteSpace(localImagePath) ? null : localImagePath;

        ProfilePicture = null;

        if (newKey is null)
        {
            Initials = string.Empty;
            Background = new SolidColorBrush(Colors.Transparent);
            return;
        }

        // Initials placeholder is applied synchronously so a freshly recycled row
        // is never blank. The generated background belongs to initials mode only.
        ShowInitials(name, address);

        if (IsLoaded)
            LoadVisiblePicture();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (LoadOnlyInViewport)
            EffectiveViewportChanged += OnViewportChanged;
        else
            LoadVisiblePicture();
    }

    private void OnViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
    {
        var view = args.EffectiveViewport;
        var visible = view.Right > 0 && view.Bottom > 0 && view.Left < ActualWidth && view.Top < ActualHeight;
        if (visible == _inViewport)
            return;

        _inViewport = visible;
        if (visible)
            LoadVisiblePicture();
        else
            ReleasePicture();
    }

    private void LoadVisiblePicture()
    {
        if (LoadOnlyInViewport && !_inViewport)
            return;

        if (_identityKey is not null &&
            !string.Equals(_appliedImageKey, _identityKey, StringComparison.Ordinal) &&
            _loadCancellation is null &&
            (_localImagePath is not null ||
             (_normalizedAddress is not null && (IsGravatarEnabled || IsFaviconEnabled))))
        {
            StartLoad();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (LoadOnlyInViewport)
        {
            EffectiveViewportChanged -= OnViewportChanged;
            _inViewport = false;
            ReleasePicture();
        }
        else
        {
            CancelPendingLoad();
        }
    }

    private void ReleasePicture()
    {
        CancelPendingLoad();
        if (_appliedImageKey is null)
            return;

        ProfilePicture = null;
        _appliedImageKey = null;
        if (ContactPicture is IContactPicture contact)
            ShowInitials(contact.Name?.Trim() ?? string.Empty, _normalizedAddress ?? string.Empty);
    }

    private void ShowInitials(string name, string address)
    {
        Initials = ContactVisual.GetInitials(name, address);
        Background = new SolidColorBrush(ContactVisual.GetBackgroundColor(name.Length > 0 ? name : address));
        Foreground = new SolidColorBrush(Colors.White);
    }

    private void CancelPendingLoad()
    {
        if (_loadCancellation is null) return;

        _loadCancellation.Cancel();
        _loadCancellation.Dispose();
        _loadCancellation = null;
    }

    private void StartLoad()
    {
        var request = new LoadRequest(
            _identityKey!,
            _normalizedAddress,
            _localImagePath,
            IsGravatarEnabled,
            IsFaviconEnabled,
            GetDecodePixelSize());

        _loadCancellation = new CancellationTokenSource();
        _ = LoadAsync(request, _loadCancellation.Token);
    }

    private uint GetDecodePixelSize()
    {
        var rasterizationScale = Math.Max(1d, XamlRoot?.RasterizationScale ?? 1d);
        var previousTarget = (uint)Math.Ceiling(ContactThumbnailLoader.AvatarPixelSize * rasterizationScale);

        // ActualWidth/Height can be stale from a recycled row. List rows declare only
        // Width on a circular avatar, so use it for their auto Height.
        var declaredWidth = GetPositiveFinite(Width);
        var declaredHeight = GetPositiveFinite(Height);
        if (LoadOnlyInViewport &&
            declaredWidth is not null &&
            (double.IsNaN(Height) || ReadLocalValue(HeightProperty) == DependencyProperty.UnsetValue))
        {
            declaredHeight = declaredWidth;
        }

        if (declaredWidth is null || declaredHeight is null)
            return previousTarget;

        var desired = Math.Min(Math.Max(declaredWidth.Value, declaredHeight.Value), ContactThumbnailLoader.AvatarPixelSize);
        return Math.Min((uint)Math.Ceiling(desired * rasterizationScale), previousTarget);
    }

    private static double? GetPositiveFinite(double value)
        => double.IsFinite(value) && value > 0d ? value : null;

    private async Task LoadAsync(LoadRequest request, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var imagePath = request.LocalImagePath;

            if (imagePath is null || !File.Exists(imagePath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                imagePath = request.Address is null
                    ? null
                    : await ContactThumbnailLoader.ResolveAsync(
                        request.Address,
                        request.IsGravatarEnabled,
                        request.IsFaviconEnabled,
                        cancellationToken).ConfigureAwait(false);
            }

            // Null means no Gravatar and no favicon: the initials placeholder is final.
            if (imagePath is null) return;

            cancellationToken.ThrowIfCancellationRequested();
            var bytes = await File.ReadAllBytesAsync(imagePath, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var bitmap = await DecodeAsync(bytes, request.DecodePixelSize).ConfigureAwait(false);

            // ApplyImageAsync owns the bitmap once enqueued; dispose only if dispatch is abandoned.
            var enqueued = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                enqueued = DispatcherQueue.TryEnqueue(() => _ = ApplyImageAsync(request, bitmap, cancellationToken));
            }
            finally
            {
                if (!enqueued)
                    bitmap.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the container recycles or unloads mid-load.
        }
        catch
        {
            // Any IO/decode failure leaves the initials placeholder in place.
        }
    }

    private static async Task<SoftwareBitmap> DecodeAsync(byte[] bytes, uint targetSize)
    {
        using var stream = new MemoryStream(bytes);
        var decoder = await BitmapDecoder.CreateAsync(stream.AsRandomAccessStream());

        var width = decoder.OrientedPixelWidth;
        var height = decoder.OrientedPixelHeight;
        var transform = new BitmapTransform { InterpolationMode = BitmapInterpolationMode.Fant };
        var shortSide = Math.Min(width, height);
        if (shortSide > targetSize && shortSide > 0)
        {
            var scale = (double)targetSize / shortSide;
            transform.ScaledWidth = Math.Max(1u, (uint)Math.Round(width * scale));
            transform.ScaledHeight = Math.Max(1u, (uint)Math.Round(height * scale));
        }

        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
    }

    private async Task ApplyImageAsync(LoadRequest request, SoftwareBitmap bitmap, CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested ||
                !string.Equals(request.IdentityKey, _identityKey, StringComparison.Ordinal))
            {
                bitmap.Dispose();
                return;
            }

            // The initials stay until the picture is fully decoded and uploaded, so the circle never shows empty.
            // The bitmap is not disposed here: the image source may still read it after SetBitmapAsync returns.
            var source = new SoftwareBitmapSource();
            await source.SetBitmapAsync(bitmap);

            // Both guards run on the UI thread, the only thread mutating this state:
            // a stale chain from a recycled identity fails one of the two checks.
            if (cancellationToken.IsCancellationRequested) return;
            if (!string.Equals(request.IdentityKey, _identityKey, StringComparison.Ordinal)) return;

            ShowPicture(source);
            _appliedImageKey = request.IdentityKey;
        }
        catch
        {
            // Undecodable cache payload; initials placeholder remains.
        }
    }

    private void ShowPicture(ImageSource source)
    {
        Initials = string.Empty;
        Background = new SolidColorBrush(Colors.Transparent);
        ProfilePicture = source;
    }

    /// <summary>
    /// Everything the async load chain needs, snapshotted on the UI thread at
    /// load start — dependency properties are never read off-thread.
    /// </summary>
    private sealed record LoadRequest(
        string IdentityKey,
        string? Address,
        string? LocalImagePath,
        bool IsGravatarEnabled,
        bool IsFaviconEnabled,
        uint DecodePixelSize);
}
