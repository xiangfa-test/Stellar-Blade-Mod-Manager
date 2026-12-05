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
    [ThreadStatic]
    private static int _applyDepth;

    /// <summary>True while Localization.Apply is traversing the visual tree (e.g. refreshing ComboBox SelectionBoxItem).</summary>
    public static bool IsApplying => _applyDepth > 0;

    public static void Apply(DependencyObject? root)
    {
        if (root is null) return;
        _applyDepth++;
        try
        {
            ApplyInternal(root);
        }
        finally
        {
            _applyDepth--;
        }
    }

    private static void ApplyInternal(DependencyObject root)
    {
        try
        {
            ApplyElement(root);
        }
        catch (Exception ex)
        {
            Log.Warn($"应用翻译失败（{root.GetType().Name}）: {ex.GetType().Name} {ex.Message}");
        }

        // Do not walk into ControlTemplates whose internal TextBlocks use {TemplateBinding}
        // for Title / Message / PlaceholderText / OnContent / OffContent / Text — writing Text on
        // those internal template parts permanently breaks TemplateBinding (causing empty InfoBars!).
        if (root is InfoBar infoBar)
        {
            if (infoBar.ActionButton is { } actionBtn) ApplyInternal(actionBtn);
            if (infoBar.Content is DependencyObject contentObj) ApplyInternal(contentObj);
            return;
        }
        if (root is TextBox or PasswordBox or AutoSuggestBox or ToggleSwitch or SelectorBarItem or ComboBox)
        {
            return;
        }
        // For string-content controls (Button, ToggleButton, HyperlinkButton, CheckBox, RadioButton, NavigationViewItem),
        // ApplyElement already translated Content; descending into ContentPresenter risks clobbering TemplateBinding.
        if (root is ContentControl cc && cc.Content is string)
        {
            return;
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
            ApplyInternal(child);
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

    private static void SetIfChanged(string current, string next, Action<string> setter)
    {
        if (!string.Equals(next, current, StringComparison.Ordinal))
        {
            setter(next);
        }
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
                        SetIfChanged(menuItem.Text, TranslateProp(menuItem, "Text", menuItem.Text), v => menuItem.Text = v);
                        break;
                    case MenuFlyoutSubItem subItem:
                        SetIfChanged(subItem.Text, TranslateProp(subItem, "Text", subItem.Text), v => subItem.Text = v);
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
                SetIfChanged(mi.Text, TranslateProp(mi, "Text", mi.Text), v => mi.Text = v);
            }
            else if (child is MenuFlyoutSubItem nested)
            {
                SetIfChanged(nested.Text, TranslateProp(nested, "Text", nested.Text), v => nested.Text = v);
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
            SetIfChanged(objText, TranslateProp(tipObj, "Content", objText), v => tipObj.Content = v);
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
                            SetIfChanged(run.Text, TranslateProp(run, "Text", run.Text), v => run.Text = v);
                        }
                    }
                }
                else
                {
                    SetIfChanged(text.Text, TranslateProp(text, "Text", text.Text), v => text.Text = v);
                }
                break;

            case Button button:
                if (button.Content is string content)
                {
                    SetIfChanged(content, TranslateProp(button, "Content", content), v => button.Content = v);
                }
                if (button.Flyout is MenuFlyout btnFlyout)
                {
                    ApplyMenuFlyout(btnFlyout);
                }
                break;

            case HyperlinkButton link when link.Content is string linkText:
                SetIfChanged(linkText, TranslateProp(link, "Content", linkText), v => link.Content = v);
                break;

            case CheckBox check when check.Content is string checkText:
                SetIfChanged(checkText, TranslateProp(check, "Content", checkText), v => check.Content = v);
                break;

            case RadioButton radio when radio.Content is string radioText:
                SetIfChanged(radioText, TranslateProp(radio, "Content", radioText), v => radio.Content = v);
                break;

            case Microsoft.UI.Xaml.Controls.Primitives.ToggleButton toggleBtn when toggleBtn.Content is string toggleText:
                SetIfChanged(toggleText, TranslateProp(toggleBtn, "Content", toggleText), v => toggleBtn.Content = v);
                break;

            case ToggleSwitch toggle:
                // Preserve explicitly empty OnContent="" / OffContent="" (e.g. compact row toggles in ModsPage).
                var onText = T("开");
                var offText = T("关");
                if (toggle.OnContent is not string onCur || onCur.Length > 0)
                {
                    if (!Equals(toggle.OnContent, onText)) toggle.OnContent = onText;
                }
                if (toggle.OffContent is not string offCur || offCur.Length > 0)
                {
                    if (!Equals(toggle.OffContent, offText)) toggle.OffContent = offText;
                }
                break;

            case SelectorBarItem selectorItem when !string.IsNullOrEmpty(selectorItem.Text):
                SetIfChanged(selectorItem.Text, TranslateProp(selectorItem, "Text", selectorItem.Text), v => selectorItem.Text = v);
                break;

            case AutoSuggestBox suggest when !string.IsNullOrWhiteSpace(suggest.PlaceholderText):
                SetIfChanged(suggest.PlaceholderText, TranslateProp(suggest, "Placeholder", suggest.PlaceholderText), v => suggest.PlaceholderText = v);
                break;

            case ComboBox combo:
            {
                if (!string.IsNullOrWhiteSpace(combo.PlaceholderText))
                {
                    SetIfChanged(combo.PlaceholderText, TranslateProp(combo, "Placeholder", combo.PlaceholderText), v => combo.PlaceholderText = v);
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
                        if (comboItem.Content is DependencyObject comboContentObj)
                        {
                            ApplyInternal(comboContentObj);
                        }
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
                SetIfChanged(box.PlaceholderText, TranslateProp(box, "Placeholder", box.PlaceholderText), v => box.PlaceholderText = v);
                break;

            case PasswordBox password when !string.IsNullOrWhiteSpace(password.PlaceholderText):
                SetIfChanged(password.PlaceholderText, TranslateProp(password, "Placeholder", password.PlaceholderText), v => password.PlaceholderText = v);
                break;

            case InfoBar bar:
                SetIfChanged(bar.Title, TranslateProp(bar, "Title", bar.Title), v => bar.Title = v);
                SetIfChanged(bar.Message, TranslateProp(bar, "Message", bar.Message), v => bar.Message = v);
                break;

            case NavigationViewItem nav when nav.Content is string navText:
                SetIfChanged(navText, TranslateProp(nav, "Content", navText), v => nav.Content = v);
                break;

            case ComboBoxItem comboItem when comboItem.Content is string comboText:
                SetIfChanged(comboText, TranslateProp(comboItem, "Content", comboText), v => comboItem.Content = v);
                break;

            case MenuFlyoutItem menuItem:
                SetIfChanged(menuItem.Text, TranslateProp(menuItem, "Text", menuItem.Text), v => menuItem.Text = v);
                break;

            case MenuFlyoutSubItem subItem:
                SetIfChanged(subItem.Text, TranslateProp(subItem, "Text", subItem.Text), v => subItem.Text = v);
                ApplyMenuSubItems(subItem);
                break;

            case ToolTip tip when tip.Content is string tipText:
                SetIfChanged(tipText, TranslateProp(tip, "Content", tipText), v => tip.Content = v);
                break;
        }
    }
}
