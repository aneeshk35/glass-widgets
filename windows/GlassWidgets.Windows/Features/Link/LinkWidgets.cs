using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GlassLink;

namespace GlassWidgets.Windows;

internal sealed class LinkGroup : IFeatureGroup
{
    public IEnumerable<Feature> Features { get; } =
    [
        Feature.Of("clipboard", s => new LinkStore(s, "clipboard"), s => new ClipboardWidget(s)),
        Feature.Of("dropShelf", s => new LinkStore(s, "dropShelf"), s => new DropShelfWidget(s)),
        Feature.Of("peerStatus", s => new LinkStore(s, "peerStatus"), s => new PeerStatusWidget(s)),
    ];
}

/// <summary>Passes on changes from the link to other computers.</summary>
internal sealed class LinkStore : WidgetStore
{
    public LinkStore(bool sample, string kind) : base(sample, kind)
    {
        if (!sample && App.Link is { } link) link.Changed += () => { if (!_queued) { _queued = true; AppHost.Post(() => { _queued = false; Publish(() => { }); }); } };
    }

    private volatile bool _queued;
    public LinkService? Link => IsSample ? null : App.Link;
    public override TimeSpan Interval => Never;

    public PairedDevice? Preferred => Link?.Devices is { Count: > 0 } all ? all.FirstOrDefault(d => Link.IsOnline(d.Id)) ?? all[0] : null;

    public override Glance Glance(DateTime now)
    {
        var icon = new Art.Icon(Icons.Of(Kinds[0]));
        if (IsSample) return Kinds[0] == "peerStatus" ? new("34", "MacBook Pro", "%", new Art.Ring(0.34)) : new("", Kinds[0] == "clipboard" ? "Send clipboard" : "Drop files here", Art: icon);
        if (Preferred is not { } d) return new("", "Pair a computer", Art: icon);
        if (!Link!.IsOnline(d.Id)) return new("", $"{d.Name} is offline", Art: icon);
        if (Kinds[0] == "peerStatus" && Link.StatusOf(d.Id) is { } s) return new($"{Math.Round(s.Cpu * 100)}", d.Name, "%", new Art.Ring(s.Cpu));
        return new("", d.Name, Art: icon);
    }
}

/// <summary>The three link widgets keep one tree of elements and change it in place.</summary>
internal abstract class LinkView(LinkStore store) : FeatureView<LinkStore>(store)
{
    private UIElement? _content;
    protected LinkService Link => Store.Link!;
    protected PairedDevice? PreferredDevice() => Store.Preferred;
    protected abstract UIElement BuildContent();
    protected abstract void Refresh();
    protected abstract UIElement Sample();

    protected override UIElement Build()
    {
        if (Store.IsSample || Store.Link == null) return _content ??= Sample();
        _content ??= BuildContent();
        Refresh();
        return _content;
    }

    protected static StackPanel Header(string title, string glyph)
    {
        var icon = Ui.Text(glyph, 10, Ui.Secondary, FontWeights.Normal, Icons.Family);
        icon.VerticalAlignment = VerticalAlignment.Center;
        return W.Line(6, icon, Ui.Label(title));
    }

    protected static UIElement PairPrompt(string text) =>
        W.Stack(8, Ui.Hint(text), W.Chip("Pair a device", () => App.ShowDevices(), prominent: true));
}

/// <summary>Send this PC's clipboard to the other computer; show what it sent, ready to copy.</summary>
internal sealed class ClipboardWidget(LinkStore store) : LinkView(store)
{
    private readonly StackPanel _chips = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly ContentControl _body = new();
    private readonly TextBlock _sendLabel = Ui.Text("Send clipboard", 10.5, Ui.Primary);
    private readonly TextBlock _sendIcon = Ui.Text("", 20, Ui.Primary, FontWeights.Normal, new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"));
    private string? _copiedId;
    private string _shown = "";
    private ClipItem? _shownClip;
    // The received image's thumbnail, decoded once per clip. Refresh runs on every status message.
    private ClipItem? _thumbClip;
    private BitmapSource? _thumb;

    // Received images come from another machine: refuse dimensions that would decode to gigabytes.
    private const int MaxImageSide = 16384;
    private const long MaxImagePixels = 64L * 1024 * 1024;

    protected override UIElement Sample() => W.Frame(W.Header("clipboard", W.Quiet("MacBook Pro")),
        W.Columns(12, Box(W.Stack(6, Icons.Make("upload", 20), W.Quiet("Send clipboard"))), new Border { Background = Ui.Chip, CornerRadius = new CornerRadius(14), Padding = new Thickness(10),
            Child = W.Stack(8, W.Wrapped("The address is 12 Harbor Street, second floor.", 12), W.Quiet("From MacBook Pro")) }), 10);

    private static Grid Box(StackPanel inside)
    {
        inside.VerticalAlignment = VerticalAlignment.Center;
        inside.HorizontalAlignment = HorizontalAlignment.Center;
        return Ui.DashedBox(inside);
    }

    protected override UIElement BuildContent()
    {
        var root = new DockPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(_chips, Dock.Right);
        header.Children.Add(_chips);
        header.Children.Add(Header("Clipboard bridge", ""));
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(_body);
        return root;
    }

    protected override void Refresh()
    {
        // Link changes arrive every few seconds; rebuild only when something on screen changes, so a
        // rebuild doesn't drop a press in progress or redo the thumbnail.
        var devices = Link.Devices;
        var received = Link.Clips.FirstOrDefault(c => c.Incoming);
        var signature = string.Join(",", devices.Take(2).Select(d => $"{d.Id}:{d.Name}:{Link.IsOnline(d.Id)}")) +
                        $"|{devices.Count}|{Link.AnyOnline}|{_copiedId}|{(received != null ? Ui.Ago(received.At) : "")}";
        if (signature == _shown && ReferenceEquals(received, _shownClip)) return;
        _shown = signature;
        _shownClip = received;

        _chips.Children.Clear();
        foreach (var d in devices.Take(2)) _chips.Children.Add(Chip(d.Name, Link.IsOnline(d.Id)));

        if (devices.Count == 0)
        {
            _body.Content = PairPrompt("Copy on this PC, paste on your other computer, and the other way round.");
            return;
        }
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var sendContent = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        _sendIcon.HorizontalAlignment = HorizontalAlignment.Center;
        _sendLabel.HorizontalAlignment = HorizontalAlignment.Center;
        _sendLabel.TextWrapping = TextWrapping.Wrap;
        _sendLabel.TextAlignment = TextAlignment.Center;
        _sendLabel.Margin = new Thickness(4, 6, 4, 0);
        sendContent.Children.Remove(_sendIcon);
        sendContent.Children.Remove(_sendLabel);
        DetachFromParent(_sendIcon);
        DetachFromParent(_sendLabel);
        sendContent.Children.Add(_sendIcon);
        sendContent.Children.Add(_sendLabel);
        var send = Ui.DashedBox(sendContent);
        send.Height = 96;
        send.Background = Brushes.Transparent;
        send.Cursor = System.Windows.Input.Cursors.Hand;
        send.Opacity = Link.AnyOnline ? 1 : 0.5;
        send.ToolTip = Link.AnyOnline ? "Sends what you last copied on this PC" : "The other computer is offline";
        Ui.OnClick(send, SendClipboard);
        grid.Children.Add(send);

        UIElement right = received == null ? EmptyNote() : Note(received);
        Grid.SetColumn((FrameworkElement)right, 2);
        grid.Children.Add(right);
        _body.Content = grid;
    }

    private static void DetachFromParent(FrameworkElement e)
    {
        if (e.Parent is Panel p) p.Children.Remove(e);
    }

    private static UIElement EmptyNote()
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
        panel.Children.Add(Ui.Text("Nothing received yet", 12, Ui.Secondary, FontWeights.SemiBold));
        var hint = Ui.Hint("Things you send from your other computer appear here, ready to copy.");
        hint.Margin = new Thickness(0, 4, 0, 0);
        panel.Children.Add(hint);
        return panel;
    }

    private UIElement Note(ClipItem item)
    {
        var dock = new DockPanel();
        var footer = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var copy = Ui.Pill(_copiedId == item.Id ? "Copied" : "Copy", () => Copy(item), true, 11.5);
        DockPanel.SetDock(copy, Dock.Right);
        footer.Children.Add(copy);
        var from = Ui.Text($"From {item.Device} · {Ui.Ago(item.At)}", 10.5, Ui.Tertiary);
        from.VerticalAlignment = VerticalAlignment.Center;
        footer.Children.Add(from);
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);

        if (item.Png != null)
        {
            if (!ReferenceEquals(_thumbClip, item))
            {
                _thumb = Decode(item.Png, thumbnail: true);
                _thumbClip = item;
            }
            dock.Children.Add(_thumb != null
                ? new Image { Source = _thumb, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, MaxHeight = 62 }
                : Ui.Hint("This image can't be shown."));
        }
        else
            dock.Children.Add(new TextBlock
            {
                Text = item.Text ?? "", FontSize = 12, Foreground = Ui.Primary, FontFamily = Ui.Font,
                TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 64,
            });

        return new Border { Background = Ui.Chip, CornerRadius = new CornerRadius(14), Padding = new Thickness(10), Child = dock, Height = 96 };
    }

    /// <summary>
    /// Decodes a received PNG after checking its header dimensions, so a small file that claims to be
    /// 30000x30000 is refused before anything is allocated. The thumbnail is decoded straight to the
    /// size it's shown at (2x for high-DPI screens); only Copy needs the full image.
    /// </summary>
    private static BitmapSource? Decode(byte[] png, bool thumbnail)
    {
        try
        {
            int width, height;
            using (var header = new MemoryStream(png, writable: false))
            {
                // PngBitmapDecoder also rejects anything that isn't a PNG; DelayCreation reads only the header.
                var frame = new PngBitmapDecoder(header, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
                (width, height) = (frame.PixelWidth, frame.PixelHeight);
            }
            if (width <= 0 || height <= 0 || width > MaxImageSide || height > MaxImageSide || (long)width * height > MaxImagePixels) return null;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(png, writable: false);
            if (thumbnail)
            {
                // Scale by whichever side limits it most, and set only that side so the aspect ratio holds.
                // Never scale up: a thin strip decoded to 124px tall could be enormous.
                const double maxW = 480, maxH = 124;
                var scale = Math.Min(maxW / width, maxH / height);
                if (scale < 1)
                {
                    if (maxH / height <= maxW / width) bmp.DecodePixelHeight = Math.Max(1, (int)Math.Round(height * scale));
                    else bmp.DecodePixelWidth = Math.Max(1, (int)Math.Round(width * scale));
                }
            }
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private void Copy(ClipItem item)
    {
        try
        {
            if (item.Png != null)
            {
                if (Decode(item.Png, thumbnail: false) is not { } image) return;
                Clipboard.SetImage(image);
            }
            else Clipboard.SetText(item.Text ?? "");
            _copiedId = item.Id;
            Refresh();
            var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            t.Tick += (_, _) => { t.Stop(); if (_copiedId == item.Id) { _copiedId = null; Refresh(); } };
            t.Start();
        }
        catch { /* clipboard busy; the user can click again */ }
    }

    private void SendClipboard()
    {
        try
        {
            // Password managers tag copied passwords so clipboard tools skip them. Respect that.
            if (Clipboard.ContainsData("ExcludeClipboardContentFromMonitorProcessing") || IsZeroFlag("CanIncludeInClipboardHistory"))
            {
                Flash("Passwords aren't sent");
                return;
            }
            byte[]? png = null;
            string? text = null;
            if (Clipboard.ContainsText()) text = Clipboard.GetText();
            // Empty text isn't sent (the protocol says so, and it crashed older receivers); try the image instead.
            if (string.IsNullOrEmpty(text))
            {
                text = null;
                png = ClipboardPng();
            }
            if (text == null && png == null) { Flash("Clipboard is empty"); return; }
            Flash(Link.SendClip(text, png) switch
            {
                LinkService.ClipResult.Sent => "Sent",
                LinkService.ClipResult.TooLarge => "Too large (8 MB max)",
                _ => "The other computer is offline",
            });
        }
        catch { Flash("Clipboard is busy, try again"); }
    }

    /// <summary>
    /// The clipboard image as PNG. Screenshot tools and browsers put a lossless "PNG" format next to the
    /// bitmap, so that's used as is. Otherwise the DIB is decoded directly: Clipboard.GetImage goes through
    /// CF_BITMAP and treats the unused fourth byte of a 32-bit DIB as alpha, which is usually 0, so the
    /// image arrives fully transparent. GetImage is only the last resort.
    /// </summary>
    private static byte[]? ClipboardPng()
    {
        if (Clipboard.ContainsData("PNG"))
        {
            var bytes = Clipboard.GetData("PNG") switch
            {
                MemoryStream ms => ms.ToArray(),
                byte[] b => b,
                _ => null,
            };
            if (bytes is { Length: > 8 } && bytes.AsSpan(0, 8).SequenceEqual(PngSignature)) return bytes;
        }
        BitmapSource? source = null;
        if (Clipboard.ContainsData(DataFormats.Dib))
        {
            try
            {
                source = Clipboard.GetData(DataFormats.Dib) switch
                {
                    MemoryStream dib => FromDib(dib.ToArray()),
                    BitmapSource b => b,
                    _ => null,
                };
            }
            catch { source = null; }
        }
        if (source == null && Clipboard.ContainsImage()) source = Clipboard.GetImage();
        if (source == null) return null;

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(OpaqueIfAlphaUnused(source)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// Decodes a CF_DIB (a BITMAPINFOHEADER, optional masks and palette, then pixels) by putting the
    /// 14-byte BMP file header in front of it, which is all the BMP decoder is missing.
    /// </summary>
    private static BitmapSource? FromDib(byte[] dib)
    {
        if (dib.Length < 40) return null;
        var headerSize = BitConverter.ToInt32(dib, 0);
        var bitCount = BitConverter.ToUInt16(dib, 14);
        var compression = BitConverter.ToInt32(dib, 16);
        var colorsUsed = BitConverter.ToInt32(dib, 32);
        if (headerSize < 40 || headerSize > dib.Length) return null;
        // A plain BITMAPINFOHEADER with BI_BITFIELDS (3) is followed by three DWORD colour masks; the V4/V5
        // headers carry them inside. Palettes follow for 8 bits per pixel or less.
        var masks = headerSize == 40 && compression == 3 ? 12 : 0;
        // A bit count of 0 means a JPEG/PNG-compressed DIB, which has no palette.
        var paletteEntries = colorsUsed > 0 ? colorsUsed : bitCount is > 0 and <= 8 ? 1 << bitCount : 0;
        long pixelOffset = 14L + headerSize + masks + paletteEntries * 4L;
        if (pixelOffset >= 14L + dib.Length) return null;

        var file = new byte[14 + dib.Length];
        file[0] = (byte)'B';
        file[1] = (byte)'M';
        BitConverter.GetBytes(file.Length).CopyTo(file, 2);
        BitConverter.GetBytes((int)pixelOffset).CopyTo(file, 10);
        dib.CopyTo(file, 14);
        var frame = new BmpBitmapDecoder(new MemoryStream(file), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        frame.Freeze();
        return frame;
    }

    /// <summary>
    /// A 32-bit bitmap whose alpha bytes are all 0 almost always means the alpha channel is unused (screenshots,
    /// browser copies), not a fully transparent image; send it opaque.
    /// </summary>
    private static BitmapSource OpaqueIfAlphaUnused(BitmapSource source)
    {
        if (source.Format != PixelFormats.Bgra32 && source.Format != PixelFormats.Pbgra32) return source;
        var stride = source.PixelWidth * 4;
        var pixels = new byte[(long)stride * source.PixelHeight];
        source.CopyPixels(pixels, stride, 0);
        for (var i = 3; i < pixels.Length; i += 4)
            if (pixels[i] != 0) return source;
        // Same bytes read as Bgr32. Converting instead would un-premultiply Pbgra32 by an alpha of 0 and go black.
        return BitmapSource.Create(source.PixelWidth, source.PixelHeight,
            source.DpiX > 0 ? source.DpiX : 96, source.DpiY > 0 ? source.DpiY : 96, PixelFormats.Bgr32, null, pixels, stride);
    }

    /// <summary>True when a clipboard format holds a DWORD 0, which apps use to say "keep this out of history".</summary>
    private static bool IsZeroFlag(string format)
    {
        if (!Clipboard.ContainsData(format) || Clipboard.GetData(format) is not MemoryStream ms || ms.Length < 4) return false;
        var bytes = new byte[4];
        ms.Position = 0;
        return ms.Read(bytes, 0, 4) == 4 && BitConverter.ToInt32(bytes, 0) == 0;
    }

    private void Flash(string message)
    {
        _sendLabel.Text = message;
        _sendIcon.Text = message == "Sent" ? "" : "";
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.6) };
        t.Tick += (_, _) => { t.Stop(); _sendLabel.Text = "Send clipboard"; _sendIcon.Text = ""; };
        t.Start();
    }

    private static Border Chip(string name, bool online)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new System.Windows.Shapes.Ellipse { Width = 5, Height = 5, Fill = online ? Ui.Primary : Ui.Tertiary, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(Ui.Text(name, 10.5, online ? Ui.Primary : Ui.Secondary));
        return new Border { Child = row, Background = Ui.Chip, CornerRadius = new CornerRadius(99), Padding = new Thickness(8, 2, 8, 3), Margin = new Thickness(6, 0, 0, 0), MaxWidth = 150 };
    }
}

/// <summary>Drop files here to send them to the Mac.</summary>
internal sealed class DropShelfWidget : LinkView
{
    private const string DropGlyph = "\uE896", IdleGlyph = "\uE8E5";

    private readonly ContentControl _body = new();
    private bool _dragOver;
    private string? _shown;
    // The parts of the drop zone a drag changes, so a drag updates them in place.
    private Grid? _zone;
    private TextBlock? _zoneIcon;

    public DropShelfWidget(LinkStore store) : base(store)
    {
        if (store.IsSample) return;
        Background = Brushes.Transparent;
        AllowDrop = true;
        DragEnter += OnDrag;
        DragOver += OnDrag;
        // DragLeave also bubbles up from child elements as the cursor crosses them, followed at once by a
        // DragEnter. Rebuilding the tree here would detach the element that DragEnter is about to be raised
        // on, so the highlight would flicker off; changing the zone in place leaves no visible gap.
        DragLeave += (_, _) => SetDragVisual(false);
        Drop += OnDrop;
    }

    protected override UIElement Sample()
    {
        var words = W.Stack(4, Icons.Make(Icon, 18), W.Wrapped("Drop to send to MacBook Pro", 10.5));
        words.VerticalAlignment = VerticalAlignment.Center;
        words.Margin = new Thickness(8, 0, 8, 0);
        ((TextBlock)words.Children[1]).TextAlignment = TextAlignment.Center;
        var zone = Ui.DashedBox(words, 12);
        zone.Height = 64;
        return W.Frame(W.Header("dropShelf"), W.Stack(8, zone, W.Row("\u2191 slides.pdf", value: "sent")));
    }

    private const string Icon = "file";

    private void SetDragVisual(bool on)
    {
        if (_dragOver == on) return;
        _dragOver = on;
        if (_zone != null) _zone.Background = on ? Ui.White(0.1) : Brushes.Transparent;
        if (_zoneIcon != null) _zoneIcon.Text = on ? DropGlyph : IdleGlyph;
    }

    protected override UIElement BuildContent()
    {
        var root = new DockPanel();
        var header = Header("Drop shelf", "");
        header.Margin = new Thickness(0, 0, 0, 8);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(_body);
        return root;
    }

    protected override void Refresh()
    {
        var device = PreferredDevice();
        var online = device != null && Link.IsOnline(device.Id);
        var t = Link.Transfers.FirstOrDefault();
        // Status messages arrive every few seconds; rebuild only when something shown changes, so a rebuild
        // doesn't cancel a click in progress.
        var signature = device == null ? "" : $"{device.Id}:{device.Name}:{online}|" +
            (t == null ? "" : $"{t.Id}:{t.Name}:{t.Incoming}:{t.State}:{Ui.Percent(t.Fraction)}:{t.SavedPath}");
        if (signature == _shown) return;
        _shown = signature;
        _zone = null;
        _zoneIcon = null;

        if (device == null)
        {
            _body.Content = PairPrompt("Drop files here to send them to your other computer.");
            return;
        }
        var stack = new StackPanel();
        var zoneText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var icon = Ui.Text(_dragOver ? DropGlyph : IdleGlyph, 18, online ? Ui.Primary : Ui.Tertiary, FontWeights.Normal, new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"));
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        zoneText.Children.Add(icon);
        var label = Ui.Text(online ? $"Drop to send to\n{device.Name}" : $"{device.Name}\nis offline", 10.5, online ? Ui.Primary : Ui.Tertiary);
        label.TextAlignment = TextAlignment.Center;
        label.TextWrapping = TextWrapping.Wrap;
        label.Margin = new Thickness(4, 4, 4, 0);
        zoneText.Children.Add(label);
        var zone = Ui.DashedBox(zoneText, 12);
        zone.Height = 64;
        zone.Background = _dragOver ? Ui.White(0.1) : Brushes.Transparent;
        stack.Children.Add(zone);
        (_zone, _zoneIcon) = (zone, icon);

        if (t != null)
        {
            var row = new DockPanel { Margin = new Thickness(0, 8, 0, 0), Background = Brushes.Transparent, Cursor = t.SavedPath != null ? System.Windows.Input.Cursors.Hand : null };
            var detail = Ui.Text(Detail(t), 9.5, Ui.Secondary, FontWeights.SemiBold, Ui.Display);
            DockPanel.SetDock(detail, Dock.Right);
            row.Children.Add(detail);
            row.Children.Add(Ui.Text((t.Incoming ? "↓ " : "↑ ") + t.Name, 10.5));
            if (t.SavedPath is { } path)
            {
                row.ToolTip = "Show in File Explorer";
                Ui.OnClick(row, () => Process.Start("explorer.exe", $"/select,\"{path}\""));
            }
            stack.Children.Add(row);
            if (t.State == TransferState.Active) stack.Children.Add(new Meter(2.5) { Value = t.Fraction, Margin = new Thickness(0, 4, 0, 0) });
        }
        _body.Content = stack;
    }

    private static string Detail(Transfer t) => t.State switch
    {
        TransferState.Waiting => "preparing",
        TransferState.Active => Ui.Percent(t.Fraction),
        TransferState.Done => t.Incoming ? "received" : "sent",
        _ => "failed",
    };

    private void OnDrag(object sender, DragEventArgs e)
    {
        var device = PreferredDevice();
        var ok = e.Data.GetDataPresent(DataFormats.FileDrop) && device != null && Link.IsOnline(device.Id);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        SetDragVisual(ok);
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        SetDragVisual(false);
        var device = PreferredDevice();
        if (device != null && Link.IsOnline(device.Id) && e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
            _ = Link.SendFiles(paths, device.Id);
        e.Handled = true;
    }
}

/// <summary>The other computer's CPU, memory, battery and fan.</summary>
internal sealed class PeerStatusWidget(LinkStore store) : LinkView(store)
{
    private readonly TextBlock _title = Ui.Label("Other computer");
    private readonly StackPanel _rows = new();
    private bool _showingPrompt;

    protected override UIElement Sample()
    {
        static StatRow Row(string n, double f, string v) { var r = new StatRow(); r.Set(n, f, v); return r; }
        return W.Frame(W.HeaderNamed("MacBook Pro", "devices"), W.Stack(0, Row("CPU", 0.34, "34%"), Row("RAM", 0.61, "9.8G"), Row("Batt", 0.82, "82%"), Row("Fan", 0.3, "1840")), 6);
    }

    protected override UIElement BuildContent()
    {
        var root = new DockPanel();
        _title.Margin = new Thickness(0, 0, 0, 10);
        DockPanel.SetDock(_title, Dock.Top);
        root.Children.Add(_title);
        root.Children.Add(_rows);
        return root;
    }

    protected override void Refresh()
    {
        var device = PreferredDevice();
        // Keep the existing prompt so a rebuild doesn't cancel a press on its "Pair a device" pill.
        if (device == null && _showingPrompt) return;
        _showingPrompt = device == null;
        _rows.Children.Clear();
        if (device == null)
        {
            _title.Text = "Other computer";
            _rows.Children.Add(PairPrompt("See your other computer's CPU, memory and battery here."));
            return;
        }
        _title.Text = device.Name;
        var s = Link.StatusOf(device.Id);
        if (!Link.IsOnline(device.Id) || s == null)
        {
            _rows.Children.Add(Ui.Text("Offline", 12, Ui.Primary, FontWeights.SemiBold));
            var hint = Ui.Hint(device.LastSeen is { } seen ? $"Last seen {Ui.Ago(seen)}" : "Waiting to connect");
            hint.Margin = new Thickness(0, 4, 0, 0);
            _rows.Children.Add(hint);
            return;
        }
        Add("CPU", s.Cpu, Ui.Percent(s.Cpu));
        if (s.MemTotal > 0) Add("RAM", s.MemUsed / s.MemTotal, NumberFormat.Gb(s.MemUsed));
        if (s.Battery is { } b) Add(s.Charging ? "Batt ⚡" : "Batt", b, Ui.Percent(b));
        if (s.Fan is { } fan) Add("Fan", fan / 6000, fan < 50 ? "idle" : $"{fan:0}");
        else if (s.Temp is { } temp) Add("Temp", (temp - 30) / 70, $"{temp:0}°");
    }

    private void Add(string name, double fraction, string value)
    {
        var row = new StatRow();
        row.Set(name, fraction, value);
        _rows.Children.Add(row);
    }
}
