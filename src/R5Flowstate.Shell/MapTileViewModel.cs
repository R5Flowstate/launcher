using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Media;

namespace R5Flowstate.Shell;

/// <summary>One map in the art picker. Art arrives later, off the UI thread.</summary>
public sealed class MapTileViewModel : INotifyPropertyChanged
{
    private ImageSource? _art;
    private bool _isSelected;

    public MapTileViewModel(MapOption option)
    {
        Option = option;
    }

    public MapOption Option { get; }
    public string Stem => Option.Stem;
    public string DisplayName => Option.DisplayName;
    public string GroupTitle => Loc.Get(Option.IsMod ? "map_group_mods" : "map_group_base");

    /// <summary>Every word must hit the name, the stem or the section.</summary>
    public bool MatchesQuery(string? query) =>
        (query ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).All(word =>
            DisplayName.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            Stem.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            GroupTitle.Contains(word, StringComparison.OrdinalIgnoreCase));

    /// <summary>Set only for the lobby, whose art is a pick rather than its own pak.</summary>
    public string? ArtPakPath { get; set; }

    public ImageSource? Art
    {
        get => _art;
        set
        {
            if (ReferenceEquals(_art, value))
                return;
            _art = value;
            OnPropertyChanged();
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;
            _isSelected = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class MapLabelConverter : IValueConverter
{
    public static readonly MapLabelConverter Instance = new();
    public static IReadOnlyDictionary<string, string>? Names { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        MapOption.Label(value as string ?? string.Empty, Names);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
