using MusicForge.UI.Services;
using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MusicForge.UI.MainWindow;

/// <summary>
/// Right-side artwork pane for the Media tab. Follows the currently playing
/// track (PlaybackService) - independent of which view (tree/library/
/// playlist) is showing. Toggled from the Artwork ribbon menu.
/// </summary>
public sealed class ArtworkPanelControl : UserControl
{
    private static readonly Color PanelDark = Color.FromArgb(32, 32, 32);
    private static readonly Color DimText = Color.FromArgb(140, 140, 140);

    private readonly PictureBox _artwork = new();
    private readonly Label _label = new();
    private readonly Label _titleLabel = new();
    private MemoryStream? _imageStream; // must stay alive - GDI+ reads lazily

    public ArtworkPanelControl()
    {
        Dock = DockStyle.Right;
        Width = 220;
        BackColor = PanelDark;
        Visible = false;

        _artwork.Dock = DockStyle.Fill;
        _artwork.SizeMode = PictureBoxSizeMode.Zoom;
        _artwork.BackColor = Color.FromArgb(20, 20, 20);

        _label.Dock = DockStyle.Bottom;
        _label.Height = 40;
        _label.TextAlign = ContentAlignment.TopCenter;
        _label.ForeColor = DimText;
        _label.Text = "No track playing";

        _titleLabel.Dock = DockStyle.Top;
        _titleLabel.Height = 20;
        _titleLabel.TextAlign = ContentAlignment.MiddleCenter;
        _titleLabel.ForeColor = Color.FromArgb(212, 212, 212);
        _titleLabel.Font = new Font("Segoe UI", 8F, FontStyle.Bold);
        _titleLabel.Text = "ARTWORK";

        Controls.Add(_artwork);
        Controls.Add(_label);
        Controls.Add(_titleLabel);

        // Refresh when the track changes (or stops) while the pane is visible
        var playback = PlaybackService.Instance;
        playback.TrackChanged += (s, e) => { if (Visible) RefreshArtwork(); };
        playback.PlaybackStopped += (s, e) => { if (Visible) RefreshArtwork(); };
    }

    /// <summary>Shows the pane and loads artwork for the current track.</summary>
    public void ShowPanel()
    {
        Visible = true;
        RefreshArtwork();
    }

    /// <summary>Hides the pane.</summary>
    public void HidePanel() => Visible = false;

    /// <summary>Loads artwork for the currently playing track or station.</summary>
    public void RefreshArtwork()
    {
        var playback = PlaybackService.Instance;
        if (playback.IsStationPlaying)
        {
            _label.Text = playback.CurrentTrackName;
            LoadStationLogo(playback.CurrentStationLogoUrl);
            return;
        }

        string? path = playback.CurrentTrackPath;
        if (path is null)
        {
            _artwork.Image = null;
            _label.Text = "No track playing";
            return;
        }

        _label.Text = Path.GetFileName(path);
        try
        {
            using var file = TagLib.File.Create(path);
            var pic = file.Tag.Pictures.FirstOrDefault();
            if (pic?.Data?.Data is { Length: > 0 } bytes)
            {
                // GDI+ requires the stream to outlive the Image - keep it in a field
                _imageStream?.Dispose();
                _imageStream = new MemoryStream(bytes);
                _artwork.Image?.Dispose();
                _artwork.Image = Image.FromStream(_imageStream);
                return;
            }
        }
        catch { }
        _artwork.Image = null;
        _imageStream?.Dispose();
        _imageStream = null;
        _label.Text = "No embedded artwork";
    }

    /// <summary>Downloads and shows the station logo (radio-browser favicon) asynchronously.</summary>
    private async void LoadStationLogo(string? logoUrl)
    {
        _artwork.Image = null;
        _imageStream?.Dispose();
        _imageStream = null;
        if (logoUrl is not { Length: > 0 })
        {
            _label.Text = "No station logo";
            return;
        }
        _label.Text = "Loading station logo...";
        try
        {
            var bytes = await StationLogoCache.GetAsync(logoUrl);
            // Station may have changed while the download was in flight.
            if (bytes is null || PlaybackService.Instance.CurrentStationLogoUrl != logoUrl)
            {
                if (PlaybackService.Instance.IsStationPlaying)
                    _label.Text = PlaybackService.Instance.CurrentTrackName;
                return;
            }
            _imageStream = new MemoryStream(bytes);
            _artwork.Image = Image.FromStream(_imageStream);
            _label.Text = PlaybackService.Instance.CurrentTrackName;
        }
        catch
        {
            _artwork.Image = null;
            _label.Text = "No station logo";
        }
    }
}

/// <summary>Session cache for station logo downloads (radio-browser favicons).</summary>
internal static class StationLogoCache
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly ConcurrentDictionary<string, byte[]?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<byte[]?> GetAsync(string url)
    {
        if (Cache.TryGetValue(url, out var cached)) return cached;
        byte[]? data = null;
        try
        {
            data = await Http.GetByteArrayAsync(url);
            if (data.Length > 512 * 1024) data = null; // sanity cap - these are favicons
        }
        catch { }
        Cache[url] = data;
        return data;
    }
}
