using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Windows.Input;
using Codalus.Data.Protocol;
using Codalus.Shell.Docking;
using Codalus.Shell.Infrastructure;
using Codalus.Workbench.Data;
using Codalus.Workbench.Localization;

namespace Codalus.Shell.ViewModels;

/// <summary>A key in a Redis database's Keys page: its name, type and time to live.</summary>
public sealed class RedisKeyRow(KeyInfo info)
{
    public KeyInfo Info { get; } = info;

    public string Key => Info.Key;

    public string Type => Info.Type;

    public string Ttl => RedisKeysViewModel.TtlText(Info.Ttl);

    public string AccessibleName => Info.Ttl is null ? $"{Key}, {Type}" : $"{Key}, {Type}, {Ttl}";
}

/// <summary>
/// A Redis database's keys (D62, M70b): a pattern, SCAN pages of keys with their type and time to live, and the selected
/// key's value by its type. A string is text; a hash, a list, a set and a sorted set are grids whose rows are added,
/// changed and deleted. Commit shows the commands first, then sends them in one MULTI/EXEC.
/// </summary>
public sealed class RedisKeysViewModel : ObservableObject
{
    public const int PageSize = 200;

    private readonly DataService _data;
    private string _pattern = "*";
    private string _cursor = "0";
    private bool _hasMore;
    private bool _isBusy;
    private string? _message;
    private string? _status;
    private RedisKeyRow? _selectedKey;
    private KeyValueResult? _value;
    private bool _isNew;
    private string _keyName = string.Empty;
    private string _ttl = string.Empty;
    private string _text = string.Empty;
    private string _shownText = string.Empty;
    private string _newType = KeyTypes.String;
    private DataGridModel? _entries;
    private string? _valueStatus;

    public RedisKeysViewModel(DataService data, string connectionId, string database, string connectionLabel)
    {
        _data = data;
        ConnectionId = connectionId;
        Database = database;
        ConnectionLabel = connectionLabel;
        FindCommand = new RelayCommand(() => _ = FindAsync());
        MoreCommand = new RelayCommand(() => _ = MoreAsync());
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        NewKeyCommand = new RelayCommand(NewKey);
        DeleteKeyCommand = new RelayCommand(() => _ = DeleteKeyAsync());
        AddEntryCommand = new RelayCommand(AddEntry);
        DeleteEntryCommand = new RelayCommand(DeleteEntry);
        CommitCommand = new RelayCommand(() => _ = CommitAsync());
        RevertCommand = new RelayCommand(Revert);
    }

    /// <summary>
    /// Asks before sending: the commands, in order, that run in one MULTI/EXEC (which has no rollback). False sends
    /// nothing. Null sends without asking.
    /// </summary>
    public Func<string[], Task<bool>>? ConfirmCommands { get; init; }

    public string ConnectionId { get; }

    /// <summary>The database's name, <c>db0</c>…</summary>
    public string Database { get; }

    public string ConnectionLabel { get; }

    public string Title => Database;

    public ObservableCollection<RedisKeyRow> Keys { get; } = [];

    /// <summary>A glob pattern (<c>user:*</c>), as SCAN's MATCH takes it.</summary>
    public string Pattern
    {
        get => _pattern;
        set => SetField(ref _pattern, value ?? string.Empty);
    }

    public bool HasMore
    {
        get => _hasMore;
        private set => SetField(ref _hasMore, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetField(ref _isBusy, value);
    }

    public string? Message
    {
        get => _message;
        set
        {
            if (SetField(ref _message, value))
            {
                OnPropertyChanged(nameof(HasMessage));
            }
        }
    }

    public bool HasMessage => _message is not null;

    /// <summary>"200 keys · more to scan".</summary>
    public string? Status
    {
        get => _status;
        private set => SetField(ref _status, value);
    }

    /// <summary>The key whose value shows. Changing it with edits pending is refused (<see cref="SelectAsync"/>).</summary>
    public RedisKeyRow? SelectedKey => _selectedKey;

    /// <summary>A key's value is showing, or a new key is being made.</summary>
    public bool HasValue => _value is { Type: not null } || _isNew;

    public bool IsNew => _isNew;

    /// <summary>The value's type: <see cref="KeyTypes"/>, or the new key's.</summary>
    public string? Type => _isNew ? _newType : _value?.Type;

    public bool IsString => Type == KeyTypes.String;

    public bool IsEntries => HasValue && !IsString;

    /// <summary>A stream, a module's type or a string too long to show whole: shown, not edited.</summary>
    public bool IsValueReadOnly => !_isNew && _value is not { ReadOnly: false };

    public bool IsValueEditable => HasValue && !IsValueReadOnly;

    /// <summary>The types a new key can have: string, hash, list, set, sorted set.</summary>
    public IReadOnlyList<string> NewTypes { get; } = [KeyTypes.String, KeyTypes.Hash, KeyTypes.List, KeyTypes.Set, KeyTypes.SortedSet];

    public string NewType
    {
        get => _newType;
        set
        {
            if (_isNew && NewTypes.Contains(value) && SetField(ref _newType, value))
            {
                ShowEntries([]);
                OnPropertyChanged(nameof(Type));
                OnPropertyChanged(nameof(IsString));
                OnPropertyChanged(nameof(IsEntries));
                Changed();
            }
        }
    }

    /// <summary>The key's name; a changed one renames it on commit (a new key's: its name).</summary>
    public string KeyName
    {
        get => _keyName;
        set
        {
            if (SetField(ref _keyName, value ?? string.Empty))
            {
                Changed();
            }
        }
    }

    /// <summary>The time to live in seconds; empty: none.</summary>
    public string Ttl
    {
        get => _ttl;
        set
        {
            if (SetField(ref _ttl, value ?? string.Empty))
            {
                Changed();
            }
        }
    }

    /// <summary>A string's value; JSON shows indented.</summary>
    public string Text
    {
        get => _text;
        set
        {
            if (SetField(ref _text, value ?? string.Empty))
            {
                Changed();
            }
        }
    }

    /// <summary>A hash's fields, a list's elements, a set's members, a sorted set's members and scores, a stream's entries.</summary>
    public DataGridModel? Entries
    {
        get => _entries;
        private set => SetField(ref _entries, value);
    }

    public DataRowViewModel? SelectedEntry { get; set; }

    /// <summary>"3 fields", "the first 1,000 of 52,000 elements".</summary>
    public string? ValueStatus
    {
        get => _valueStatus;
        private set => SetField(ref _valueStatus, value);
    }

    public bool HasPendingChanges => Pending();

    public ICommand FindCommand { get; }

    public ICommand MoreCommand { get; }

    public ICommand RefreshCommand { get; }

    public ICommand NewKeyCommand { get; }

    public ICommand DeleteKeyCommand { get; }

    public ICommand AddEntryCommand { get; }

    public ICommand DeleteEntryCommand { get; }

    public ICommand CommitCommand { get; }

    public ICommand RevertCommand { get; }

    /// <summary>The value changed (another key, a new key, a reload): the view rebuilds its grid.</summary>
    public event EventHandler? ValueChanged;

    public Task LoadAsync() => FindAsync();

    /// <summary>The first page of keys matching <see cref="Pattern"/>.</summary>
    public async Task FindAsync()
    {
        Keys.Clear();
        _cursor = "0";
        HasMore = false;
        await PageAsync().ConfigureAwait(true);
    }

    /// <summary>The next page (SCAN goes on from its cursor).</summary>
    public async Task MoreAsync()
    {
        if (HasMore)
        {
            await PageAsync().ConfigureAwait(true);
        }
    }

    private async Task PageAsync()
    {
        IsBusy = true;
        try
        {
            var pattern = _pattern.Trim() is { Length: > 0 } p ? p : "*";
            var known = Keys.Select(k => k.Key).ToHashSet(StringComparer.Ordinal);
            var cursor = _cursor;
            var added = 0;

            // SCAN can answer a page with few keys, or none, when the pattern is narrow: it goes on until a page fills.
            do
            {
                var page = await _data.KeysAsync(new KeysParams(ConnectionId, Database, pattern, cursor, PageSize), CancellationToken.None).ConfigureAwait(true);
                foreach (var key in page.Keys)
                {
                    // SCAN may return a key twice.
                    if (known.Add(key.Key))
                    {
                        Keys.Add(new RedisKeyRow(key));
                        added++;
                    }
                }

                cursor = page.Cursor;
            }
            while (cursor != "0" && added < PageSize);

            _cursor = cursor;
            HasMore = cursor != "0";
            Message = null;
            Status = HasMore
                ? Localizer.Format("msg.data.keysMore", "{0:N0} keys · more to scan", Keys.Count)
                : Localizer.Format("msg.data.keysAll", "{0:N0} keys", Keys.Count);
        }
        catch (Exception ex) when (ex is Rpc.JsonRpcRemoteException or InvalidOperationException or Rpc.JsonRpcConnectionLostException or DataPasswordRequiredException)
        {
            Message = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Shows <paramref name="row"/>'s value; false (and a message) when edits are pending.</summary>
    public async Task<bool> SelectAsync(RedisKeyRow? row)
    {
        if (ReferenceEquals(row, _selectedKey) && !_isNew)
        {
            return true;
        }

        if (HasPendingChanges)
        {
            Message = Localizer.Get("msg.data.commitOrRevertKey", "Commit or revert the changes to this key before choosing another.");
            OnPropertyChanged(nameof(SelectedKey));
            return false;
        }

        _selectedKey = row;
        _isNew = false;
        OnPropertyChanged(nameof(SelectedKey));
        if (row is null)
        {
            Show(null);
            return true;
        }

        await ReadValueAsync(row.Key).ConfigureAwait(true);
        return true;
    }

    private async Task ReadValueAsync(string key)
    {
        IsBusy = true;
        try
        {
            Show(await _data.KeyValueAsync(new KeyValueParams(ConnectionId, Database, key), CancellationToken.None).ConfigureAwait(true));
            Message = _value is { Type: null } ? Localizer.Format("msg.data.keyGone", "{0} doesn't exist anymore.", key) : null;
        }
        catch (Exception ex) when (ex is Rpc.JsonRpcRemoteException or InvalidOperationException or Rpc.JsonRpcConnectionLostException or DataPasswordRequiredException)
        {
            Show(null);
            Message = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Show(KeyValueResult? value)
    {
        _value = value;
        _isNew = false;
        _keyName = value?.Key ?? string.Empty;
        _ttl = value?.Ttl is { } ttl ? ttl.ToString(CultureInfo.InvariantCulture) : string.Empty;
        _shownText = value?.Text is { } text ? Indented(text) : string.Empty;
        _text = _shownText;
        ShowEntries(value?.Entries ?? []);
        ValueStatus = value is { Type: { } type } ? Describe(type, value.Length, value.Entries?.Length ?? 0, value.Truncated) : null;
        Refresh();
    }

    /// <summary>A new key: its name, type, time to live and first entries, made on commit.</summary>
    public void NewKey()
    {
        if (HasPendingChanges)
        {
            Message = Localizer.Get("msg.data.commitOrRevertKey", "Commit or revert the changes to this key before choosing another.");
            return;
        }

        _selectedKey = null;
        _value = null;
        _isNew = true;
        _newType = KeyTypes.String;
        _keyName = string.Empty;
        _ttl = string.Empty;
        _shownText = string.Empty;
        _text = string.Empty;
        ShowEntries([]);
        ValueStatus = Localizer.Get("msg.data.newKeyStatus", "A new key: name it, choose its type, give it a value, then commit.");
        OnPropertyChanged(nameof(SelectedKey));
        Refresh();
    }

    private void ShowEntries(KeyEntry[] entries)
    {
        var type = Type;
        var field = Localizer.Get("msg.data.keyField", "field");
        var value = Localizer.Get("msg.data.keyValue", "value");
        var member = Localizer.Get("msg.data.keyMember", "member");
        var (names, readOnly) = type switch
        {
            KeyTypes.Hash => (new[] { field, value }, new[] { false, false }),
            KeyTypes.List => ([Localizer.Get("msg.data.keyIndex", "index"), value], [true, false]),
            KeyTypes.Set => ([member], [false]),
            KeyTypes.SortedSet => ([member, Localizer.Get("msg.data.keyScore", "score")], [false, false]),
            KeyTypes.Stream => ([Localizer.Get("msg.data.keyEntryId", "id"), Localizer.Get("msg.data.keyFields", "fields")], [true, true]),
            _ => ([field, value], [true, true]),
        };
        var columns = names.Select(n => new ResultColumn(n, "text")).ToArray();
        var grid = new DataGridModel(columns, editable: IsValueEditable || _isNew) { ReadOnlyColumns = readOnly };
        foreach (var entry in entries)
        {
            string?[] values = type switch
            {
                KeyTypes.Set => [entry.Value],
                KeyTypes.SortedSet => [entry.Value, entry.Score?.ToString("R", CultureInfo.InvariantCulture)],
                _ => [entry.Field, entry.Value],
            };
            grid.Rows.Add(Track(new DataRowViewModel(values)));
        }

        grid.Measure();
        SelectedEntry = null;
        Entries = grid;
    }

    private DataRowViewModel Track(DataRowViewModel row)
    {
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DataRowViewModel.State))
            {
                Changed();
            }
        };
        return row;
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(HasPendingChanges));
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(HasValue));
        OnPropertyChanged(nameof(IsNew));
        OnPropertyChanged(nameof(Type));
        OnPropertyChanged(nameof(IsString));
        OnPropertyChanged(nameof(IsEntries));
        OnPropertyChanged(nameof(IsValueReadOnly));
        OnPropertyChanged(nameof(IsValueEditable));
        OnPropertyChanged(nameof(NewType));
        OnPropertyChanged(nameof(KeyName));
        OnPropertyChanged(nameof(Ttl));
        OnPropertyChanged(nameof(Text));
        Changed();
        ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    public void AddEntry()
    {
        if (_entries is not { } grid || !(IsValueEditable || _isNew) || IsString)
        {
            return;
        }

        var row = new DataRowViewModel(new string?[grid.Columns.Length], DataRowStates.Added);
        if (Type == KeyTypes.List)
        {
            // Appended at the list's end (RPUSH): its index is the server's to give.
            row.Values[0] = Localizer.Get("msg.data.keyIndexNew", "(end)");
        }

        grid.Rows.Add(Track(row));
        Changed();
    }

    public void DeleteEntry()
    {
        if (SelectedEntry is not { } row || _entries is not { } grid || !(IsValueEditable || _isNew))
        {
            return;
        }

        if (row.State == DataRowStates.Added)
        {
            grid.Rows.Remove(row);
        }
        else
        {
            row.State = DataRowStates.Deleted;
        }

        Changed();
    }

    public void Revert()
    {
        if (_isNew)
        {
            _isNew = false;
            Show(null);
            return;
        }

        Show(_value);
        Message = null;
    }

    /// <summary>Edits are pending, a score or a time to live that isn't a number among them.</summary>
    private bool Pending()
    {
        try
        {
            return Edits().Length > 0;
        }
        catch (FormatException)
        {
            return true;
        }
    }

    /// <summary>
    /// The pending edits, in the order they're sent: a new key's creation, the value's sets, a list's removals from
    /// the last index down (each shifts the ones after it), additions, the time to live, and the rename last.
    /// </summary>
    /// <exception cref="FormatException">A score, or the time to live, isn't a number.</exception>
    public KeyEdit[] Edits()
    {
        if (!HasValue || (IsValueReadOnly && !_isNew))
        {
            return [];
        }

        var edits = new List<KeyEdit>();
        var type = Type!;
        var key = _isNew ? _keyName.Trim() : _value!.Key;
        long? ttl = _ttl.Trim() is { Length: > 0 } t
            ? long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0 ? seconds : throw new FormatException(Localizer.Get("msg.data.ttlNotANumber", "The time to live is a number of seconds, or empty for none."))
            : null;
        var rows = _entries?.Rows.ToList() ?? [];
        if (_isNew)
        {
            if (type == KeyTypes.String)
            {
                return key.Length == 0 && _text.Length == 0 ? [] : [new KeyEdit(KeyEditKinds.Create, key, Value: _text, Ttl: ttl, Type: type)];
            }

            var added = rows.Where(r => r.State == DataRowStates.Added).ToList();
            if (added.Count == 0)
            {
                return key.Length == 0 ? [] : [new KeyEdit(KeyEditKinds.Create, key, Ttl: ttl, Type: type)];
            }

            // The first entry makes the key (a key without entries doesn't exist); the rest are added after it.
            var first = Entry(type, key, added[0], KeyEditKinds.Create) with { Ttl = ttl, Type = type };
            edits.Add(first);
            edits.AddRange(added.Skip(1).Select(r => Entry(type, key, r, Added(type))));
            return [.. edits];
        }

        if (type == KeyTypes.String)
        {
            if (!string.Equals(_text, _shownText, StringComparison.Ordinal))
            {
                // JSON shown indented is written back as compact as it was read.
                var compact = !string.Equals(_shownText, _value!.Text, StringComparison.Ordinal) ? Compact(_text) : null;
                edits.Add(new KeyEdit(KeyEditKinds.SetString, key, Value: compact ?? _text));
            }
        }
        else
        {
            var removed = new List<KeyEdit>();
            foreach (var row in rows)
            {
                switch (row.State)
                {
                    case DataRowStates.Modified:
                        edits.AddRange(Modified(type, key, row));
                        break;
                    case DataRowStates.Deleted:
                        removed.Add(Removed(type, key, row));
                        break;
                }
            }

            // A list's elements go from the last index down, so an index still names the element it was read as.
            edits.AddRange(type == KeyTypes.List ? removed.OrderByDescending(e => e.Index) : removed);
            edits.AddRange(rows.Where(r => r.State == DataRowStates.Added).Select(r => Entry(type, key, r, Added(type))));
        }

        if (ttl != _value!.Ttl && !(ttl is null && _value.Ttl is null))
        {
            edits.Add(new KeyEdit(KeyEditKinds.Expire, key, Ttl: ttl));
        }

        if (_keyName.Trim() is { Length: > 0 } name && name != key)
        {
            edits.Add(new KeyEdit(KeyEditKinds.Rename, key, NewKey: name));
        }

        return [.. edits];
    }

    private static string Added(string type) => type switch
    {
        KeyTypes.Hash => KeyEditKinds.SetField,
        KeyTypes.List => KeyEditKinds.Append,
        _ => KeyEditKinds.AddMember,
    };

    private static KeyEdit Entry(string type, string key, DataRowViewModel row, string kind) => type switch
    {
        KeyTypes.Hash => new KeyEdit(kind, key, Field: row.Values[0] ?? string.Empty, Value: row.Values[1] ?? string.Empty),
        KeyTypes.List => new KeyEdit(kind, key, Value: row.Values[1] ?? string.Empty),
        KeyTypes.SortedSet => new KeyEdit(kind, key, Value: row.Values[0] ?? string.Empty, Score: Score(row.Values[1])),
        _ => new KeyEdit(kind, key, Value: row.Values[0] ?? string.Empty),
    };

    private static IEnumerable<KeyEdit> Modified(string type, string key, DataRowViewModel row)
    {
        switch (type)
        {
            case KeyTypes.Hash:
                if (row.Values[0] != row.Original[0])
                {
                    yield return new KeyEdit(KeyEditKinds.RemoveField, key, Field: row.Original[0]);
                }

                yield return new KeyEdit(KeyEditKinds.SetField, key, Field: row.Values[0] ?? string.Empty, Value: row.Values[1] ?? string.Empty);
                break;
            case KeyTypes.List:
                yield return new KeyEdit(KeyEditKinds.SetIndex, key, Value: row.Values[1] ?? string.Empty, Index: Index(row));
                break;
            case KeyTypes.Set:
                yield return new KeyEdit(KeyEditKinds.RemoveMember, key, Value: row.Original[0], Type: type);
                yield return new KeyEdit(KeyEditKinds.AddMember, key, Value: row.Values[0] ?? string.Empty);
                break;
            case KeyTypes.SortedSet:
                if (row.Values[0] != row.Original[0])
                {
                    yield return new KeyEdit(KeyEditKinds.RemoveMember, key, Value: row.Original[0], Type: type);
                }

                yield return new KeyEdit(KeyEditKinds.AddMember, key, Value: row.Values[0] ?? string.Empty, Score: Score(row.Values[1]));
                break;
        }
    }

    private static KeyEdit Removed(string type, string key, DataRowViewModel row) => type switch
    {
        KeyTypes.Hash => new KeyEdit(KeyEditKinds.RemoveField, key, Field: row.Original[0]),
        KeyTypes.List => new KeyEdit(KeyEditKinds.RemoveIndex, key, Value: row.Original[1], Index: Index(row)),
        _ => new KeyEdit(KeyEditKinds.RemoveMember, key, Value: row.Original[0], Type: type),
    };

    private static long Index(DataRowViewModel row) => long.Parse(row.Original[0]!, NumberStyles.None, CultureInfo.InvariantCulture);

    private static double Score(string? text) =>
        double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var score) && !double.IsNaN(score)
            ? score
            : text?.Trim().ToLowerInvariant() switch
            {
                "inf" or "+inf" => double.PositiveInfinity,
                "-inf" => double.NegativeInfinity,
                _ => throw new FormatException(Localizer.Format("msg.data.scoreNotANumber", "A sorted set's score is a number: '{0}' isn't one.", text ?? string.Empty)),
            };

    /// <summary>Sends the pending edits in one MULTI/EXEC, after showing their commands.</summary>
    public async Task<bool> CommitAsync()
    {
        KeyEdit[] edits;
        try
        {
            edits = Edits();
        }
        catch (FormatException ex)
        {
            Message = ex.Message;
            return false;
        }

        if (edits.Length == 0)
        {
            return true;
        }

        if (_isNew && _keyName.Trim().Length == 0)
        {
            Message = Localizer.Get("msg.data.nameTheKey", "Name the new key.");
            return false;
        }

        IsBusy = true;
        try
        {
            var commit = new KeyCommitParams(ConnectionId, Database, edits);
            if (ConfirmCommands is { } confirm)
            {
                var preview = await _data.KeyCommitPreviewAsync(commit, CancellationToken.None).ConfigureAwait(true);
                if (!await confirm(preview.Commands).ConfigureAwait(true))
                {
                    return false;
                }
            }

            var result = await _data.KeyCommitAsync(commit, CancellationToken.None).ConfigureAwait(true);
            var key = _keyName.Trim();
            var wasNew = _isNew;
            _isNew = false;
            _value = null;
            Show(null);
            IsBusy = false;
            await ReadValueAsync(key).ConfigureAwait(true);
            if (wasNew || !Keys.Any(k => k.Key == key))
            {
                var row = new RedisKeyRow(new KeyInfo(key, _value?.Type ?? string.Empty, _value?.Ttl));
                var old = _selectedKey is { } selected ? Keys.IndexOf(selected) : -1;
                if (old >= 0)
                {
                    Keys[old] = row;
                }
                else
                {
                    Keys.Insert(0, row);
                }

                _selectedKey = row;
                OnPropertyChanged(nameof(SelectedKey));
            }

            Message = Localizer.Format("msg.data.keyCommitted", "Sent {0} command(s) in one transaction.", result.Commands.Length);
            return true;
        }
        catch (Exception ex) when (ex is Rpc.JsonRpcRemoteException or InvalidOperationException or Rpc.JsonRpcConnectionLostException)
        {
            Message = ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Deletes the selected key, after showing the command.</summary>
    public async Task<bool> DeleteKeyAsync()
    {
        if (_isNew || _value is not { Type: not null } value)
        {
            return false;
        }

        IsBusy = true;
        try
        {
            var commit = new KeyCommitParams(ConnectionId, Database, [new KeyEdit(KeyEditKinds.Delete, value.Key)]);
            if (ConfirmCommands is { } confirm)
            {
                var preview = await _data.KeyCommitPreviewAsync(commit, CancellationToken.None).ConfigureAwait(true);
                if (!await confirm(preview.Commands).ConfigureAwait(true))
                {
                    return false;
                }
            }

            await _data.KeyCommitAsync(commit, CancellationToken.None).ConfigureAwait(true);
            if (_selectedKey is { } row)
            {
                Keys.Remove(row);
            }

            _selectedKey = null;
            OnPropertyChanged(nameof(SelectedKey));
            Show(null);
            Message = Localizer.Format("msg.data.keyDeleted", "Deleted {0}.", value.Key);
            return true;
        }
        catch (Exception ex) when (ex is Rpc.JsonRpcRemoteException or InvalidOperationException or Rpc.JsonRpcConnectionLostException)
        {
            Message = ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>The keys again from the first page, and the selected key's value.</summary>
    public async Task RefreshAsync()
    {
        if (HasPendingChanges)
        {
            Message = Localizer.Get("msg.data.commitOrRevertKey", "Commit or revert the changes to this key before choosing another.");
            return;
        }

        var key = _selectedKey?.Key;
        await FindAsync().ConfigureAwait(true);
        if (key is not null)
        {
            _selectedKey = Keys.FirstOrDefault(k => k.Key == key);
            OnPropertyChanged(nameof(SelectedKey));
            await ReadValueAsync(key).ConfigureAwait(true);
        }
    }

    internal static string TtlText(long? ttl) => ttl switch
    {
        null => string.Empty,
        < 60 => Localizer.Format("msg.data.ttlSeconds", "{0} s", ttl.Value),
        < 3600 => Localizer.Format("msg.data.ttlMinutes", "{0} min", ttl.Value / 60),
        < 86_400 => Localizer.Format("msg.data.ttlHours", "{0} h", ttl.Value / 3600),
        _ => Localizer.Format("msg.data.ttlDays", "{0} d", ttl.Value / 86_400),
    };

    private static string Describe(string type, long length, int shown, bool truncated)
    {
        var what = type switch
        {
            KeyTypes.String => Localizer.Format("msg.data.keyBytes", "{0:N0} bytes", length),
            KeyTypes.Hash => Localizer.Format("msg.data.keyFieldCount", "{0:N0} fields", length),
            KeyTypes.List => Localizer.Format("msg.data.keyElementCount", "{0:N0} elements", length),
            KeyTypes.Set or KeyTypes.SortedSet => Localizer.Format("msg.data.keyMemberCount", "{0:N0} members", length),
            KeyTypes.Stream => Localizer.Format("msg.data.keyStreamCount", "{0:N0} entries (read-only)", length),
            _ => Localizer.Format("msg.data.keyModuleType", "{0} (a module's type, read-only)", type),
        };
        return !truncated ? what
            : type == KeyTypes.String ? Localizer.Format("msg.data.keyStringCut", "{0}: the first megabyte shows, read-only", what)
            : Localizer.Format("msg.data.keyEntriesCut", "{0}: the first {1:N0} show", what, shown);
    }

    private static string? Compact(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                document.WriteTo(writer);
            }

            return System.Text.Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>JSON indented when the text is JSON (an object or an array), else the text as it is.</summary>
    internal static string Indented(string text)
    {
        var trimmed = text.AsSpan().Trim();
        if (trimmed.Length < 2 || !((trimmed[0] == '{' && trimmed[^1] == '}') || (trimmed[0] == '[' && trimmed[^1] == ']')))
        {
            return text;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                document.WriteTo(writer);
            }

            return System.Text.Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (JsonException)
        {
            return text;
        }
    }
}

public sealed class RedisKeysDocument : ShellDocument
{
    public RedisKeysDocument(RedisKeysViewModel viewModel)
    {
        ViewModel = viewModel;
        Id = $"data.keys:{viewModel.ConnectionId}:{viewModel.Database}";
        Title = Localizer.Format("msg.data.keysDocumentTitle", "{0} (Keys)", viewModel.Title);
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RedisKeysViewModel.HasPendingChanges))
            {
                IsModified = viewModel.HasPendingChanges;
            }
        };
    }

    public override string Kind => "redisKeys";

    public RedisKeysViewModel ViewModel { get; }

    public Infrastructure.EditorFont? Font { get; init; }
}
