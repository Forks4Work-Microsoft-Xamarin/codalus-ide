using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Codalus.Shell.Controls;
using Codalus.Shell.ViewModels;
using Codalus.Workbench.Localization;

namespace Codalus.Shell.Views;

/// <summary>
/// A Redis database's Keys page (D62, M70b): the pattern and the keys on the left, the selected key's value by its type
/// on the right (a string's text, or a grid of entries), with the time to live, the name and Commit.
/// </summary>
public sealed class RedisKeysView : UserControl, IPaneView
{
    private readonly RedisKeysViewModel _vm;
    private readonly TextBox _pattern;
    private readonly ListBox _keys = new() { Background = Brushes.Transparent };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0) };
    private readonly TextBlock _message = new() { Margin = new Thickness(10, 4), TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _name;
    private readonly TextBox _ttl;
    private readonly TextBlock _type = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0) };
    private readonly ComboBox _newType;
    private readonly TextBlock _valueStatus = new() { Margin = new Thickness(6, 2), TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _text;
    private readonly DataGridView _entries = new();
    private readonly StackPanel _entryButtons = new() { Orientation = Orientation.Horizontal };
    private readonly Control _value;
    private readonly TextBlock _empty;
    private readonly List<Control> _editing = [];
    private readonly Button _more;
    private readonly Button _deleteKey;
    private bool _updating;

    public RedisKeysView(RedisKeysViewModel vm, Infrastructure.EditorFont? font = null)
    {
        _vm = vm;
        DataContext = vm;
        _status.Classes.Add("muted");
        _valueStatus.Classes.Add("muted");

        _pattern = new TextBox { Width = 240, Text = vm.Pattern, PlaceholderText = Localizer.Get("msg.dataViews.keyPatternPlaceholder", "Pattern, such as user:*, then Enter"), Margin = new Thickness(6, 0) };
        AutomationProperties.SetName(_pattern, Localizer.Get("msg.dataViews.keyPattern", "Key pattern"));
        _pattern.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                vm.Pattern = _pattern.Text ?? string.Empty;
                _ = vm.FindAsync();
                e.Handled = true;
            }
        };

        var toolbar = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 3) };
        toolbar.Children.Add(Button("refresh", null, vm.RefreshCommand, Localizer.Get("msg.dataViews.refresh", "Refresh")));
        toolbar.Children.Add(_pattern);
        var find = Button(null, Localizer.Get("msg.dataViews.findKeys", "Find"), new Infrastructure.RelayCommand(() =>
        {
            vm.Pattern = _pattern.Text ?? string.Empty;
            _ = vm.FindAsync();
        }), Localizer.Get("msg.dataViews.findKeysTip", "Find the keys that match the pattern (SCAN)"));
        toolbar.Children.Add(find);
        _more = Button(null, Localizer.Get("msg.dataViews.moreKeys", "More"), vm.MoreCommand, Localizer.Get("msg.dataViews.moreKeysTip", "Scan on for more keys"));
        toolbar.Children.Add(_more);
        toolbar.Children.Add(Button(null, Localizer.Get("msg.dataViews.newKey", "New Key"), vm.NewKeyCommand, Localizer.Get("msg.dataViews.newKeyTip", "A new key, made when you commit")));
        _deleteKey = Button(null, Localizer.Get("msg.dataViews.deleteKey", "Delete Key"), vm.DeleteKeyCommand, Localizer.Get("msg.dataViews.deleteKeyTip", "Delete the selected key, after showing the command"));
        toolbar.Children.Add(_deleteKey);

        _keys.ItemTemplate = new FuncDataTemplate<RedisKeyRow>((row, _) =>
        {
            if (row is null)
            {
                return new Panel();
            }

            var line = new DockPanel { Margin = new Thickness(2, 1) };
            var ttl = new TextBlock { Text = row.Ttl, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            ttl.Classes.Add("muted");
            var type = new TextBlock { Text = row.Type, Width = 52, VerticalAlignment = VerticalAlignment.Center };
            type.Classes.Add("muted");
            DockPanel.SetDock(type, Avalonia.Controls.Dock.Left);
            DockPanel.SetDock(ttl, Avalonia.Controls.Dock.Right);
            line.Children.Add(type);
            line.Children.Add(ttl);
            line.Children.Add(new TextBlock { Text = row.Key, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            AutomationProperties.SetName(line, row.AccessibleName);
            return line;
        });
        _keys.ItemsSource = vm.Keys;
        AutomationProperties.SetName(_keys, Localizer.Get("msg.dataViews.keys", "Keys"));
        _keys.SelectionChanged += async (_, _) =>
        {
            // The selected key left the list (renamed, deleted, or the list found again): the view model says what shows.
            if (_updating || (_keys.SelectedItem is null && vm.SelectedKey is { } shown && !vm.Keys.Contains(shown)))
            {
                return;
            }

            if (!await vm.SelectAsync(_keys.SelectedItem as RedisKeyRow).ConfigureAwait(true))
            {
                SyncSelection();
            }
        };

        // The value: the key's name, type and time to live, then its text or its entries.
        _name = new TextBox { MinWidth = 220, PlaceholderText = Localizer.Get("msg.dataViews.keyName", "Key name") };
        AutomationProperties.SetName(_name, Localizer.Get("msg.dataViews.keyName", "Key name"));
        _name.TextChanged += (_, _) => Edit(() => vm.KeyName = _name.Text ?? string.Empty);
        _ttl = new TextBox { Width = 110, PlaceholderText = Localizer.Get("msg.dataViews.noTtl", "no expiry"), Margin = new Thickness(6, 0, 0, 0) };
        AutomationProperties.SetName(_ttl, Localizer.Get("msg.dataViews.ttlSeconds", "Time to live (seconds)"));
        ToolTip.SetTip(_ttl, Localizer.Get("msg.dataViews.ttlSeconds", "Time to live (seconds)"));
        _ttl.TextChanged += (_, _) => Edit(() => vm.Ttl = _ttl.Text ?? string.Empty);
        _newType = new ComboBox { ItemsSource = vm.NewTypes, SelectedItem = vm.NewType, Margin = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(_newType, Localizer.Get("msg.dataViews.keyType", "Key type"));
        _newType.SelectionChanged += (_, _) => Edit(() => vm.NewType = _newType.SelectedItem as string ?? vm.NewType);
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 3) };
        header.Children.Add(_name);
        header.Children.Add(_type);
        header.Children.Add(_newType);
        header.Children.Add(new TextBlock { Text = Localizer.Get("msg.dataViews.ttl", "TTL"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) });
        header.Children.Add(_ttl);
        foreach (var (text, command, tip) in new[]
        {
            (Localizer.Get("msg.dataViews.commit", "Commit"), vm.CommitCommand, Localizer.Get("msg.dataViews.commitKeyTip", "Send the changes in one MULTI/EXEC, after showing the commands")),
            (Localizer.Get("msg.dataViews.revert", "Revert"), vm.RevertCommand, Localizer.Get("msg.dataViews.revertTip", "Discard the changes")),
        })
        {
            var button = Button(null, text, command, tip);
            button.Margin = new Thickness(6, 0, 0, 0);
            _editing.Add(button);
            header.Children.Add(button);
        }

        _text = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = font?.Family ?? FontFamily.Default,
            VerticalContentAlignment = VerticalAlignment.Top,
            BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetName(_text, Localizer.Get("msg.dataViews.stringValue", "The string's value"));
        _text.TextChanged += (_, _) => Edit(() => vm.Text = _text.Text ?? string.Empty);

        var addEntry = Button(null, Localizer.Get("msg.dataViews.addEntry", "Add"), vm.AddEntryCommand, Localizer.Get("msg.dataViews.addEntryTip", "A new entry, added when you commit"));
        var deleteEntry = Button(null, Localizer.Get("msg.dataViews.deleteEntry", "Delete"), vm.DeleteEntryCommand, Localizer.Get("msg.dataViews.deleteEntryTip", "Mark the selected entry for removal"));
        _entryButtons.Children.Add(addEntry);
        _entryButtons.Children.Add(deleteEntry);
        _entries.SelectionChanged += (_, row) => vm.SelectedEntry = row;

        var valueTop = new StackPanel();
        valueTop.Children.Add(header);
        valueTop.Children.Add(_valueStatus);
        valueTop.Children.Add(_entryButtons);
        var value = new DockPanel();
        DockPanel.SetDock(valueTop, Avalonia.Controls.Dock.Top);
        value.Children.Add(valueTop);
        var body = new Panel();
        body.Children.Add(_text);
        body.Children.Add(_entries);
        value.Children.Add(body);
        _value = value;
        _empty = new TextBlock { Text = Localizer.Get("msg.dataViews.selectAKey", "Select a key to see its value, or make a new one."), Margin = new Thickness(12), TextWrapping = TextWrapping.Wrap };
        _empty.Classes.Add("muted");
        var right = new Panel();
        right.Children.Add(_empty);
        right.Children.Add(_value);

        var split = new Avalonia.Controls.Grid { ColumnDefinitions = new ColumnDefinitions("320,Auto,*") };
        var splitter = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Width = 4 };
        Avalonia.Controls.Grid.SetColumn(splitter, 1);
        Avalonia.Controls.Grid.SetColumn(right, 2);
        split.Children.Add(_keys);
        split.Children.Add(splitter);
        split.Children.Add(right);

        var footer = new DockPanel { Margin = new Thickness(4, 2) };
        footer.Children.Add(_status);
        var top = new StackPanel();
        top.Children.Add(toolbar);
        top.Children.Add(_message);
        var root = new DockPanel();
        DockPanel.SetDock(top, Avalonia.Controls.Dock.Top);
        DockPanel.SetDock(footer, Avalonia.Controls.Dock.Bottom);
        root.Children.Add(top);
        root.Children.Add(footer);
        root.Children.Add(split);
        Content = root;

        vm.ValueChanged += (_, _) => UpdateValue();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RedisKeysViewModel.SelectedKey))
            {
                SyncSelection();
            }
            else if (e.PropertyName is nameof(RedisKeysViewModel.Text) or nameof(RedisKeysViewModel.KeyName) or nameof(RedisKeysViewModel.Ttl) or nameof(RedisKeysViewModel.NewType))
            {
                SyncBoxes();
            }

            UpdateText();
        };
        UpdateValue();
    }

    public ListBox KeyList => _keys;

    public TextBox ValueText => _text;

    public DataGridView Entries => _entries;

    public TextBox KeyNameBox => _name;

    public TextBox TtlBox => _ttl;

    private static Button Button(string? icon, string? text, System.Windows.Input.ICommand command, string tip)
    {
        var button = new Button { Command = command, Content = icon is not null ? new Icon { Kind = icon } : text };
        button.Classes.Add("toolbar");
        ToolTip.SetTip(button, tip);
        AutomationProperties.SetName(button, text is { Length: > 2 } ? text : tip);
        return button;
    }

    private void Edit(Action action)
    {
        if (!_updating)
        {
            action();
        }
    }

    private void SyncSelection()
    {
        _updating = true;
        _keys.SelectedItem = _vm.SelectedKey;
        _updating = false;
    }

    private void UpdateValue()
    {
        SyncBoxes();
        _entries.Model = _vm.Entries;
        UpdateText();
    }

    /// <summary>
    /// The boxes show the view model's values. A box's change event can arrive after the text was set (on the next
    /// layout pass): it then reads the box's text, which is the view model's, and changes nothing.
    /// </summary>
    private void SyncBoxes()
    {
        _updating = true;
        Set(_name, _vm.KeyName);
        Set(_ttl, _vm.Ttl);
        Set(_text, _vm.Text);
        if (!Equals(_newType.SelectedItem, _vm.NewType))
        {
            _newType.SelectedItem = _vm.NewType;
        }

        _updating = false;

        static void Set(TextBox box, string text)
        {
            if (!string.Equals(box.Text ?? string.Empty, text, StringComparison.Ordinal))
            {
                box.Text = text;
            }
        }
    }

    private void UpdateText()
    {
        _status.Text = _vm.Status + (_vm.HasPendingChanges ? " · " + Localizer.Get("msg.dataViews.keyPending", "changes pending") : string.Empty) + (_vm.IsBusy ? " · " + Localizer.Get("msg.dataViews.working", "working…") : string.Empty);
        _message.Text = _vm.Message;
        _message.IsVisible = _vm.HasMessage;
        _more.IsEnabled = _vm.HasMore;
        _deleteKey.IsEnabled = _vm.HasValue && !_vm.IsNew;
        _value.IsVisible = _vm.HasValue;
        _empty.IsVisible = !_vm.HasValue;
        _type.Text = _vm.Type;
        _type.IsVisible = !_vm.IsNew;
        _newType.IsVisible = _vm.IsNew;
        _valueStatus.Text = _vm.ValueStatus;
        _text.IsVisible = _vm.IsString;
        _text.IsReadOnly = !_vm.IsValueEditable && !_vm.IsNew;
        _entries.IsVisible = _vm.IsEntries;
        _entryButtons.IsVisible = _vm.IsEntries && (_vm.IsValueEditable || _vm.IsNew);
        _name.IsReadOnly = !_vm.IsValueEditable && !_vm.IsNew;
        _ttl.IsReadOnly = !_vm.IsValueEditable && !_vm.IsNew;
        foreach (var control in _editing)
        {
            control.IsEnabled = _vm.IsValueEditable || _vm.IsNew;
        }
    }

    public void FocusPrimary() => _pattern.Focus();
}
