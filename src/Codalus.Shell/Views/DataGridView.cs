using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Codalus.Shell.Controls;
using Codalus.Shell.ViewModels;

namespace Codalus.Shell.Views;

/// <summary>
/// The data grid (ADR 0037): a header row and a virtualized list of rows, each a row of cells with the column widths.
/// Editable grids use text boxes (a cell's NULL shows as a "NULL" placeholder; Ctrl+0 sets NULL, as in other SQL tools);
/// read-only grids use text. AOT-clean: cells are built in code, without reflection bindings. The header is a
/// <see cref="TableHeader"/> (1.4): a column starts at its measured width and its splitter resizes it in every row; the
/// grid keeps its rows' order (a page of a table, a query's result: sorting them here would only sort the page), and
/// an empty column after the last takes the rest of the pane, so the table scrolls sideways once the columns are wider.
/// </summary>
public sealed class DataGridView : UserControl
{
    private const double MarkerWidth = 22;
    private readonly ListBox _list;
    private readonly DockPanel _panel = new();
    private readonly ScrollViewer _scroll;
    private TableHeader? _header;
    private DataGridModel? _model;

    public DataGridView()
    {
        _list = new ListBox
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            ItemTemplate = new FuncDataTemplate<DataRowViewModel>((row, _) => row is null ? new Panel() : BuildRow(row)),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _list.Classes.Add("grid");
        _list.Styles.Add(new Avalonia.Styling.Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Avalonia.Styling.Setter(ListBoxItem.PaddingProperty, new Thickness(0)),
                new Avalonia.Styling.Setter(MinHeightProperty, 0d),
            },
        });
        AutomationProperties.SetName(_list, "Rows");
        _list.SelectionChanged += (_, _) => SelectionChanged?.Invoke(this, _list.SelectedItem as DataRowViewModel);
        _panel.Children.Add(_list);
        _scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _panel,
        };

        // The rows fill the pane, and are at least as wide as the columns (the empty last one at its least).
        _scroll.SizeChanged += (_, e) => _panel.Width = e.NewSize.Width;
        Content = _scroll;
    }

    /// <summary>The header (tests).</summary>
    internal TableHeader? Header => _header;

    public event EventHandler<DataRowViewModel?>? SelectionChanged;

    /// <summary>A cell was edited.</summary>
    public event EventHandler? Edited;

    public DataGridModel? Model
    {
        get => _model;
        set
        {
            _model = value;
            Rebuild();
        }
    }

    public ListBox List => _list;

    public void Rebuild()
    {
        if (_header is { } old)
        {
            _panel.Children.Remove(old);
            old.Target = null;
            _header = null;
        }

        _list.ItemsSource = null;
        if (_model is null)
        {
            return;
        }

        // A header per model: its columns are the model's. Not kept between grids (no Id): each has its own columns.
        var header = new TableHeader { Target = _list };
        header.Columns.Add(new TableColumn { Width = MarkerWidth, IsFixed = true });
        for (var i = 0; i < _model.Columns.Length; i++)
        {
            var column = _model.Columns[i];
            header.Columns.Add(new TableColumn
            {
                Header = column.Name,
                ToolTip = $"{column.Name} ({column.Type}{(column.Nullable == true ? ", null" : string.Empty)})",
                Width = _model.Widths.Length > i ? _model.Widths[i] : 120,
            });
        }

        header.Columns.Add(new TableColumn()); // the rest of the pane
        header.PropertyChanged += (_, e) =>
        {
            if (e.Property == TableHeader.TableWidthProperty)
            {
                _panel.MinWidth = header.TableWidth;
            }
        };
        DockPanel.SetDock(header, Avalonia.Controls.Dock.Top);
        _panel.Children.Insert(0, header);
        _header = header;
        _list.ItemsSource = _model.Rows;
    }

    private ColumnsPanel BuildRow(DataRowViewModel row)
    {
        var model = _model!;
        var panel = new ColumnsPanel();
        var marker = new TextBlock { Text = row.Marker, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center };
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DataRowViewModel.State))
            {
                marker.Text = row.Marker;
                panel.Opacity = row.State == DataRowStates.Deleted ? 0.45 : 1;
            }
        };
        panel.Opacity = row.State == DataRowStates.Deleted ? 0.45 : 1;
        panel.Children.Add(marker);
        for (var i = 0; i < model.Columns.Length; i++)
        {
            Control cell = model.IsEditable(i) ? EditableCell(row, i) : ReadOnlyCell(row.Values[i]);
            ColumnsPanel.SetColumn(cell, i + 1);
            panel.Children.Add(cell);
        }

        return panel;
    }

    private static TextBlock ReadOnlyCell(string? value)
    {
        var text = new TextBlock
        {
            Padding = new Thickness(0, 3),
            Classes = { "tableCell" },
            Text = value ?? "NULL",
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (value is null)
        {
            text.Classes.Add("muted");
            text.FontStyle = FontStyle.Italic;
        }
        else if (value.Length > 40)
        {
            ToolTip.SetTip(text, value.Length > 2000 ? value[..2000] + "…" : value);
        }

        return text;
    }

    private TextBox EditableCell(DataRowViewModel row, int column)
    {
        var box = new TextBox
        {
            MinWidth = 0,
            MinHeight = 0,
            Height = 24,
            Padding = new Thickness(4, 2),
            Margin = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Text = row.Values[column] ?? string.Empty,
            PlaceholderText = row.Values[column] is null ? "NULL" : null,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(box, _model!.Columns[column].Name);
        var updating = false;
        box.TextChanged += (_, _) =>
        {
            // A change event for the text the cell was created with (or a NULL cell's empty text) isn't an edit: on
            // some platforms it arrives after the cell is realized, and it would turn NULL into an empty string.
            if (updating || string.Equals(box.Text ?? string.Empty, row.Values[column] ?? string.Empty, StringComparison.Ordinal))
            {
                return;
            }

            // Typing into a NULL cell makes it a value; clearing a value makes it an empty string (Ctrl+0 for NULL).
            row.Set(column, box.Text ?? string.Empty);
            box.PlaceholderText = null;
            box.FontWeight = row.IsChanged(column) ? FontWeight.SemiBold : FontWeight.Normal;
            Edited?.Invoke(this, EventArgs.Empty);
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.D0 && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                updating = true;
                box.Text = string.Empty;
                updating = false;
                row.Set(column, null);
                box.PlaceholderText = "NULL";
                box.FontWeight = row.IsChanged(column) ? FontWeight.SemiBold : FontWeight.Normal;
                Edited?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
            }
        };
        box.GotFocus += (_, _) => _list.SelectedItem = row;
        return box;
    }
}
