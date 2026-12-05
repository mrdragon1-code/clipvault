using ClipVault.Core;
using ClipVault.Core.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ClipVault.App.Views;

internal static class Dialogs
{
    /// <summary>A question before something that cannot be undone; the safe answer is the default one.</summary>
    /// <param name="acknowledge">A box to tick before the action can be chosen.</param>
    public static Task<bool> ConfirmAsync(this FrameworkElement owner, string title, string body, string action,
        string? acknowledge = null)
    {
        var dialog = New(owner, title, body);
        dialog.PrimaryButtonText = action;
        dialog.CloseButtonText = Strings.Cancel;
        if (acknowledge != null)
        {
            var box = new CheckBox { Content = acknowledge };
            box.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;
            box.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
            dialog.IsPrimaryButtonEnabled = false;
            dialog.Content = new StackPanel
            {
                Spacing = 12,
                Children = { new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap }, box },
            };
        }
        return ShowAsync(dialog);
    }

    public static Task NoticeAsync(this FrameworkElement owner, string title, string body)
    {
        var dialog = New(owner, title, body);
        dialog.CloseButtonText = Strings.Close;
        return ShowAsync(dialog);
    }

    private static ContentDialog New(FrameworkElement owner, string title, string body) => new()
    {
        XamlRoot = owner.XamlRoot,
        Title = title,
        Content = body,
        DefaultButton = ContentDialogButton.Close,
        RequestedTheme = owner.ActualTheme,
        FlowDirection = owner.FlowDirection,
    };

    /// <returns>True when the action was chosen.</returns>
    private static async Task<bool> ShowAsync(ContentDialog dialog)
    {
        try
        {
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (Exception e) // another dialog is open: do nothing destructive
        {
            DiagLog.Write("dialog-failed-" + e.GetType().Name);
            return false;
        }
    }
}
