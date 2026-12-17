using LLMTray.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMTray.App;

/// <summary>What was found in a model that wasn't loaded (adr/0030), shown as it is, and the choice to load it anyway.</summary>
static class ModelQuestion
{
    public static string Title(ModelRefusal r) =>
        r.HiddenFile is not null ? L.T("This model file has hidden data")
        : Has(r, TemplateFindingKind.Command) ? L.T("This model may try to run commands on your PC")
        : Has(r, TemplateFindingKind.Encoded) ? L.T("This model hides part of its chat template")
        : Has(r, TemplateFindingKind.Trigger) ? L.T("This model adds hidden instructions to your messages")
        : L.T("This model's chat template couldn't be checked");

    static bool Has(ModelRefusal r, TemplateFindingKind kind) => r.Findings.Any(f => f.Kind == kind);

    /// <summary>True: load it anyway.</summary>
    public static async Task<bool> AskAsync(XamlRoot root, ModelRefusal r) =>
        await Dialog(root, r).ShowAsync() == ContentDialogResult.Primary && r.CanAllow;

    internal static ContentDialog Dialog(XamlRoot root, ModelRefusal r)
    {
        var body = new StackPanel { Spacing = 10, MaxWidth = 520 };
        body.Children.Add(Line(L.F("{0} wasn't loaded.", r.Model.Name)));
        if (r.HiddenFile is { } file)
        {
            body.Children.Add(Line(L.F("{0} carries {1} of data beside the model's weights. The model doesn't use it, and malware has been hidden this way. Delete the model, or get it from another publisher.",
                file, Ui.Size(r.HiddenBytes))));
        }
        else
        {
            if (r.Findings.FirstOrDefault(f => f.Kind == TemplateFindingKind.Command) is { } command)
            {
                body.Children.Add(Line(L.T("Its chat template, the text put around every message, contains a command. Ordinary models have none. It can make the model ask you, or an app connected to LLMTray, to run it.")));
                body.Children.Add(Quote(command.Excerpt));
            }
            if (r.Findings.FirstOrDefault(f => f.Kind == TemplateFindingKind.Encoded) is { } encoded)
            {
                body.Children.Add(Line(L.T("Its chat template, the text put around every message, has encoded or invisible text in it. Ordinary models have none.")));
                body.Children.Add(Quote(encoded.Excerpt));
            }
            if (r.Findings.FirstOrDefault(f => f.Kind == TemplateFindingKind.Trigger) is { } trigger)
            {
                body.Children.Add(Line(L.F("Its chat template looks for {0} in your messages and, depending on that, adds this without showing it to you:",
                    string.Join(", ", trigger.Words.Take(4).Select(w => $"“{w}”")))));
                body.Children.Add(Quote(trigger.Excerpt));
            }
            if (Has(r, TemplateFindingKind.Unreadable))
            {
                body.Children.Add(Line(L.T("Its chat template, the text put around every message, is too long or too involved to check, or isn't valid. What it adds to your messages is unknown.")));
            }
            if (r.CanAllow) body.Children.Add(Ui.Caption(L.T("If you load it, don't run commands it gives you. You won't be asked about this template again.")));
        }
        return new ContentDialog
        {
            XamlRoot = root,
            Title = Title(r),
            Content = new ScrollViewer { Content = body },
            PrimaryButtonText = r.CanAllow ? L.T("Load Anyway") : "",
            CloseButtonText = r.CanAllow ? L.T("Don't Load") : L.T("Close"),
            DefaultButton = ContentDialogButton.Close,
        };
    }

    static TextBlock Line(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    /// <summary>The template's own words, marked as such. No text box: the question's focus belongs on its default button.</summary>
    static Border Quote(string text) => new()
    {
        Padding = new Thickness(10, 8, 10, 8),
        CornerRadius = new CornerRadius(4),
        BorderThickness = new Thickness(1),
        BorderBrush = Ui.Stroke,
        Background = Ui.CardBackground,
        Child = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontFamily = Ui.Mono, FontSize = 12, IsTextSelectionEnabled = true },
    };
}
