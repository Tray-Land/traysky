using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using Traysky.Services;
using Traysky.ViewModels.Items;

namespace Traysky.Controls;

/// <summary>
/// Renders a post's embed: an image grid, a video thumbnail, a link card, or a quoted post.
/// A still image opens full size in the popup itself, and a video plays inline in the popup's
/// video overlay; a link card opens in the browser and a quote opens its post's thread page. The
/// hosting card supplies the post URL as a fallback for media that has no URL of its own.
/// </summary>
public sealed partial class EmbedPresenter : UserControl
{
    public static readonly DependencyProperty EmbedProperty = DependencyProperty.Register(
        nameof(Embed), typeof(EmbedItem), typeof(EmbedPresenter), new PropertyMetadata(null));

    /// <summary>Where a click on media goes when the media itself has no link (video, image → the post).</summary>
    public static readonly DependencyProperty FallbackUrlProperty = DependencyProperty.Register(
        nameof(FallbackUrl), typeof(string), typeof(EmbedPresenter), new PropertyMetadata(null));

    /// <summary>
    /// Set for a card in the contained profile window: the popup's image and video overlays
    /// belong to the tray popup, so an image opens in the browser and a video in its own
    /// pop-out window instead.
    /// </summary>
    public static readonly DependencyProperty IsContainedProperty = DependencyProperty.Register(
        nameof(IsContained), typeof(bool), typeof(EmbedPresenter), new PropertyMetadata(false));

    public bool IsContained
    {
        get => (bool)GetValue(IsContainedProperty);
        set => SetValue(IsContainedProperty, value);
    }

    public EmbedPresenter()
    {
        InitializeComponent();
    }

    public EmbedItem? Embed
    {
        get => (EmbedItem?)GetValue(EmbedProperty);
        set => SetValue(EmbedProperty, value);
    }

    public string? FallbackUrl
    {
        get => (string?)GetValue(FallbackUrlProperty);
        set => SetValue(FallbackUrlProperty, value);
    }

    public string AtHandle(string? handle) => string.IsNullOrEmpty(handle) ? string.Empty : "@" + handle;

    private void Images_ImageTapped(object? sender, int index)
    {
        if (sender is not EmbedImageGrid { Images: { } images } grid || index < 0 || index >= images.Count)
        {
            LogService.Warn("Images", "Thumbnail tap did not match an image");
            return;
        }

        // A video plays inline in the popup's overlay; fall back to the browser only if the
        // view somehow has no playlist (older cached data, unexpected embed shape).
        if (grid.IsVideo && Embed is { IsVideo: true } video)
        {
            if (video.VideoPlaylistUri is null)
                _ = RichTextBuilder.OpenAsync(FallbackUrl);
            else if (IsContained)
                VideoViewerService.PopOut(new VideoViewerRequest(video.VideoPlaylistUri, video.VideoThumbnail, video.VideoAspectRatio));
            else
                VideoViewerService.Show(video.VideoPlaylistUri, video.VideoThumbnail, video.VideoAspectRatio);
            return;
        }

        if (IsContained)
            _ = RichTextBuilder.OpenAsync(images[index].FullSize.ToString());
        else
            ImageViewerService.Show(images, index);
    }

    private void Video_PopOutRequested(object? sender, EventArgs e)
    {
        if (Embed?.VideoPlaylistUri is { } playlist)
            VideoViewerService.PopOut(new VideoViewerRequest(playlist, Embed.VideoThumbnail, Embed.VideoAspectRatio));
        else
            _ = RichTextBuilder.OpenAsync(FallbackUrl);
    }

    private void External_Tapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
        _ = RichTextBuilder.OpenAsync(Embed?.ExternalUri?.ToString());
    }

    private void Quote_Tapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;

        // The quoted post opens as a thread page in the popup. A contained card (the profile
        // window) never navigates the popup, so it - and a quote with no AT URI to load by -
        // opens the post in the browser instead.
        if (!IsContained && Embed?.QuoteAtUri is { } atUri)
            Pages.PostPage.Open(atUri);
        else
            _ = RichTextBuilder.OpenAsync(Embed?.QuoteWebUrl);
    }
}
