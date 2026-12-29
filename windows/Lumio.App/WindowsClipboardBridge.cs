#if REAL_CORE
using Lumio.App.Services;
using Lumio.Core;
using Microsoft.UI.Dispatching;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Lumio.App;

/// <summary>Connects the core's clipboard hub to the Windows clipboard. The core calls in from network
/// threads, so every clipboard access happens on the UI dispatcher captured at construction.</summary>
public sealed class WindowsClipboardBridge : IClipboardBridge, IDisposable
{
    private readonly DispatcherQueue _ui;
    private bool _writing, _reading, _disposed;
    private IRandomAccessStream? _held;

    public event Action<string>? TextCopied;
    public event Action<byte[]>? ImageCopied;

    public WindowsClipboardBridge()
    {
        _ui = DispatcherQueue.GetForCurrentThread() ?? throw new InvalidOperationException("The clipboard bridge must be created on the UI thread.");
        Clipboard.ContentChanged += OnContentChanged;
    }

    private void OnContentChanged(object? sender, object e)
    {
        if (_disposed) return;
        _ui.TryEnqueue(Read);
    }

    /// <summary>Reads what was copied outside Lumio. Echoes of our own writes are filtered by the hub.</summary>
    private async void Read()
    {
        if (_reading || _writing || _disposed) return;
        _reading = true;
        try
        {
            var view = Clipboard.GetContent();
            if (view.Contains(StandardDataFormats.Text))
            {
                string text = await view.GetTextAsync();
                if (!_writing && !_disposed && !string.IsNullOrEmpty(text)) TextCopied?.Invoke(text);
            }
            else if (view.Contains(StandardDataFormats.Bitmap))
            {
                var reference = await view.GetBitmapAsync();
                using var source = await reference.OpenReadAsync();
                var decoder = await BitmapDecoder.CreateAsync(source);
                using var bitmap = await decoder.GetSoftwareBitmapAsync();
                using var scratch = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, scratch);
                encoder.SetSoftwareBitmap(bitmap);
                await encoder.FlushAsync();
                int size = (int)scratch.Size;
                var bytes = new byte[size];
                using var reader = new DataReader(scratch.GetInputStreamAt(0));
                await reader.LoadAsync((uint)size);
                reader.ReadBytes(bytes);
                if (!_writing && !_disposed) ImageCopied?.Invoke(bytes);
            }
        }
        catch (Exception e) { Log.Warn("clipboard read: " + e.Message); }
        finally { _reading = false; }
    }

    public void SetText(string text)
    {
        if (_disposed) return;
        _ui.TryEnqueue(() =>
        {
            if (_disposed) return;
            _writing = true;
            try
            {
                var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                package.SetText(text);
                Clipboard.SetContent(package);
                Clipboard.Flush();
            }
            catch (Exception e) { Log.Warn("clipboard text: " + e.Message); }
            finally { _writing = false; }
        });
    }

    public void SetPng(byte[] png)
    {
        if (_disposed) return;
        _ui.TryEnqueue(() => _ = WritePngAsync(png));
    }

    private async Task WritePngAsync(byte[] png)
    {
        if (_disposed) return;
        IRandomAccessStream? stream = null;
        _writing = true;
        try
        {
            stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(png);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
            Clipboard.SetContent(package);
            Clipboard.Flush();
            _held?.Dispose();
            _held = stream;
            stream = null;
        }
        catch (Exception e)
        {
            Log.Warn("clipboard picture: " + e.Message);
        }
        finally
        {
            stream?.Dispose();
            _writing = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Clipboard.ContentChanged -= OnContentChanged;
        _held?.Dispose();
        _held = null;
    }
}
#endif
