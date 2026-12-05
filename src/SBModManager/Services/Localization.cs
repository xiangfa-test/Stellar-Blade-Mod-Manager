using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace SBModManager.Services;

/// <summary>
/// Table-driven UI text. All visible strings live in strings.json next to the executable;
/// the table maps the Chinese source text to the selected language, so wording can be edited
/// without touching XAML or code.
/// </summary>
public static class Localization
{
    public const string DefaultLanguage = "zh-CN";

    private sealed class ElementCache
    {
        public Dictionary<string, (string Source, string Applied)> Props { get; } = new(StringComparer.Ordinal);
    }

    private static readonly ConditionalWeakTable<DependencyObject, ElementCache> Originals = new();
    private static readonly ConditionalWeakTable<ComboBox, Dictionary<int, string>> ComboStringOriginals = new();
    private static Dictionary<string, string> _table = new(StringComparer.Ordinal);

    public static string CurrentLanguage { get; private set; } = DefaultLanguage;

    public static string StringsPath => Path.Combine(AppContext.BaseDirectory, "strings.json");

    public static void Initialize(string? language)
    {
        CurrentLanguage = string.IsNullOrWhiteSpace(language) ? DefaultLanguage : language;
        _table = LoadTable(CurrentLanguage);
    }

    public static string T(string source)
        => !string.IsNullOrEmpty(source) && _table.TryGetValue(source, out var value) && !string.IsNullOrEmpty(value)
            ? value
            : source;

    private static Dictionary<string, string> LoadTable(string language)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(StringsPath))
            {
                Log.Warn("找不到翻译表: " + StringsPath);
                return result;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(StringsPath));
            if (!doc.RootElement.TryGetProperty(language, out var section) ||
                section.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (var property in section.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    result[property.Name] = property.Value.GetString() ?? "";
                }
            }
            Log.Info($"已加载翻译表: {language}（{result.Count} 条）");
        }
        catch (Exception ex)
        {
            Log.Warn("加载翻译表失败: " + ex.Message);
        }
        return result;
    }

    /// <summary>
    /// Translate now and again after the next layout pass. Controls created by a DataTemplate,
    /// rebuilt in code, or living inside a collapsed ScrollViewer do not exist yet during the
    /// one-time pass that runs on navigation, so they would keep their Chinese text.
    /// </summary>
    public static void ApplyDeferred(DependencyObject? root)
    {
        if (root is null) return;
        Apply(root);
        if (root is FrameworkElement element && element.DispatcherQueue is { } queue)
        {
            queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => Apply(root));
        }
    }

    /// <summary>
    /// Translate every known string below <paramref name="root"/>. Failures are isolated per node.
    /// </summary>
    public static void Apply(DependencyObject? root)
    {
        if (root is null) return;

        try
        {
            ApplyElement(root);
        }
        catch (Exception ex)
        {
            Log.Warn($"应用翻译失败（{root.GetType().Name}）: {ex.GetType().Name} {ex.Message}");
        }

        int count;
        try
        {
            count = VisualTreeHelper.GetChildrenCount(root);
        }
        catch (Exception ex)
        {
            Log.Warn($"读取子元素失败（{root.GetType().Name}）: {ex.GetType().Name} {ex.Message}");
            return;
        }

        for (var i = 0; i < count; i++)
        {
            DependencyObject? child;
            try
            {
                child = VisualTreeHelper.GetChild(root, i);
            }
            catch (Exception ex)
            {
                Log.Warn($"读取子元素失败（{root.GetType().Name}[{i}]）: {ex.GetType().Name} {ex.Message}");
                continue;
            }
            Apply(child);
        }
    }

    /// <summary>
    /// Translate one named property on <paramref name="element"/> without colliding with other
    /// properties on the same control (e.g. InfoBar.Title vs InfoBar.Message) and without
    /// overwriting dynamic strings written by page code over an earlier placeholder.
    /// </summary>
    private static string TranslateProp(DependencyObject element, string prop, string current)
    {
        if (string.IsNullOrEmpty(current)) return current;

        var cache = Originals.GetOrCreateValue(element);
        if (cache.Props.TryGetValue(prop, out var entry))
        {
            if (_table.ContainsKey(entry.Source) &&
                (string.Equals(current, entry.Source, StringComparison.Ordinal) ||
                 string.Equals(current, entry.Applied, StringComparison.Ordinal)))
            {
                var next = T(entry.Source);
                cache.Props[prop] = (entry.Source, next);
                return next;
            }
            cache.Props.Remove(prop);
        }

        if (_table.ContainsKey(current))
        {
            var translated = T(current);
            cache.Props[prop] = (current, translated);
            return translated;
        }
        return current;
    }

    private static void ApplyMenuFlyout(MenuFlyout flyout)
    {
        foreach (var item in flyout.Items)
        {
            try
            {
                switch (item)
                {
                    case MenuFlyoutItem menuItem:
                        menuItem.Text = TranslateProp(menuItem, "Text", menuItem.Text);
                        break;
                    case MenuFlyoutSubItem subItem:
                        subItem.Text = TranslateProp(subItem, "Text", subItem.Text);
                        ApplyMenuSubItems(subItem);
                        break;
                }
            }
            catch
            {
                // isolate per item
            }
        }
    }

    private static void ApplyMenuSubItems(MenuFlyoutSubItem subItem)
    {
        foreach (var child in subItem.Items)
        {
            if (child is MenuFlyoutItem mi)
            {
                mi.Text = TranslateProp(mi, "Text", mi.Text);
            }
            else if (child is MenuFlyoutSubItem nested)
            {
                nested.Text = TranslateProp(nested, "Text", nested.Text);
                ApplyMenuSubItems(nested);
            }
        }
    }

    private static void ApplyToolTip(DependencyObject element)
    {
        var tip = ToolTipService.GetToolTip(element);
        if (tip is string tipText && !string.IsNullOrEmpty(tipText))
        {
            var translated = TranslateProp(element, "ToolTip", tipText);
            if (!string.Equals(translated, tipText, StringComparison.Ordinal))
            {
                ToolTipService.SetToolTip(element, translated);
            }
        }
        else if (tip is ToolTip tipObj && tipObj.Content is string objText)
        {
            tipObj.Content = TranslateProp(tipObj, "Content", objText);
        }
    }

    private static void ApplyElement(DependencyObject element)
    {
        ApplyToolTip(element);

        if (element is FrameworkElement { ContextFlyout: MenuFlyout ctxFlyout })
        {
            ApplyMenuFlyout(ctxFlyout);
        }

        switch (element)
        {
            case TextBlock text:
                if (text.Inlines.Count > 1)
                {
                    foreach (var inline in text.Inlines)
                    {
                        if (inline is Run run && !string.IsNullOrEmpty(run.Text))
                        {
                            run.Text = TranslateProp(run, "Text", run.Text);
                        }
                    }
                }
                else
                {
                    text.Text = TranslateProp(text, "Text", text.Text);
                }
                break;

            case Button button:
                if (button.Content is string content)
                {
                    button.Content = TranslateProp(button, "Content", content);
                }
                if (button.Flyout is MenuFlyout btnFlyout)
                {
                    ApplyMenuFlyout(btnFlyout);
                }
                break;

            case HyperlinkButton link when link.Content is string linkText:
                link.Content = TranslateProp(link, "Content", linkText);
                break;

            case CheckBox check when check.Content is string checkText:
                check.Content = TranslateProp(check, "Content", checkText);
                break;

            case RadioButton radio when radio.Content is string radioText:
                radio.Content = TranslateProp(radio, "Content", radioText);
                break;

            case ToggleSwitch toggle:
                toggle.OnContent = T("开");
                toggle.OffContent = T("关");
                break;

            case SelectorBarItem selectorItem when !string.IsNullOrEmpty(selectorItem.Text):
                selectorItem.Text = TranslateProp(selectorItem, "Text", selectorItem.Text);
                break;

            case AutoSuggestBox suggest when !string.IsNullOrWhiteSpace(suggest.PlaceholderText):
                suggest.PlaceholderText = TranslateProp(suggest, "Placeholder", suggest.PlaceholderText);
                break;

            case ComboBox combo:
            {
                if (!string.IsNullOrWhiteSpace(combo.PlaceholderText))
                {
                    combo.PlaceholderText = TranslateProp(combo, "Placeholder", combo.PlaceholderText);
                }

                var items = new List<object>();
                foreach (var item in combo.Items)
                {
                    items.Add(item);
                }

                var stringOriginals = ComboStringOriginals.GetOrCreateValue(combo);
                var selectedIndex = combo.SelectedIndex;
                var selectedTextChanged = false;
                for (var index = 0; index < items.Count; index++)
                {
                    var item = items[index];
                    if (item is ComboBoxItem comboItem)
                    {
                        var before = comboItem.Content as string;
                        ApplyElement(comboItem);
                        if (index == selectedIndex &&
                            !string.Equals(before, comboItem.Content as string, StringComparison.Ordinal))
                        {
                            selectedTextChanged = true;
                        }
                    }
                    else if (combo.ItemsSource is null && item is string text)
                    {
                        string source;
                        if (stringOriginals.TryGetValue(index, out var cachedOrig) && _table.ContainsKey(cachedOrig))
                        {
                            source = cachedOrig;
                        }
                        else if (_table.ContainsKey(text))
                        {
                            source = text;
                            stringOriginals[index] = text;
                        }
                        else
                        {
                            continue;
                        }

                        var translated = T(source);
                        if (!string.Equals(translated, text, StringComparison.Ordinal))
                        {
                            combo.Items[index] = translated;
                            if (index == selectedIndex)
                            {
                                selectedTextChanged = true;
                            }
                        }
                    }
                }

                if (selectedTextChanged && selectedIndex >= 0)
                {
                    combo.SelectedIndex = -1;
                    combo.SelectedIndex = selectedIndex;
                }
                break;
            }

            case TextBox box when !string.IsNullOrWhiteSpace(box.PlaceholderText):
                box.PlaceholderText = TranslateProp(box, "Placeholder", box.PlaceholderText);
                break;

            case PasswordBox password when !string.IsNullOrWhiteSpace(password.PlaceholderText):
                password.PlaceholderText = TranslateProp(password, "Placeholder", password.PlaceholderText);
                break;

            case InfoBar bar:
                bar.Title = TranslateProp(bar, "Title", bar.Title);
                bar.Message = TranslateProp(bar, "Message", bar.Message);
                break;

            case NavigationViewItem nav when nav.Content is string navText:
                nav.Content = TranslateProp(nav, "Content", navText);
                break;

            case ComboBoxItem comboItem when comboItem.Content is string comboText:
                comboItem.Content = TranslateProp(comboItem, "Content", comboText);
                break;

            case MenuFlyoutItem menuItem:
                menuItem.Text = TranslateProp(menuItem, "Text", menuItem.Text);
                break;

            case MenuFlyoutSubItem subItem:
                subItem.Text = TranslateProp(subItem, "Text", subItem.Text);
                ApplyMenuSubItems(subItem);
                break;

            case ToolTip tip when tip.Content is string tipText:
                tip.Content = TranslateProp(tip, "Content", tipText);
                break;
        }
    }
}
