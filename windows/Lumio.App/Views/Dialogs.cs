using Lumio.App.Theme;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace Lumio.App.Views;

internal static class Ask
{
    private static bool _open;

    /// <summary>One question with one action. Returns true when the action was chosen.</summary>
    public static async Task<bool> Show(XamlRoot root, string title, UIElement content, string action, bool danger = false)
    {
        if (_open) return false;
        _open = true;
        try
        {
            var d = new ContentDialog
            {
                XamlRoot = root, Title = new TextBlock { Text = title, Style = Look.Style("Text20"), TextWrapping = TextWrapping.Wrap }, Content = content, PrimaryButtonText = action, CloseButtonText = "取消",
                DefaultButton = danger ? ContentDialogButton.Close : ContentDialogButton.Primary,
                PrimaryButtonStyle = Look.Style(danger ? "DialogStop" : "DialogPrimary"), CloseButtonStyle = Look.Style("DialogPlain"),
                RequestedTheme = root.Content is FrameworkElement f ? f.ActualTheme : ElementTheme.Default,
            };
            return await d.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { _open = false; }
    }
}

internal static class Pick
{
    public static async Task<IReadOnlyList<string>> FilesAsync(nint owner)
    {
        var p = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads, ViewMode = PickerViewMode.List };
        p.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(p, owner);
        var files = await p.PickMultipleFilesAsync();
        var list = new List<string>();
        for (int i = 0; i < files.Count; i++) list.Add(files[i].Path);
        return list;
    }

    public static async Task<string?> FolderAsync(nint owner)
    {
        var p = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        p.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(p, owner);
        return (await p.PickSingleFolderAsync())?.Path;
    }

    public static async Task<string?> SaveTextAsync(nint owner, string name)
    {
        var p = new FileSavePicker { SuggestedStartLocation = PickerLocationId.Desktop, SuggestedFileName = name };
        p.FileTypeChoices.Add("文本", [".txt"]);
        WinRT.Interop.InitializeWithWindow.Initialize(p, owner);
        return (await p.PickSaveFileAsync())?.Path;
    }
}
