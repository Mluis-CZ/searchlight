using Searchlight.Core.Localization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Searchlight.App.Services;

/// <summary>
/// Translates static XAML text in place by walking the declared (logical) element tree:
/// panels, borders, content, headers, flyouts and tooltips. DataTemplates are never
/// entered, so data-bound text (file names, locations) is never "translated".
/// No-op in English.
/// </summary>
public static class UiTranslator
{
    public static void Translate(object? node)
    {
        if (!Loc.IsCzech)
        {
            return;
        }
        Walk(node, new HashSet<object>(ReferenceEqualityComparer.Instance));
    }

    /// <summary>
    /// For a realized DataTemplate root: only button captions, tooltips and menus are
    /// translated — free-standing TextBlocks there are data (file/location names).
    /// </summary>
    public static void TranslateTemplate(object? templateRoot)
    {
        if (!Loc.IsCzech)
        {
            return;
        }
        Walk(templateRoot, new HashSet<object>(ReferenceEqualityComparer.Instance), templateMode: true, insideButton: false);
    }

    /// <summary>For flyouts created inside DataTemplates (translated when they open).</summary>
    public static void TranslateFlyout(FlyoutBase? flyout)
    {
        if (Loc.IsCzech)
        {
            Walk(flyout, new HashSet<object>(ReferenceEqualityComparer.Instance));
        }
    }

    private static void Walk(object? node, HashSet<object> seen, bool templateMode = false, bool insideButton = false)
    {
        if (node is null || node is string || !seen.Add(node))
        {
            return;
        }

        if (node is MenuFlyout menu)
        {
            foreach (var item in menu.Items)
            {
                Walk(item, seen, templateMode, insideButton);
            }
            return;
        }
        if (node is Flyout flyout)
        {
            Walk(flyout.Content, seen, templateMode, insideButton);
            return;
        }
        if (node is MenuFlyoutSubItem sub)
        {
            sub.Text = Tr(sub.Text);
            foreach (var item in sub.Items)
            {
                Walk(item, seen, templateMode, insideButton);
            }
            return;
        }
        if (node is MenuFlyoutItem mi)
        {
            mi.Text = Tr(mi.Text);
            return;
        }

        if (node is not FrameworkElement fe)
        {
            return;
        }

        if (ToolTipService.GetToolTip(fe) is string tip)
        {
            ToolTipService.SetToolTip(fe, Tr(tip));
        }
        Walk(fe.ContextFlyout, seen, templateMode, insideButton);

        switch (fe)
        {
            case TextBlock tb:
                if ((!templateMode || insideButton) && tb.Inlines.Count <= 1) // plain text only; rich inlines left as authored
                {
                    tb.Text = Tr(tb.Text);
                }
                break;
            case TextBox box:
                box.PlaceholderText = Tr(box.PlaceholderText);
                TranslateHeader(box.Header, h => box.Header = h, seen, templateMode, insideButton);
                break;
            case ComboBox combo:
                combo.PlaceholderText = Tr(combo.PlaceholderText);
                TranslateHeader(combo.Header, h => combo.Header = h, seen, templateMode, insideButton);
                foreach (var item in combo.Items)
                {
                    Walk(item, seen, templateMode, insideButton);
                }
                break;
            case ToggleSwitch toggle:
                if (toggle.OnContent is string on) toggle.OnContent = Tr(on);
                if (toggle.OffContent is string off) toggle.OffContent = Tr(off);
                TranslateHeader(toggle.Header, h => toggle.Header = h, seen, templateMode, insideButton);
                break;
            case InfoBar info:
                info.Title = Tr(info.Title);
                info.Message = Tr(info.Message);
                Walk(info.ActionButton, seen, templateMode, insideButton);
                Walk(info.Content, seen, templateMode, insideButton);
                break;
            case Expander expander:
                TranslateHeader(expander.Header, h => expander.Header = h, seen, templateMode, insideButton);
                Walk(expander.Content, seen, templateMode, insideButton);
                break;
            case ListViewBase list:
                // Header/Footer are static XAML; items come from templates and are skipped
                Walk(list.Header, seen, templateMode, insideButton);
                Walk(list.Footer, seen, templateMode, insideButton);
                break;
            case ContentControl cc:
                var isButton = cc is ButtonBase;
                if (cc.Content is string s)
                {
                    if (!templateMode || isButton || insideButton)
                    {
                        cc.Content = Tr(s);
                    }
                }
                else
                {
                    Walk(cc.Content, seen, templateMode, insideButton || isButton);
                }
                if (cc is Button { Flyout: { } bf })
                {
                    Walk(bf, seen, templateMode, insideButton);
                }
                break;
            case Panel panel:
                foreach (var child in panel.Children)
                {
                    Walk(child, seen, templateMode, insideButton);
                }
                break;
            case Border border:
                Walk(border.Child, seen, templateMode, insideButton);
                break;
            case UserControl uc:
                Walk(uc.Content, seen, templateMode, insideButton);
                break;
        }
    }

    private static void TranslateHeader(object? header, Action<object> set, HashSet<object> seen, bool templateMode, bool insideButton)
    {
        if (header is string text)
        {
            set(Tr(text));
        }
        else
        {
            Walk(header, seen, templateMode, insideButton);
        }
    }

    private static string Tr(string? text) =>
        string.IsNullOrEmpty(text) ? text ?? string.Empty : Loc.T(text);
}
